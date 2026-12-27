namespace HoYoShared.Core;

// Task-scoped verified payloads and durable disk ranges, never a second disk copy.
internal sealed class BlockReuse(MemoryPolicy? memoryPolicy = null) : IDisposable
{
    Dictionary<ChunkKey, int>? future;
    long Limit => Scheduler.Policy.HotBytes;
    readonly object gate = new();
    readonly Dictionary<ChunkKey, (ReadOnlyMemory<byte> Bytes, byte[]? Owner, LinkedListNode<ChunkKey> Node)> memory = [];
    readonly Dictionary<byte[], int> owners = [];
    readonly LinkedList<ChunkKey> order = new();
    readonly Dictionary<ChunkKey, LocalChunk[]> ranges = [];
    // Registered ranges include active rebuild files, which must remain writable.
    internal LocalChunkReader RangeReader { get; } = new() { OpenFile = path => LocalChunkReader.Open(path, true) };
    long bytes;
    internal IoScheduler Scheduler { get; } = memoryPolicy == null ? new() : new() { Policy = memoryPolicy };

    public void Plan(Dictionary<ChunkKey, int> counts)
    {
        lock (gate)
        {
            memory.Clear(); owners.Clear(); order.Clear(); ranges.Clear(); bytes = 0;
            if (counts.Count == 0) { ranges.TrimExcess(); memory.TrimExcess(); owners.TrimExcess(); }
            future = counts;
        }
    }
    // The last planned consumer also retires the per-block resume estimate.
    public bool Consumed(Chunk chunk)
    {
        var key = chunk.Key;
        lock (gate)
        {
            if (future == null || !future.TryGetValue(key, out int left)) return false;
            if (left > 1) { future[key] = left - 1; return false; }
            future.Remove(key);
            ranges.Remove(key);
            Remove(key);
            return true;
        }
    }
    public bool HasCandidate(ChunkKey key) { lock (gate) return memory.ContainsKey(key) || ranges.ContainsKey(key); }
    public ReadOnlyMemory<byte>? Hot(Chunk chunk, bool promote = false)
    {
        lock (gate)
        {
            while (bytes > Limit && order.Last != null) Evict();
            if (!memory.TryGetValue(chunk.Key, out var value)) return null;
            if (promote)
            {
                order.Remove(value.Node);
                order.AddFirst(value.Node);
            }
            return value.Bytes;
        }
    }
    public IEnumerable<LocalChunk> Locations(Chunk chunk) { lock (gate) return ranges.GetValueOrDefault(chunk.Key) ?? []; }
    public void Remember(Chunk chunk, ReadOnlyMemory<byte> data)
    {
        byte[]? owner = MemoryMarshal.TryGetArray(data, out var backing) ? backing.Array : null;
        int charge = owner?.Length ?? data.Length;
        if (charge > Limit / 4) return;
        lock (gate)
        {
            var key = chunk.Key;
            if (future?.GetValueOrDefault(key) <= 1 || memory.ContainsKey(key)) return;
            // Count the incoming slice first so evicting its siblings cannot release their shared buffer.
            if (owner == null || CollectionsMarshal.GetValueRefOrAddDefault(owners, owner, out _)++ == 0)
                bytes += charge;
            while (order.Last != null && (bytes > Limit || memory.Count >= 8192))
                Evict();
            memory.Add(key, (data, owner, order.AddFirst(key)));
        }
    }
    void Evict()
    {
        var last = order.Last!;
        int lowest = future?.GetValueOrDefault(last.Value) ?? 0;
        int examined = 0;
        for (var candidate = last.Previous; candidate != null && lowest > 0 && examined++ < 64; candidate = candidate.Previous)
        {
            int remaining = future!.GetValueOrDefault(candidate.Value);
            if (remaining >= lowest) continue;
            last = candidate;
            lowest = remaining;
        }
        Remove(last.Value);
    }
    void Remove(ChunkKey key)
    {
        if (!memory.Remove(key, out var old)) return;
        if (old.Owner == null) bytes -= old.Bytes.Length;
        else if (--owners[old.Owner] == 0) { owners.Remove(old.Owner); bytes -= old.Owner.Length; }
        order.Remove(old.Node);
    }
    public void Register(string path, List<Chunk> chunks) => Register(path, CollectionsMarshal.AsSpan(chunks));
    public void Register(string path, ReadOnlySpan<Chunk> chunks, bool verifying = false)
    {
        // Bound the lock hold even when publishing a very large file.
        const int batch = 64;
        for (int start = 0; start < chunks.Length; start += batch)
            lock (gate)
                foreach (var chunk in chunks.Slice(start, Math.Min(batch, chunks.Length - start)))
                {
                    // During resume verification the current block still counts as a consumer.
                    if (future != null && future.GetValueOrDefault(chunk.Key) <= (verifying ? 1 : 0)) continue;
                    ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(ranges, chunk.Key, out _);
                    ReadOnlySpan<LocalChunk> old = slot;
                    if (old is [var first, ..] && first.Path == path && first.Offset == chunk.Offset) continue;
                    // Readers can still be enumerating the old array outside the lock.
                    var location = new LocalChunk(path, chunk.Offset);
                    int at = old.IndexOf(location);
                    slot = at < 0 ? [location, .. old[..Math.Min(3, old.Length)]]
                        : [location, .. old[..at], .. old[(at + 1)..]];
                }
    }
    public void Dispose()
    {
        RangeReader.Dispose();
        Plan([]);
    }
}
