namespace HoYoShared.Core;

internal sealed class StreamingOfficial(GameDefinition game, HttpMessageHandler? handler = null) : Official(game, handler)
{
    Task<T> TransferChunk<T>(Entry file, Chunk chunk, CancellationToken token, TaskReadPlan? fallback,
        Func<Stream, long?, CancellationToken, Task<T>> read)
    {
        var (url, limit, checksum) = ChunkRequest(file.Download, chunk);
        return Transfer(url, limit, read, token, 0, checksum, chunk, fallback: fallback);
    }
    internal override Task<byte[]> DownloadChunk(Entry file, Chunk chunk, CancellationToken token, TaskReadPlan? fallback = null) =>
        TransferChunk(file, chunk, token, fallback, async (input, length, ct) =>
        {
            bool compressed = file.Download.Compression == 1;
            if (compressed && length is long bytes && bytes <= chunk.InputBytes)
                return DecodeCompressed(await ReadExact(input, (int)bytes, ct), chunk.Size);
            if (!compressed && length != null && length != chunk.Size)
                throw new InvalidDataException("资源块大小不一致。");
            return await ReadExact(input, chunk.Size, ct, compressed);
        });
    internal async Task<bool> Resume(Entry file, Chunk chunk, RebuildStore.Session session, int index, int start,
        ChunkWriter write, IoScheduler io, CancellationToken token, TaskReadPlan sources, TaskReadPlan? fallback)
    {
        var (url, _, _) = ChunkRequest(file.Download, chunk);
        int through = start;
        try
        {
            return await Transfer(url, chunk.Size, async (tail, length, ct) =>
            {
                // Some nodes ignore Range and return the entire block in this response.
                using var joined = start == 0 || length == chunk.Size ? null : session.Prepend(index, start, tail, io);
                await BlockPipeline.Copy(joined ?? tail, chunk, async (at, data, cancel) =>
                {
                    if (joined != null && at < start) return;
                    await write(at, data, cancel);
                    through = (int)at + data.Length;
                }, io, ct);
                return true;
            }, token, start, block: chunk, fallback: fallback,
                retryStart: () => start = through < chunk.Size && sources.CanResume(file, chunk) ? through : 0,
                rejectRange: () => sources.RejectRange(file.Download.UrlPrefix));
        }
        catch (InvalidDataException) when (start > 0) { return false; } // Unsupported range or damaged prefix: fetch the whole block.
    }
    internal override Task StreamChunk(Entry file, Chunk chunk, ChunkWriter write, IoScheduler io, CancellationToken token, TaskReadPlan? fallback = null) =>
        TransferChunk(file, chunk, token, fallback, (input, _, ct) =>
            BlockPipeline.Decode(input, file.Download.Compression == 1, chunk, write, io, ct));
}
