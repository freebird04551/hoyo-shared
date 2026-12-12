namespace HoYoShared.Core;

// Task-scoped verified payloads and durable disk ranges, never a second disk copy.
internal sealed class BlockReuse : IDisposable
{
    const long Limit = 64L * 1024 * 1024;
    readonly object gate = new();
    readonly Dictionary<(string, int), (byte[] Bytes, LinkedListNode<(string, int)> Node)> memory = [];
    readonly LinkedList<(string, int)> order = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), LocalChunk[]> ranges = new();
    readonly LocalChunkReader reader = new() { OpenFile = path => File.OpenHandle(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess) };
    long bytes;
    internal IoScheduler Scheduler { get; } = new();

    public async Task<byte[]?> Read(Chunk chunk, CancellationToken token)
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
                    if (Hashes.Digest(data) == chunk.Md5) { Remember(chunk, data); return data; }
                }
                catch (IOException) { }
            }
        return null;
    }
    public void Remember(Chunk chunk, byte[] data)
    {
        if (data.Length > Limit / 4) return;
        lock (gate)
        {
            var key = (chunk.Md5, chunk.Size);
            if (memory.ContainsKey(key)) return;
            while (order.Last != null && (bytes + data.Length > Limit || memory.Count >= 8192))
            {
                var last = order.Last;
                bytes -= memory[last.Value].Bytes.Length;
                memory.Remove(last.Value);
                order.RemoveLast();
            }
            memory.Add(key, (data, order.AddFirst(key)));
            bytes += data.Length;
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
    public void Dispose() { reader.Dispose(); lock (gate) { memory.Clear(); order.Clear(); bytes = 0; } ranges.Clear(); }
}
