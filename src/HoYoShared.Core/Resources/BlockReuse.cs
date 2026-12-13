using System.Runtime.InteropServices;

namespace HoYoShared.Core;

// Task-scoped verified payloads and durable disk ranges, never a second disk copy.
internal sealed class BlockReuse(MemoryPolicy? memoryPolicy = null) : IDisposable
{
    readonly Dictionary<(string, int), int> future = [];
    long Limit => Scheduler.Policy.HotBytes;
    readonly object gate = new();
    readonly Dictionary<(string, int), (ReadOnlyMemory<byte> Bytes, byte[]? Owner, int Charge, LinkedListNode<(string, int)> Node)> memory = [];
    readonly Dictionary<byte[], int> owners = new(ReferenceEqualityComparer.Instance);
    readonly LinkedList<(string, int)> order = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), LocalChunk[]> ranges = new();
    readonly LocalChunkReader reader = new() { OpenFile = path => File.OpenHandle(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess) };
    long bytes;
    internal IoScheduler Scheduler { get; } = new() { Policy = memoryPolicy ?? new() };

    public void Plan(IEnumerable<Entry> targets)
    {
        lock (gate)
        {
            future.Clear();
            foreach (var chunk in targets.SelectMany(x => x.Chunks))
            {
                var key = (chunk.Md5, chunk.Size);
                future[key] = Math.Min(int.MaxValue - 1, future.GetValueOrDefault(key)) + 1;
            }
        }
    }
    public void Consumed(Chunk chunk)
    {
        var key = (chunk.Md5, chunk.Size);
        lock (gate)
        {
            if (!future.TryGetValue(key, out int left)) return;
            if (left > 1) future[key] = left - 1;
            else future.Remove(key);
        }
    }
    public ReadOnlyMemory<byte>? Hot(Chunk chunk, bool promote = false)
    {
        lock (gate)
        {
            while (bytes > Limit && order.Last != null) Evict();
            if (!memory.TryGetValue((chunk.Md5, chunk.Size), out var value)) return null;
            if (promote)
            {
                order.Remove(value.Node);
                order.AddFirst(value.Node);
            }
            return value.Bytes;
        }
    }
    public IEnumerable<LocalChunk> Locations(Chunk chunk) => ranges.GetValueOrDefault((chunk.Md5, chunk.Size)) ?? [];
    public async Task<ReadOnlyMemory<byte>?> Read(Chunk chunk, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = (chunk.Md5, chunk.Size);
        if (Hot(chunk, promote: true) is { } hit) return hit;
        if (ranges.TryGetValue(key, out var locations))
            foreach (var location in locations)
            {
                try
                {
                    var data = await Scheduler.Read(location.Path, location.Offset, () => reader.Read(location.Path, location.Offset, chunk.Size, token), token);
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
                Evict();
            }
            bytes += Additional();
            if (owner != null) owners[owner] = owners.GetValueOrDefault(owner) + 1;
            memory.Add(key, (data, owner, charge, order.AddFirst(key)));
        }
    }
    void Evict()
    {
        var last = order.Last!;
        if (future.Count > 0)
        {
            int lowest = future.GetValueOrDefault(last.Value);
            int examined = 0;
            for (var candidate = last.Previous; candidate != null && examined++ < 64; candidate = candidate.Previous)
            { int remaining = future.GetValueOrDefault(candidate.Value); if (remaining < lowest) { last = candidate; lowest = remaining; } if (lowest == 0) break; }
        }
        var old = memory[last.Value];
        if (old.Owner == null) bytes -= old.Charge;
        else if (owners[old.Owner] == 1) { owners.Remove(old.Owner); bytes -= old.Charge; }
        else owners[old.Owner]--;
        memory.Remove(last.Value);
        order.Remove(last);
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
    public void Dispose() { reader.Dispose(); lock (gate) { memory.Clear(); owners.Clear(); order.Clear(); future.Clear(); bytes = 0; } ranges.Clear(); }
}
