namespace HoYoShared.Core;

// One file, one bounded set of reads. Each completed part owns its reservation until written.
internal sealed class RebuildExecutor(WorkspaceContext context, ChunkResolver resolver, RebuildStore store, Entry entry,
    Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, int width)
{
    readonly record struct Part(ReadOnlyMemory<byte> Bytes, bool Stored, IDisposable Lease);
    readonly Dictionary<int, Task<Part>> pending = new(width);
    IoScheduler io => resolver.Reuse.Scheduler;
    StageProgress progress => context.Progress;
    readonly Dictionary<(string, int), LocalReadPlan> windows = resolver.Windows
        ?? TaskReadPlan.Create([entry], index, resolver.Reuse.Scheduler.Policy.WindowBytes);
    const int CoalesceMilliseconds = 2;

    public async Task Run(string target, Hashes? hashes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = Native.TryStamp(target, confirmPath: true);
        using var local = hashes == null ? new Hashes(context.Workspace.DataDir, token,
            (e, read) => progress.Bytes($"校验重建文件 {e.Name}", read, e.Size)) : null;
        if (OperationMetrics.Active.Value is { } metrics) Interlocked.Add(ref metrics.RebuildBytes, entry.Size);
        progress.Bytes("重建 " + entry.Name, 0, entry.Size, true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var session = store.Open(entry, target);
        string temp = session.DataPath;
        try
        {
            long written = await io.Run(temp, () => session.Verify(token,
                (done, total) => progress.Bytes($"核对续做资源 {entry.Name}", done, total)), token);
            await Transfer(session, written, token);
            progress.Report("正在将重建文件写入磁盘：" + entry.Name, true);
            session.CloseData();
            progress.Report("校验重建文件：" + entry.Name, true);
            using var verified = await io.Run(temp, () => Task.FromResult((hashes ?? local!).VerifyForPublish(temp, entry, true, token)), token)
                ?? throw new InvalidDataException("重建文件校验失败：" + entry.Name);
            token.ThrowIfCancellationRequested();
            context.BeforeWrite();
            resolver.Clear();
            if (verified.Identity != session.DataId || Native.TryStamp(target, confirmPath: true) != original
                || !Paths.Equal(Paths.Canonical(target), target))
                throw new IOException("重建文件或发布目标已被替换：" + entry.Name);
            verified.Publish(target, link: false, replace: original != null);
            session.Published(target);
            progress.Bytes("重建完成 " + entry.Name, entry.Size, entry.Size, true);
        }
        catch
        {
            await session.DrainTransfers();
            try { session.Checkpoint(); }
            catch { /* Preserve the original error and last durable checkpoint. */ }
            throw;
        }
    }

    async Task Transfer(RebuildStore.Session session, long written, CancellationToken token)
    {
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
        int next = 0;
        int? adjacent = io.HasSeekPenalty(session.DataPath) ? 0 : null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                while (pending.Count < width && next < session.Chunks.Count)
                {
                    int at = next++;
                    if (!session.Contains(at)) pending.Add(at, Read(session, at, reads.Token));
                }
                if (pending.Count == 0) break;
                int completed = await NextReady(adjacent, reads.Token);
                pending.Remove(completed, out var task);
                var part = await task!;
                using (part.Lease)
                {
                    context.BeforeWrite();
                    if (!part.Stored)
                        await io.Run(session.DataPath, async () => { await session.Write(completed, part.Bytes, token); return true; }, token, part.Bytes.Length);
                    var chunk = session.Chunks[completed];
                    written += chunk.Size;
                    resolver.Reuse.Consumed(chunk);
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
        int ready = FindReady();
        if (ready < 0)
        {
            await Task.WhenAny(pending.Values);
            ready = FindReady();
        }
        if (adjacent is int at && pending.TryGetValue(at, out var near) && !near.IsCompleted
            && pending[ready].IsCompletedSuccessfully && !pending[ready].Result.Stored)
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

    async Task<Part> Read(RebuildStore.Session session, int at, CancellationToken token)
    {
        var chunk = session.Chunks[at];
        var plan = windows.GetValueOrDefault((chunk.Md5, chunk.Size));
        var lease = await io.Reserve(Math.Max(resolver.Reservation(chunk), plan?.Size ?? 0), token);
        try
        {
            if (chunk.Size >= ChunkResolver.StreamThreshold)
            {
                await resolver.StreamToSession(entry, chunk, session, at, index, providers, token);
                return new(default, true, lease);
            }
            return new(await resolver.Buffered(entry, chunk, index, providers, plan, token), false, lease);
        }
        catch { lease.Dispose(); throw; }
    }
}
