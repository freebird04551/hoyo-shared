namespace HoYoShared.Core;

internal sealed class ResourcePreparation : IDisposable
{
    readonly WorkspaceContext context;
    readonly BlockReuse reuse = new();
    public ChunkResolver Resolver { get; }
    public ResourcePreparation(WorkspaceContext context)
    {
        this.context = context;
        Resolver = new(context, reuse);
        context.Official.Progress = value => { if (value.Retry) Scheduler.Retry(); context.Progress.Transfer(value); };
    }
    readonly object cacheGate = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long), Lazy<Task<string>>> fileJobs = new();
    ResourceIndex? resourceIndex;
    RebuildStore? rebuildStore;
    public IoScheduler Scheduler => reuse.Scheduler;
    public ResourceIndex Index => resourceIndex ??= new(c.DataDir);
    public RebuildStore Rebuilds { get { lock (cacheGate) return rebuildStore ??= new(c, reuse); } }
    public void ResetJobs() => fileJobs.Clear();
    public void ClearLocalReaders() => Resolver.Clear();
    public void ClearReaders() { Resolver.Clear(); reuse.ClearHandles(); }
    public void PlanReads(ChunkDemand demand, Dictionary<(string, int), List<LocalChunk>> index)
    {
        reuse.Plan(demand.Frequency);
        RefreshReads(demand.Wanted, index);
    }
    public void RefreshReads(IReadOnlySet<(string, int)> wanted, Dictionary<(string, int), List<LocalChunk>> index)
        => Resolver.Windows = TaskReadPlan.Create(wanted, index, Scheduler.Policy.WindowBytes);
    Workspace c => context.Workspace;
    public static Dictionary<(string, int), (Entry, Chunk)> Providers(Manifest cn, IReadOnlySet<(string, int)>? wanted = null)
    {
        var providers = new Dictionary<(string, int), (Entry, Chunk)>();
        if (wanted?.Count == 0)
            return providers;
        foreach (var e in cn.Entries)
            foreach (var ch in e.Chunks)
                if (wanted == null || wanted.Contains((ch.Md5, ch.Size)))
                    providers.TryAdd((ch.Md5, ch.Size), (e, ch));
        return providers;
    }
    public static void AddIndex(Dictionary<(string, int), List<LocalChunk>> index, Manifest? meta, string root, CancellationToken token = default, Action<string>? report = null, string label = "查找本地资源", IReadOnlySet<(string, int)>? wanted = null)
    {
        token.ThrowIfCancellationRequested();
        if (meta is null)
        {
            report?.Invoke(label + "：暂无可用清单。");
            return;
        }
        var scan = new StageProgress(report ?? (_ => { }));
        int candidates = 0;
        scan.StartCount(label, meta.Entries.Count, "项");
        try
        {
            foreach (var e in meta.Entries)
            {
                token.ThrowIfCancellationRequested();
                scan.Report($"候选块 {candidates} 个 · {e.Name}");
                if (wanted != null && !e.Chunks.Any(ch => wanted.Contains((ch.Md5, ch.Size))))
                { scan.Advance($"候选块 {candidates} 个 · {e.Name}"); continue; }
                string p = Paths.Safe(root, e.Name);
                if (File.Exists(p))
                    foreach (var ch in e.Chunks)
                    {
                        token.ThrowIfCancellationRequested();
                        if (wanted != null && !wanted.Contains((ch.Md5, ch.Size))) continue;
                        if (ch.Offset < 0 || ch.Size < 0 || ch.Offset > e.Size - ch.Size || !Hashes.IsDigest(ch.Md5))
                            continue;
                        if (!index.TryGetValue((ch.Md5, ch.Size), out var list))
                            index[(ch.Md5, ch.Size)] = list = [];
                        if (list.Count < 4)
                        {
                            list.Add(new(p, ch.Offset));
                            candidates++;
                        }
                    }
                scan.Advance($"候选块 {candidates} 个 · {e.Name}");
            }
        }
        finally { scan.EndStage(); }
    }
    public async Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes, CancellationToken token, int parallelChunks)
    {
        ManifestParser.Validate(entry);
        var executor = new RebuildExecutor(context, Resolver, Rebuilds, entry, index, providers, parallelChunks);
        if (hashes == null || !c.Game.CanShare(entry))
        { await executor.Run(target, hashes, token); return; }
        var key = (entry.Md5, entry.Size);
        var job = fileJobs.GetOrAdd(key, _ => new(async () =>
        {
            await executor.Run(target, hashes, token);
            return target;
        }));
        // The producer owns the session. A cancelled waiter cannot release its
        // workspace, hashes or payload budget while the producer is still writing.
        string ready;
        try { ready = await job.Value; }
        catch { fileJobs.TryRemove(new(key, job)); throw; }
        token.ThrowIfCancellationRequested();
        if (Paths.Equal(ready, target)) return;
        context.BeforeWrite();
        hashes.PublishVerified(ready, target, entry, true);
        reuse.Register(target, entry.Chunks);
    }
    public void Dispose() { Resolver.Dispose(); reuse.Dispose(); resourceIndex?.Dispose(); }
}
