namespace HoYoShared.Core;

internal sealed class ChunkResolver(WorkspaceContext context) : IDisposable
{
    readonly ChunkRequests<ChunkKey, ReadOnlyMemory<byte>> chunks = new();
    readonly ChunkRequests<ChunkKey, StreamedBlock> streamed = new(block => block.Dispose());
    internal LocalChunkReader LocalChunks { get; } = new();
    readonly ChunkCache chunkCache = new(context.Workspace.CacheDir);
    public BlockReuse Reuse { get; } = new();
    readonly StreamingOfficial? stream = context.Official as StreamingOfficial;
    IoScheduler io => Reuse.Scheduler;

    internal const int StreamThreshold = 4 * 1024 * 1024;
    public int Reservation(Chunk chunk) => chunk.Size >= StreamThreshold && stream != null
        ? BlockPipeline.ReservedBytes : checked(chunk.Size + chunk.InputBytes);

    public int ResumePrefix(RebuildStore.Session session, int index) => stream == null ? 0 : session.Prefix(index);
    public async Task<ReadOnlyMemory<byte>> Buffered(Entry entry, Chunk chunk, TaskReadPlan sources,
        LocalReadPlan? plan, CancellationToken token)
    {
        var bytes = await chunks.Get(chunk.Key, shared => ReadChunk(entry, chunk, sources, plan, shared), token);
        Reuse.Remember(chunk, bytes);
        return bytes;
    }

    async Task<ReadOnlyMemory<byte>> ReadChunk(Entry entry, Chunk chunk, TaskReadPlan sources,
        LocalReadPlan? plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Reuse.Hot(chunk, promote: true) is { } hot) return hot;
        foreach (var (location, registered) in Locations(chunk, sources))
        {
            var reader = registered ? Reuse.RangeReader : LocalChunks;
            try
            {
                var raw = await io.Read(location.Path, location.Offset,
                    () => reader.Read(location.Path, location.Offset, chunk.Size, token, registered ? null : plan), token);
                if (Hashes.DigestMemory(raw) == chunk.Md5) return raw;
                if (!registered) sources.Reject(location, chunk);
            }
            catch (IOException) { }
        }
        if (sources.MayBeCached(chunk) && await io.Run(context.Workspace.CacheDir, () => chunkCache.Read(chunk, token,
            (read, total) => context.Progress.Bytes($"读取缓存块 · {entry.Name}", read, total)), token) is { } cached)
            return cached;
        return await Download(entry, chunk, sources, async (source, fallback) =>
            chunk.Verify(await context.Official.DownloadChunk(source.File, source.Chunk, token, fallback), "解压资源块校验失败。"), token);
    }
    async Task<T> Download<T>(Entry entry, Chunk chunk, TaskReadPlan sources,
        Func<ChunkSource, TaskReadPlan?, Task<T>> fetch, CancellationToken token, int prefixBytes = 0)
    {
        var primary = sources.Provider(entry, chunk);
        string prefix = primary.File.Download.UrlPrefix;
        long? probe = sources.TryProbe(prefix);
        var first = probe.HasValue ? primary : sources.First(primary, prefixBytes);
        bool usingPrimary = first.File.Download.UrlPrefix == prefix;
        Task<T> From(ChunkSource source, bool switched = false)
        {
            var fallback = usingPrimary && !switched ? sources : null;
            context.Progress.Expect(source.Chunk, switched, sources.Estimate(source, prefixBytes).Bytes);
            return io.Network(() => fetch(source, fallback), token, source.Chunk.TransferSize);
        }
        try
        {
            var result = await From(first);
            if (probe is long due) sources.FailedSources.TryRemove(new(prefix, due));
            return result;
        }
        catch (Exception error) when (Official.CanRetry(error, token)
            || error is InvalidDataException && first.File.Download.Supported && !token.IsCancellationRequested)
        {
            if (!usingPrimary)
            {
                // A failing alternate must not cancel the primary's cooldown or another worker's probe.
                if (sources.IsFailed(prefix)) throw;
                return await From(primary, switched: true);
            }
            if (sources.Alternate(chunk) is not { } next) throw;
            token.ThrowIfCancellationRequested();
            if (error is not InvalidDataException && Official.NodeFailure(error))
            {
                long delay = error.Data["RetryAfter"] is TimeSpan wait ? (long)wait.TotalMilliseconds : 0;
                long due = Environment.TickCount64 + Math.Max(TaskReadPlan.RetryMilliseconds, delay);
                if (sources.FailedSources.TryAdd(prefix, due))
                    context.Progress.Notice("正在切换官方资源节点：" + entry.Name);
                else sources.FailedSources.AddOrUpdate(prefix, due, (_, old) => Math.Max(old, due));
            }
            return await From(next, switched: true);
        }
    }
    public async Task StreamToSession(Entry entry, Chunk chunk, RebuildStore.Session session, int at, TaskReadPlan sources, CancellationToken token)
    {
        long writtenThrough = 0;
        async Task Write(long offset, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            context.BeforeWrite();
            int previous = (int)Math.Clamp(writtenThrough - offset, 0, bytes.Length);
            await io.Run(session.DataPath, () => session.WriteRange(at, offset, bytes, ct, previous), ct, bytes.Length, count => count);
            writtenThrough = Math.Max(writtenThrough, offset + bytes.Length);
        }
        async Task Fill(CancellationToken shared)
        {
            if (Reuse.Hot(chunk) is { } hot)
            {
                await Write(0, hot, shared);
                return;
            }
            foreach (var (location, registered) in Locations(chunk, sources))
            {
                bool partial = registered && location.Path.EndsWith(".data", StringComparison.OrdinalIgnoreCase)
                    && Paths.Inside(location.Path, context.Workspace.Layout.Rebuild);
                try
                {
                    using var source = new StreamedBlock(location.Path, location.Offset, chunk, writable: partial);
                    await source.CopyTo(Write, io, shared);
                    return;
                }
                catch (InvalidDataException) { if (!registered) sources.Reject(location, chunk); }
                catch (IOException) { }
            }
            if (sources.MayBeCached(chunk) && await chunkCache.Stream(chunk, Write, io, shared)) return;
            int prefix = ResumePrefix(session, at);
            await Download(entry, chunk, sources, async (source, fallback) =>
            {
                var (provider, part) = source;
                if (stream != null && sources.CanResume(provider, part))
                {
                    // Carry completed pages to an equivalent raw source. Resume verifies the joined block.
                    int start = writtenThrough == 0 ? prefix : writtenThrough < part.Size ? (int)writtenThrough : 0;
                    writtenThrough = Math.Max(writtenThrough, start);
                    if (await stream.Resume(provider, part, session, at, start, Write, io, shared, sources, fallback)) return true;
                    context.Progress.Expect(part);
                }
                await context.Official.StreamChunk(provider, part, Write, io, shared, fallback);
                return true;
            }, shared, prefix);
        }
        try
        {
            await streamed.Share(chunk.Key, shared => session.Transfer(async () =>
            {
                await Fill(shared);
                session.Commit(at, shared);
                return new StreamedBlock(session.DataPath, chunk.Offset, chunk, writable: true);
            }), async source =>
            {
                await source.CopyTo(Write, io, token);
                session.Commit(at, token);
            }, token);
        }
        catch (BlockWriteFailure error) { ExceptionDispatchInfo.Throw(error.InnerException!); }
    }
    IEnumerable<(LocalChunk Location, bool Registered)> Locations(Chunk chunk, TaskReadPlan sources)
    {
        foreach (var range in Reuse.Locations(chunk))
            yield return (range, true);
        if (sources.Index.GetValueOrDefault(chunk.Key) is { } installed)
            foreach (var range in installed)
            {
                if (!sources.Rejected(range, chunk)) yield return (range, false);
                if (range.Aliases == null) continue;
                // The first name may have been replaced since indexing.
                var id = Native.CandidateId(range.Path);
                foreach (var alias in range.Aliases)
                {
                    if (id != null && Native.CandidateId(alias) == id) continue;
                    var peer = new LocalChunk(alias, range.Offset);
                    if (!sources.Rejected(peer, chunk)) yield return (peer, false);
                }
            }
    }

    public void Dispose() { LocalChunks.Dispose(); Reuse.Dispose(); }
}
