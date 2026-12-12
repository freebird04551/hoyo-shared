using System.Runtime.InteropServices;

namespace HoYoShared.Core;

// Task-scoped verified payloads and durable disk ranges, never a second disk copy.
internal sealed class BlockReuse : IDisposable
{
    const long Limit = 64L * 1024 * 1024;
    readonly object gate = new();
    readonly Dictionary<(string, int), (ReadOnlyMemory<byte> Bytes, byte[]? Owner, int Charge, LinkedListNode<(string, int)> Node)> memory = [];
    readonly Dictionary<byte[], int> owners = new(ReferenceEqualityComparer.Instance);
    readonly LinkedList<(string, int)> order = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), LocalChunk[]> ranges = new();
    readonly LocalChunkReader reader = new() { OpenFile = path => File.OpenHandle(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess) };
    long bytes;
    internal IoScheduler Scheduler { get; } = new();

    public async Task<ReadOnlyMemory<byte>?> Read(Chunk chunk, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = (chunk.Md5, chunk.Size);
        lock (gate)
            if (memory.TryGetValue(key, out var value))
            { order.Remove(value.Node); order.AddFirst(value.Node); return value.Bytes; }
        if (ranges.TryGetValue(key, out var locations))
            foreach (var location in locations)
            {
                try
                {
                    var data = await Scheduler.Run(location.Path, () => reader.Read(location.Path, location.Offset, chunk.Size, token), token);
                    if (Hashes.DigestMemory(data) == chunk.Md5) { Remember(chunk, data); return data; }
                }
                catch (IOException) { }
            }
        return null;
    }
    public void Remember(Chunk chunk, ReadOnlyMemory<byte> data)
    {
        byte[]? owner = MemoryMarshal.TryGetArray(data, out var backing) ? backing.Array : null;
        int charge = owner?.Length ?? data.Length;
        if (charge > Limit / 4) return;
        lock (gate)
        {
            var key = (chunk.Md5, chunk.Size);
            if (memory.ContainsKey(key)) return;
            long Additional() => owner != null && owners.ContainsKey(owner) ? 0 : charge;
            while (order.Last != null && (bytes + Additional() > Limit || memory.Count >= 8192))
            {
                var last = order.Last;
                var old = memory[last.Value];
                if (old.Owner == null) bytes -= old.Charge;
                else if (owners[old.Owner] == 1) { owners.Remove(old.Owner); bytes -= old.Charge; }
                else owners[old.Owner]--;
                memory.Remove(last.Value);
                order.RemoveLast();
            }
            bytes += Additional();
            if (owner != null) owners[owner] = owners.GetValueOrDefault(owner) + 1;
            memory.Add(key, (data, owner, charge, order.AddFirst(key)));
        }
    }
    public void Register(string path, IEnumerable<Chunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            var location = new LocalChunk(path, chunk.Offset);
            ranges.AddOrUpdate((chunk.Md5, chunk.Size), _ => [location], (_, old) =>
                new[] { location }.Concat(old.Where(x => x != location)).Take(4).ToArray());
        }
    }
    public void ClearHandles() => reader.Clear();
    public void Dispose() { reader.Dispose(); lock (gate) { memory.Clear(); owners.Clear(); order.Clear(); bytes = 0; } ranges.Clear(); }
}
