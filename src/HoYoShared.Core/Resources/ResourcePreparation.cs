namespace HoYoShared.Core;

internal sealed class ResourcePreparation : IDisposable
{
    readonly WorkspaceContext context;
    public ChunkResolver Resolver { get; }
    public ResourcePreparation(WorkspaceContext context)
    {
        this.context = context;
        Resolver = new(context);
        Rebuilds = new(context.Workspace, Resolver.Reuse);
        context.Official.Progress = value => { if (value.Retry) Scheduler.Retry(); context.Progress.Transfer(value); };
    }
    ResourceIndex? resourceIndex;
    public IoScheduler Scheduler => Resolver.Reuse.Scheduler;
    public ResourceIndex Index => resourceIndex ??= new(context.Workspace.DataDir);
    public RebuildStore Rebuilds { get; }
    public void ClearReaders(string? path = null) { Resolver.LocalChunks.Clear(path); Resolver.Reuse.RangeReader.Clear(path); }
    public static ProviderMap Providers(IEnumerable<Manifest> manifests,
        IReadOnlyCollection<ChunkKey> wanted, CancellationToken token = default, ProviderMap? primary = null)
    {
        if (wanted.Count == 0) return [];
        var providers = new ProviderMap(primary == null ? wanted.Count : 0);
        // With a single primary node, its entries cannot supply any alternative.
        string Prefix(Entry file) { token.ThrowIfCancellationRequested(); return file.Download.UrlPrefix; }
        string? skip = primary?.Values.FirstOrDefault().File?.Download.UrlPrefix;
        if (primary != null && primary.Values.Any(source => Prefix(source.File) != skip)) skip = null;
        foreach (var e in manifests.SelectMany(m => m.Entries))
        {
            string prefix = Prefix(e);
            if (skip != null && prefix == skip) continue;
            foreach (var ch in e.Chunks)
            {
                token.ThrowIfCancellationRequested();
                if (wanted.Contains(ch.Key) && (primary == null || skip != null || primary[ch.Key].File.Download.UrlPrefix != prefix)
                    && providers.TryAdd(ch.Key, (e, ch)) && providers.Count == wanted.Count) return providers;
            }
        }
        return providers;
    }
    public async Task Reconstruct(Entry entry, string target, TaskReadPlan sources, Hashes hashes, CancellationToken token,
        Native.FileStamp? expected = null, Native.FileInfo? live = null, bool[]? deferred = null, Chunk[]? validated = null, ManifestCatalog? catalog = null)
    {
        // Validate every target before joining a shared job. Only the producer needs an executor.
        var chunks = validated ?? ManifestParser.Validate(entry, context.Token).ToArray();
        Task<string> Build() => new RebuildExecutor(context, Resolver, Rebuilds, entry, sources, chunks)
            .Run(target, hashes, token, expected, live, deferred);
        if (!context.Workspace.Game.CanShare(entry) || catalog?.Assets.GetValueOrDefault(entry.Key)?.Count == 1)
        { await Build(); return; }
        var job = sources.FileJobs.GetOrAdd(entry.Key, _ => new(Build));
        // The producer owns the session. A cancelled waiter cannot release its
        // workspace, hashes or payload budget while the producer is still writing.
        string ready;
        try { ready = await job.Value; }
        catch { sources.FileJobs.TryRemove(new(entry.Key, job)); throw; }
        token.ThrowIfCancellationRequested();
        if (Paths.Equal(ready, target)) return;
        context.BeforeWrite();
        hashes.LinkVerified(ready, target, entry, expected, token);
        Resolver.Reuse.Register(target, entry.Chunks);
    }
    public void Dispose() { Resolver.Dispose(); resourceIndex?.Dispose(); }
}
