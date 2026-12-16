namespace HoYoShared.Core;

internal sealed class ChunkResolver(WorkspaceContext context, BlockReuse reuse) : IDisposable
{
    readonly ChunkRequests<ReadOnlyMemory<byte>> chunks = new();
    readonly ChunkRequests<StreamedBlock> streamed = new(block => block.Dispose());
    readonly LocalChunkReader localChunks = new();
    readonly ChunkCache chunkCache = new(context.Workspace.CacheDir);
    public Dictionary<(string, int), LocalReadPlan>? Windows { get; set; }
    public BlockReuse Reuse => reuse;
    Workspace c => context.Workspace;
    StageProgress progress => context.Progress;
    Official official => context.Official;
    IoScheduler io => reuse.Scheduler;

    internal const int StreamThreshold = 4 * 1024 * 1024;
    public static int BufferedBytes(Chunk chunk) => checked(chunk.Size + chunk.InputBytes);
    public int Reservation(Chunk chunk) => chunk.Size >= StreamThreshold && official is StreamingOfficial
        ? BlockFlow.ReservedBytes : BufferedBytes(chunk);

    public async Task<ReadOnlyMemory<byte>> Buffered(Entry entry, Chunk chunk, Dictionary<(string, int), List<LocalChunk>> index,
        Dictionary<(string, int), (Entry, Chunk)> providers, LocalReadPlan? plan, CancellationToken token)
    {
        var bytes = await chunks.Get((chunk.Md5, chunk.Size), shared => ReadChunk(entry, chunk, index, providers, shared, plan), token);
        reuse.Remember(chunk, bytes);
        return bytes;
    }

    async Task<ReadOnlyMemory<byte>> ReadChunk(Entry entry, Chunk chunk, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> cnProviders, CancellationToken token, LocalReadPlan? plan)
    {
        token.ThrowIfCancellationRequested();
        if (reuse.Hot(chunk, promote: true) is { } hot) return hot;
        foreach (var (location, registered) in Locations(chunk, index))
        {
            var reader = registered ? reuse.RangeReader : localChunks;
            try
            {
                var raw = await io.Read(location.Path, location.Offset,
                    () => reader.Read(location.Path, location.Offset, chunk.Size, token, registered ? null : plan), token);
                if (Hashes.DigestMemory(raw) == chunk.Md5) return raw;
            }
            catch (IOException) { }
        }
        if (await io.Run(c.CacheDir, () => chunkCache.Read(chunk, token, (read, total) => progress.Bytes($"读取缓存块 · {entry.Name}", read, total)), token) is { } cached)
            return cached;
        var (file, ch) = cnProviders.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
        byte[] data = await io.Network(() => official.DownloadChunk(file, ch, token), token, ch.CompressedSize);
        if (data.Length != chunk.Size || Hashes.Digest(data) != chunk.Md5)
            throw new InvalidDataException("解压资源块校验失败。");
        return data;
    }
    public async Task StreamToSession(Entry entry, Chunk chunk, RebuildStore.Session session, int at, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, CancellationToken token)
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
                    foreach (var (location, registered) in Locations(chunk, index))
                    {
                        bool partial = registered && location.Path.EndsWith(".data", StringComparison.OrdinalIgnoreCase)
                            && Paths.Inside(location.Path, c.Layout.Rebuild);
                        try
                        {
                            using var source = new StreamedBlock(location.Path, location.Offset, chunk, writable: partial);
                            await source.CopyTo(session, at, Write, io, shared);
                            found = true;
                            break;
                        }
                        catch (Exception error) when (error is IOException or InvalidDataException) { }
                    }
                    if (!found) await StreamRemote(entry, chunk, providers, Write, shared);
                }
                session.Commit(at, shared);
                return new StreamedBlock(session.DataPath, chunk.Offset, chunk, session, at, true);
            }), async source => { await source.CopyTo(session, at, Write, io, token); session.Commit(at, token); return true; }, token);
        }
        catch (BlockWriteFailure error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw(); throw; }
    }
    IEnumerable<(LocalChunk Location, bool Registered)> Locations(Chunk chunk, Dictionary<(string, int), List<LocalChunk>> index)
    {
        foreach (var range in reuse.Locations(chunk))
            yield return (range, true);
        if (index.TryGetValue((chunk.Md5, chunk.Size), out var installed))
            foreach (var range in installed) yield return (range, false);
    }

    async Task StreamRemote(Entry entry, Chunk chunk, Dictionary<(string, int), (Entry, Chunk)> providers,
        Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, CancellationToken token)
    {
        if (await chunkCache.Stream(chunk, write, io, token)) return;
        var (provider, part) = providers.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
        await io.Network(async () => { await official.StreamChunk(provider, part, write, io, token); return true; }, token, part.CompressedSize);
    }

    // Payload capture owns the aggregate transfer budget; direct writes reserve
    // their chunk budget in SharedPatches before invoking this operation.
    public async Task TransferPatch(Entry entry, Chunk chunk,
        Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write,
        Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, CancellationToken token)
    {
        if (chunk.Size >= StreamThreshold)
            await StreamRemote(entry, chunk, providers, write, token);
        else
            await write(0, await Buffered(entry, chunk, index, providers, null, token), token);
    }
    public void Clear() => localChunks.Clear();
    public void Dispose() => localChunks.Dispose();
}
