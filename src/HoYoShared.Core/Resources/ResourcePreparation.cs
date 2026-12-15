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
        Rebuilds = new(context.Workspace, reuse);
        context.Official.Progress = value => { if (value.Retry) Scheduler.Retry(); context.Progress.Transfer(value); };
    }
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long), Lazy<Task<string>>> fileJobs = new();
    ResourceIndex? resourceIndex;
    public IoScheduler Scheduler => reuse.Scheduler;
    public ResourceIndex Index => resourceIndex ??= new(c.DataDir);
    public RebuildStore Rebuilds { get; }
    public void ResetJobs() => fileJobs.Clear();
    public void ClearReaders() { Resolver.Clear(); reuse.ClearHandles(); }
    public void PlanReads(ChunkDemand demand, Dictionary<(string, int), List<LocalChunk>> index)
    {
        reuse.Plan(demand.Frequency);
        RefreshReads(demand.Wanted, index);
    }
    public void RefreshReads(IReadOnlySet<(string, int)> wanted, Dictionary<(string, int), List<LocalChunk>> index)
        => Resolver.Windows = TaskReadPlan.Create(wanted, index, Scheduler.Policy.WindowBytes);
    Workspace c => context.Workspace;
    public static Dictionary<(string, int), (Entry, Chunk)> Providers(Manifest cn, IReadOnlySet<(string, int)> wanted)
    {
        var providers = new Dictionary<(string, int), (Entry, Chunk)>();
        if (wanted.Count == 0)
            return providers;
        foreach (var e in cn.Entries)
            foreach (var ch in e.Chunks)
                if (wanted.Contains((ch.Md5, ch.Size)))
                    providers.TryAdd((ch.Md5, ch.Size), (e, ch));
        return providers;
    }
    public static void AddStageIndex(Dictionary<(string, int), List<LocalChunk>> index, Manifest manifest,
        string root, IReadOnlySet<(string, int)> wanted, StageProgress scan, string label, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int candidates = 0;
        try
        {
            scan.StartCount(label, manifest.Entries.Count, "项");
            foreach (var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                scan.Report($"候选块 {candidates} 个 · {entry.Name}");
                string? path = null;
                foreach (var chunk in entry.Chunks)
                {
                    token.ThrowIfCancellationRequested();
                    var key = (chunk.Md5, chunk.Size);
                    if (!wanted.Contains(key)) continue;
                    if (path == null)
                    {
                        path = Paths.Safe(root, entry.Name);
                        if (!File.Exists(path)) break;
                    }
                    if (chunk.Offset < 0 || chunk.Size < 0 || chunk.Offset > entry.Size - chunk.Size || !Hashes.IsDigest(chunk.Md5))
                        continue;
                    if (!index.TryGetValue(key, out var list)) index[key] = list = [];
                    if (list.Count >= 4) continue;
                    list.Add(new(path, chunk.Offset));
                    candidates++;
                }
                scan.Advance($"候选块 {candidates} 个 · {entry.Name}");
            }
        }
        finally { scan.EndStage(); }
    }
    public async Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes, CancellationToken token)
    {
        ManifestParser.Validate(entry);
        var executor = new RebuildExecutor(context, Resolver, Rebuilds, entry, index, providers, Scheduler.Policy.Files);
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
