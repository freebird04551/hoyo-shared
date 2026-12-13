namespace HoYoShared.Core;

internal sealed class ResourcePreparation(WorkspaceContext context) : IDisposable
{
    readonly ChunkRequests<ReadOnlyMemory<byte>> chunks = new();
    readonly ChunkRequests<StreamedBlock> streamed = new(block => block.Dispose());
    Dictionary<(string, int), LocalReadPlan> taskWindows = [];
    readonly LocalChunkReader localChunks = new();
    readonly ChunkCache chunkCache = new(context.Workspace.CacheDir);
    readonly BlockReuse reuse = new();
    readonly object cacheGate = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long), Lazy<Task<string>>> fileJobs = new();
    ResourceIndex? resourceIndex;
    RebuildStore? rebuildStore;
    Official official => context.Official;
    IoScheduler io => Scheduler;
    public IoScheduler Scheduler => reuse.Scheduler;
    public ResourceIndex Index => resourceIndex ??= new(c.DataDir);
    public RebuildStore Rebuilds { get { lock (cacheGate) return rebuildStore ??= new(c, reuse); } }
    public void ResetJobs() => fileJobs.Clear();
    public void ClearLocalReaders() => localChunks.Clear();
    public void ClearReaders() { localChunks.Clear(); reuse.ClearHandles(); }
    public void PlanReads(Entry[] targets, IReadOnlySet<(string, int)> wanted, Dictionary<(string, int), List<LocalChunk>> index)
    { reuse.Plan(targets); RefreshReads(wanted, index); }
    public void RefreshReads(IReadOnlySet<(string, int)> wanted, Dictionary<(string, int), List<LocalChunk>> index)
        => taskWindows = TaskReadPlan.Create(wanted, index, io.Policy.WindowBytes);
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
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
    async Task<ReadOnlyMemory<byte>> ReadChunk(Entry entry, Chunk chunk, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> cnProviders, CancellationToken token, LocalReadPlan? plan)
    {
        token.ThrowIfCancellationRequested();
        if (await reuse.Read(chunk, token) is { } reused)
            return reused;
        if (index.TryGetValue((chunk.Md5, chunk.Size), out var locations))
        {
            foreach (var loc in locations)
            {
                try
                {
                    var raw = await io.Read(loc.Path, loc.Offset, () => localChunks.Read(loc.Path, loc.Offset, chunk.Size, token, plan), token);
                    if (Hashes.DigestMemory(raw) == chunk.Md5)
                        return raw;
                }
                catch (IOException) { }
            }
        }
        if (await io.Run(c.CacheDir, () => chunkCache.Read(chunk, token, (read, total) => progress.Bytes($"读取缓存块 · {entry.Name}", read, total)), token) is { } cached)
            return cached;
        var (file, ch) = cnProviders.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
        byte[] data = await io.Network(() => official.DownloadChunk(file, ch, token), token, ch.CompressedSize);
        if (data.Length != chunk.Size || Hashes.Digest(data) != chunk.Md5)
            throw new InvalidDataException("解压资源块校验失败。");
        return data;
    }
    async Task StreamToSession(Entry entry, Chunk chunk, RebuildStore.Session session, int at, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, CancellationToken token)
    {
        long writtenThrough = 0;
        async Task Write(long offset, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            context.BeforeWrite();
            int previous = (int)Math.Clamp(writtenThrough - offset, 0, bytes.Length);
            await io.Run(session.DataPath, () => session.WriteRange(at, offset, bytes, ct, previous), ct, bytes.Length, count => count);
            writtenThrough = Math.Max(writtenThrough, offset + bytes.Length);
        }
        try
        {
            await streamed.Use((chunk.Md5, chunk.Size), shared => session.Transfer(async () =>
            {
                if (reuse.Hot(chunk) is { } hot)
                    await Write(0, hot, shared);
                else
                {
                    bool found = false;
                    foreach (var candidate in reuse.Locations(chunk).Select(value => (Location: value, Partial: Paths.Inside(value.Path, c.Layout.Rebuild) && value.Path.EndsWith(".data", StringComparison.OrdinalIgnoreCase))).Concat((index.GetValueOrDefault((chunk.Md5, chunk.Size)) ?? []).Select(value => (Location: value, Partial: false))))
                    {
                        try
                        {
                            using var source = new StreamedBlock(candidate.Location.Path, candidate.Location.Offset, chunk, writable: candidate.Partial);
                            await source.CopyTo(session, at, Write, io, shared);
                            found = true;
                            break;
                        }
                        catch (IOException) { }
                    }
                    if (!found)
                        found = await chunkCache.Stream(chunk, Write, io, shared);
                    if (!found)
                    {
                        var (file, download) = providers.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
                        await io.Network(async () => { await official.StreamChunk(file, download, Write, io, shared); return true; }, shared, download.CompressedSize);
                    }
                }
                session.Commit(at, shared);
                return new StreamedBlock(session.DataPath, chunk.Offset, chunk, session, at, true);
            }), async source => { await source.CopyTo(session, at, Write, io, token); session.Commit(at, token); return true; }, token);
        }
        catch (BlockWriteFailure error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw(); throw; }
    }
    public async Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes, CancellationToken token, int parallelChunks)
    {
        ManifestParser.Validate(entry);
        if (hashes == null || !c.Game.CanShare(entry))
        { await ReconstructFile(entry, target, index, providers, hashes, token, parallelChunks); return; }
        var key = (entry.Md5, entry.Size);
        var job = fileJobs.GetOrAdd(key, _ => new(async () =>
        {
            await ReconstructFile(entry, target, index, providers, hashes, token, parallelChunks);
            return target;
        }));
        try
        {
            string ready = await job.Value.WaitAsync(token);
            if (!Paths.Equal(ready, target))
            {
                context.BeforeWrite();
                hashes.PublishVerified(ready, target, entry, true);
                reuse.Register(target, entry.Chunks);
            }
        }
        catch { fileJobs.TryRemove(key, out _); throw; }
    }
    async Task ReconstructFile(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes, CancellationToken token, int parallelChunks)
    {
        token.ThrowIfCancellationRequested();
        using var ownedHashes = hashes == null ? new Hashes(c.DataDir, token, (e, read) => progress.Bytes($"校验重建文件 {e.Name}", read, e.Size)) : null;
        official.Progress = value => { if (value.Retry) io.Retry(); progress.Transfer(value); };
        if (OperationMetrics.Active.Value is { } metrics) Interlocked.Add(ref metrics.RebuildBytes, entry.Size);
        var readPlans = LocalReadPlan.Create(entry, index, io.Policy.WindowBytes);
        progress.Bytes("重建 " + entry.Name, 0, entry.Size, true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var session = Rebuilds.Open(entry, target);
        string temp = session.DataPath;
        try
        {
            {
                long written = await io.Run(temp, () => session.Verify(token, (done, total) => progress.Bytes($"核对续做资源 {entry.Name}", done, total)), token);
                // A rolling window keeps reads running while completed chunks are written.
                using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pending = new Dictionary<int, Task<(ReadOnlyMemory<byte> Bytes, bool Stored, IDisposable Lease)>>();
                int next = 0, nextWrite = 0;
                void Fill()
                {
                    while (pending.Count < parallelChunks && next < session.Chunks.Count)
                    {
                        int at = next++;
                        if (!session.Contains(at))
                            pending.Add(at, Read(at));
                    }
                }
                async Task<(ReadOnlyMemory<byte>, bool, IDisposable)> Read(int at)
                {
                    var chunk = session.Chunks[at];
                    bool streaming = chunk.Size >= 4 * 1024 * 1024;
                    var lease = await io.Reserve(streaming && official is StreamingOfficial ? BlockFlow.ReservedBytes : checked(chunk.Size * 2), reads.Token);
                    try
                    {
                        if (streaming)
                        {
                            await StreamToSession(entry, chunk, session, at, index, providers, reads.Token);
                            return (ReadOnlyMemory<byte>.Empty, true, lease);
                        }
                        var bytes = await chunks.Get((chunk.Md5, chunk.Size), shared => ReadChunk(entry, chunk, index, providers, shared, taskWindows.GetValueOrDefault((chunk.Md5, chunk.Size)) ?? readPlans.GetValueOrDefault(chunk)), reads.Token);
                        reuse.Remember(chunk, bytes);
                        return (bytes, false, lease);
                    }
                    catch { lease.Dispose(); throw; }
                }
                try
                {
                    Fill();
                    while (pending.Count > 0)
                    {
                        if (!pending.Values.Any(task => task.IsCompleted))
                            await Task.WhenAny(pending.Values);
                        // Briefly coalesce adjacent completions, then bypass a stalled gap.
                        if (!pending.Values.Any(task => task.IsFaulted || task.IsCanceled)
                            && pending.TryGetValue(nextWrite, out var adjacent) && !adjacent.IsCompleted)
                            await Task.WhenAny(adjacent, Task.Delay(2, reads.Token));
                        var completed = pending.FirstOrDefault(item => item.Value.IsFaulted || item.Value.IsCanceled);
                        if (completed.Value == null)
                            completed = pending.Where(item => item.Value.IsCompletedSuccessfully).MinBy(item => item.Key);
                        int at = completed.Key;
                        pending.Remove(at);
                        var part = await completed.Value;
                        using (part.Lease)
                        {
                            context.BeforeWrite();
                            if (!part.Stored)
                                await io.Run(temp, async () => { await session.Write(at, part.Bytes, token); return true; }, token, part.Bytes.Length);
                            written += session.Chunks[at].Size;
                            reuse.Consumed(session.Chunks[at]);
                            progress.Bytes($"重建 {entry.Name}", written, entry.Size);
                        }
                        nextWrite = at + 1;
                        while (nextWrite < session.Chunks.Count && session.Contains(nextWrite))
                            nextWrite++;
                        Fill();
                    }
                }
                finally
                {
                    reads.Cancel();
                    try
                    { await Task.WhenAll(pending.Values); }
                    catch { /* Preserve the failing read or cancellation. */ }
                    foreach (var task in pending.Values)
                        if (task.IsCompletedSuccessfully)
                            task.Result.Lease.Dispose();
                }
                progress.Report("正在将重建文件写入磁盘：" + entry.Name, true);
                session.CloseData();
            }
            progress.Report("校验重建文件：" + entry.Name, true);
            using var verified = await io.Run(temp, () => Task.FromResult((hashes ?? ownedHashes!).VerifyForPublish(temp, entry, true, token)), token)
                ?? throw new InvalidDataException("重建文件校验失败：" + entry.Name);
            token.ThrowIfCancellationRequested();
            context.BeforeWrite();
            localChunks.Clear();
            verified.Publish(target, false);
            session.Published(target);
            progress.Bytes("重建完成 " + entry.Name, entry.Size, entry.Size, true);
        }
        catch
        {
            await session.DrainTransfers();
            try
            { session.Checkpoint(); }
            catch { /* Keep the original error; the last durable checkpoint remains reusable. */ }
            throw;
        }
    }
    // Payload capture owns the aggregate transfer budget; direct writes reserve
    // their chunk budget in SharedPatches before invoking this operation.
    public async Task TransferPatch(Entry entry, Chunk chunk,
        Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write,
        Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, CancellationToken token)
    {
        var (provider, part) = providers.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
        bool streaming = chunk.Size >= 4 * 1024 * 1024;
        if (!streaming)
        {
            var bytes = await ReadChunk(entry, chunk, index, providers, token, null);
            reuse.Remember(chunk, bytes);
            await write(0, bytes, token);
        }
        else if (!await chunkCache.Stream(chunk, write, io, token))
            await io.Network(async () => { await official.StreamChunk(provider, part, write, io, token); return true; }, token, part.CompressedSize);
    }
    public void Dispose() { localChunks.Dispose(); reuse.Dispose(); resourceIndex?.Dispose(); }
}
