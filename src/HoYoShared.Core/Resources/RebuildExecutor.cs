namespace HoYoShared.Core;

// One file, one bounded set of reads. Each completed part owns its reservation until written.
internal sealed class RebuildExecutor(WorkspaceContext context, ChunkResolver resolver, RebuildStore store, Entry entry,
    TaskReadPlan sources, Chunk[] chunks)
{
    readonly record struct Part(ReadOnlyMemory<byte>? Bytes, IDisposable Lease);
    readonly Dictionary<int, Task<Part>> pending = [];
    IoScheduler io => resolver.Reuse.Scheduler;
    StageProgress progress => context.Progress;
    const int CoalesceMilliseconds = 2;
    bool reportedResume;

    public async Task<string> Run(string target, Hashes hashes, CancellationToken token, Native.FileStamp? original,
        Native.FileInfo? live, bool[]? deferred)
    {
        token.ThrowIfCancellationRequested();
        if (OperationMetrics.Current is { } metrics) Interlocked.Add(ref metrics.RebuildBytes, entry.Size);
        progress.Bytes("重建 " + entry.Name, 0, entry.Size, true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string? retryId = null;
        while (true)
        {
            using var session = store.Open(entry, target, chunks, live, retryId);
            string temp = session.DataPath;
            bool checkOnly = retryId == null && session.CheckWholeFirst;
            try
            {
                if (!checkOnly) await Transfer(session, token, deferred);
                progress.ReportNow("正在将重建文件写入磁盘：" + entry.Name);
                session.CloseData();
                progress.ReportNow("校验重建文件：" + entry.Name);
                using var verified = await io.Run(temp, () => Task.FromResult(hashes.VerifyForPublish(temp, entry, true, token)), token);
                if (verified == null)
                {
                    // A completed journal can avoid the block pass, never the final digest or target checks.
                    if (!checkOnly && (live == null || deferred == null)) throw new InvalidDataException("重建文件校验失败：" + entry.Name);
                    if (live != null)
                    {
                        var current = Native.TryStat(target, confirmPath: true);
                        if (current?.Id != session.DataId || current.Links != live.Links || current.Length != entry.Size || Native.HasStreams(target))
                            throw new InvalidDataException("重建文件校验失败：" + entry.Name);
                        live = current;
                        deferred = null;
                    }
                    retryId = session.DataId;
                    continue;
                }
                if (checkOnly || deferred != null)
                    foreach (var chunk in chunks) { token.ThrowIfCancellationRequested(); Consumed(chunk); }
                token.ThrowIfCancellationRequested();
                context.BeforeWrite();
                if (original != null || live != null) resolver.LocalChunks.Clear(target);
                if (verified.Identity != session.DataId || live == null && Native.TryStamp(target, confirmPath: true) != original
                    || live != null && Native.TryStamp(target, confirmPath: true)?.Id != live.Id
                    || !Paths.IsCanonical(target))
                    throw new IOException("重建文件或发布目标已被替换：" + entry.Name);
                if (live == null) verified.Publish(target, link: false, replace: original != null);
                session.Published(target);
                progress.Bytes("重建完成 " + entry.Name, entry.Size, entry.Size, true);
                return target;
            }
            catch
            {
                await session.DrainTransfers();
                try { session.Checkpoint(); }
                catch { /* Preserve the original error and last durable checkpoint. */ }
                throw;
            }
        }
    }

    void Consumed(Chunk chunk) => progress.Supplied(chunk, resolver.Reuse.Consumed(chunk));

    async Task Transfer(RebuildStore.Session session, CancellationToken token, bool[]? deferred)
    {
        long written = await io.Run(session.DataPath, () => session.Verify(token,
            (done, total) => progress.Bytes($"核对续做资源 {entry.Name}", done, total), deferred), token);
        // Resolve only missing ranges in this file, after verification and before the first read.
        TaskReadPlan? repair = null;
        TaskReadPlan Plan(int at) => sources.Deferred?.Contains(chunks[at].Key) == true
            ? repair ??= sources.Repair!(session.Missing(at, token).Select(i => chunks[i].Key)
                .Where(sources.Deferred.Contains).ToHashSet(), sources)
            : sources;
        if (!reportedResume && written < entry.Size && (sources.Resuming && written > 0 || session.HasPrefixes))
        {
            Dictionary<ChunkKey, long> missing = [];
            long partial = 0;
            foreach (int i in session.Missing(0, token))
            {
                if (deferred?[i] == true) continue;
                ref long bytes = ref CollectionsMarshal.GetValueRefOrAddDefault(missing, chunks[i].Key, out bool seen);
                if (seen) continue;
                var plan = Plan(i);
                int prefix = resolver.ResumePrefix(session, i);
                var source = plan.First(plan.Provider(entry, chunks[i]), prefix);
                var (reused, transfer) = plan.Estimate(source, prefix);
                partial += reused;
                // Candidates affect estimates only. Expect restores the cost if verification fails.
                bool local = resolver.Reuse.HasCandidate(source.Chunk.Key) || plan.Index.ContainsKey(source.Chunk.Key)
                    || plan.MayBeCached(source.Chunk, unknown: false);
                if (!local) bytes = transfer;
            }
            if (written + partial > 0 && missing.Count > 0)
            {
                reportedResume = true;
                progress.Resume(entry, written, partial, missing, token);
            }
        }
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
        int next = 0;
        var readAhead = io.ReadAhead(session.DataPath);
        int? adjacent = io.HasSeekPenalty(session.DataPath) ? 0 : null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int width = readAhead();
                while (pending.Count < width && next < chunks.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int at = next++;
                    if (deferred?[at] == true) continue;
                    if (!session.Contains(at)) pending.Add(at, Read(session, at, Plan(at), reads.Token));
                    else if (deferred == null) Consumed(chunks[at]);
                }
                if (pending.Count == 0) break;
                int completed = await NextReady(adjacent, reads.Token);
                pending.Remove(completed, out var task);
                var part = await task!;
                using (part.Lease)
                {
                    context.BeforeWrite();
                    if (part.Bytes is { } bytes)
                        await io.Run(session.DataPath, async () => { await session.Write(completed, bytes, token); return true; }, token, bytes.Length);
                    var chunk = chunks[completed];
                    written += chunk.Size;
                    if (deferred == null) Consumed(chunk);
                    if (context.Updating) context.TransactionBoundary("block-written");
                    progress.Bytes($"重建 {entry.Name}", written, entry.Size);
                }
                // Already committed ranges break physical adjacency, including resumed chunks.
                if (adjacent.HasValue) adjacent = completed + 1;
            }
        }
        finally
        {
            reads.Cancel();
            foreach (var task in pending.Values)
            {
                try { (await task).Lease.Dispose(); }
                catch { /* The initiating error takes priority. */ }
            }
        }
    }

    async ValueTask<int> NextReady(int? adjacent, CancellationToken token)
    {
        int ready;
        while ((ready = FindReady()) < 0) await Task.WhenAny(pending.Values);
        if (adjacent is int at && pending.TryGetValue(at, out var near) && !near.IsCompleted
            && pending[ready] is { IsCompletedSuccessfully: true, Result.Bytes: not null })
        {
            await Task.WhenAny(near, Task.Delay(CoalesceMilliseconds, token));
            ready = FindReady();
        }
        return ready;
    }

    int FindReady()
    {
        int earliest = -1;
        foreach (var (at, task) in pending)
        {
            if (!task.IsCompleted) continue;
            if (!task.IsCompletedSuccessfully) return at;
            if (earliest < 0 || at < earliest) earliest = at;
        }
        return earliest;
    }

    async Task<Part> Read(RebuildStore.Session session, int at, TaskReadPlan planSources, CancellationToken token)
    {
        var chunk = chunks[at];
        var plan = planSources.Windows.GetValueOrDefault(chunk.Key);
        var lease = await io.Reserve(Math.Max(resolver.Reservation(chunk), plan?.Size ?? 0), token);
        try
        {
            if (chunk.Size < ChunkResolver.StreamThreshold)
                return new(await resolver.Buffered(entry, chunk, planSources, plan, token), lease);
            await resolver.StreamToSession(entry, chunk, session, at, planSources, token);
            return new(null, lease);
        }
        catch { lease.Dispose(); throw; }
    }
}
