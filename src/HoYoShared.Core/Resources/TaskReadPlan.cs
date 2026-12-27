namespace HoYoShared.Core;

internal sealed record LocalReadPlan(string Path, long Offset, int Size)
{
    internal const int MaxBytes = 1024 * 1024;
}

// Windows are planned across target files, in source order, without reading payloads.
internal sealed class TaskReadPlan(TaskReadPlan? parent = null)
{
    public ConcurrentDictionary<AssetKey, Lazy<Task<string>>> FileJobs => LazyInitializer.EnsureInitialized(ref field);
    public Lazy<ChunkCache.Lookup?>? CacheIndex { get; init; }
    public bool MayBeCached(Chunk chunk, bool unknown = true) => CacheIndex?.Value?.Contains(chunk.Md5) ?? unknown;
    public HashSet<ChunkKey>? Deferred { get; init; }
    public Func<IReadOnlyCollection<ChunkKey>, TaskReadPlan, TaskReadPlan>? Repair { get; init; }
    public bool Resuming { get; init; }
    public Dictionary<ChunkKey, List<LocalChunk>> Index { get => LazyInitializer.EnsureInitialized(ref field); init; }
    public ProviderMap Providers { get => LazyInitializer.EnsureInitialized(ref field); init; }
    public Lazy<HashSet<string>>? Domestic { get; init; }
    public Lazy<ProviderMap>? Alternatives { get; init; }
    readonly Lazy<ConcurrentDictionary<string, long>> failed = parent?.failed ?? new();
    readonly Lazy<ConcurrentDictionary<string, byte>> noRange = parent?.noRange ?? new();
    public void RejectRange(string prefix) => noRange.Value.TryAdd(prefix, 0);
    public bool CanResume(Entry file, Chunk chunk) => file.Download.Compression == 0
        && (chunk.CompressedMd5.Length == 0 || chunk.CompressedMd5 == chunk.Md5)
        && (!noRange.IsValueCreated || !noRange.Value.ContainsKey(file.Download.UrlPrefix));
    readonly Lazy<ConcurrentDictionary<(string Path, long Offset, ChunkKey Key), byte>> damaged = parent?.damaged ?? new();
    public bool Rejected(LocalChunk range, Chunk chunk) => damaged.IsValueCreated && damaged.Value.ContainsKey((range.Path, range.Offset, chunk.Key));
    public void Reject(LocalChunk range, Chunk chunk)
    {
        if (damaged.Value.Count < 4096) damaged.Value.TryAdd((range.Path, range.Offset, chunk.Key), 0);
    }
    public ConcurrentDictionary<string, long> FailedSources => failed.Value;
    internal const long RetryMilliseconds = 60_000;
    // Reserve one real download for the recovery attempt. Estimates never consume it.
    public long? TryProbe(string prefix)
    {
        if (!failed.IsValueCreated || !FailedSources.TryGetValue(prefix, out long due)) return null;
        long now = Environment.TickCount64, next = now + RetryMilliseconds;
        return now >= due && FailedSources.TryUpdate(prefix, next, due) ? next : null;
    }
    public bool IsFailed(string prefix) => failed.IsValueCreated && FailedSources.ContainsKey(prefix);
    public Dictionary<ChunkKey, LocalReadPlan> Windows { get => LazyInitializer.EnsureInitialized(ref field); init; }
    public ChunkSource Provider(Entry entry, Chunk chunk) => Providers.GetValueOrDefault(chunk.Key, (entry, chunk));

    public ChunkSource? Alternate(Chunk chunk) =>
        Alternatives?.Value.TryGetValue(chunk.Key, out var peer) == true ? peer : null;

    public (int Prefix, long Bytes) Estimate(ChunkSource source, int prefix) =>
        prefix > 0 && CanResume(source.File, source.Chunk)
            ? (prefix, source.Chunk.Size - prefix) : (0, source.Chunk.TransferSize);

    public ChunkSource First(ChunkSource primary, int prefix)
    {
        var (file, chunk) = primary;
        // Decoded bytes are only a valid Range offset for an equivalent raw block.
        if (IsFailed(file.Download.UrlPrefix)) return Alternate(chunk) ?? primary;
        return prefix > 0 && file.Download.Compression == 1 && chunk.Size - prefix < chunk.TransferSize
            && Domestic?.Value.Contains(file.Download.UrlPrefix) != true
            && Alternate(chunk) is { } peer && CanResume(peer.File, peer.Chunk) ? peer : primary;
    }

    // ResourceIndex already limits candidates to the requested blocks.
    public static Dictionary<ChunkKey, LocalReadPlan> Create(
        IReadOnlyDictionary<ChunkKey, List<LocalChunk>> index, int maximum, CancellationToken token = default)
    {
        if (index.Count < 2) return [];
        var groups = index.Where(p =>
        {
            token.ThrowIfCancellationRequested();
            return p.Key.Size > 0 && p.Key.Size <= maximum && p.Value.Count != 0;
        }).GroupBy(p => p.Value[0].Path, p => (p.Key, Offset: p.Value[0].Offset), StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<ChunkKey, LocalReadPlan>();
        foreach (var source in groups)
        {
            token.ThrowIfCancellationRequested();
            if (source.Count() < 2) continue;
            var ordered = StableOrder.By(source, x => x.Offset, token);
            for (int first = 0; first < ordered.Count;)
            {
                token.ThrowIfCancellationRequested();
                int end = first + 1;
                long offset = ordered[first].Offset, length = ordered[first].Key.Size;
                while (end < ordered.Count && ordered[end].Offset == offset + length && length + ordered[end].Key.Size <= maximum)
                { length += ordered[end].Key.Size; end++; }
                if (end - first > 1)
                {
                    var plan = new LocalReadPlan(source.Key, offset, (int)length);
                    for (int i = first; i < end; i++)
                        result[ordered[i].Key] = plan;
                }
                first = end;
            }
        }
        return result;
    }
    public IEnumerable<Entry> Order(IEnumerable<Entry> entries, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Index.Count == 0) return entries;
        LocalChunk? FirstSource(Entry entry)
        {
            token.ThrowIfCancellationRequested();
            foreach (var chunk in entry.Chunks)
            {
                token.ThrowIfCancellationRequested();
                if (Index.GetValueOrDefault(chunk.Key) is [var first, ..]) return first;
            }
            return null;
        }
        return StableOrder.By(entries, FirstSource, token, SourceOrder);
    }

    static readonly IComparer<LocalChunk?> SourceOrder = Comparer<LocalChunk?>.Create((a, b) =>
    {
        if (a == null || b == null) return (a == null).CompareTo(b == null);
        int path = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        return path != 0 ? path : a.Offset.CompareTo(b.Offset);
    });
}
