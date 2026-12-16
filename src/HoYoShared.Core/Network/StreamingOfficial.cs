namespace HoYoShared.Core;

internal sealed class StreamingOfficial : Official
{
    public StreamingOfficial(GameDefinition game) : base(game) { }
    internal StreamingOfficial(GameDefinition game, HttpMessageHandler handler) : base(game, handler) { }
    internal override Task<byte[]> DownloadChunk(Entry file, Chunk chunk, CancellationToken token)
    {
        var (url, limit) = ChunkRequest(file.Download, chunk);
        return Transfer(url, limit, async (input, length, ct) =>
        {
            bool compressed = file.Download.Compression == 1;
            if (compressed && length is long bytes && bytes <= chunk.InputBytes)
                return DecodeCompressed(await ReadExact(input, (int)bytes, ct), chunk.Size);
            if (!compressed && length != null && length != chunk.Size)
                throw new InvalidDataException("资源块大小不一致。");
            return await ReadExact(input, chunk.Size, ct, compressed);
        }, token, chunk.CompressedMd5.Length == 0 ? null : chunk.CompressedMd5);
    }
    internal override async Task StreamChunk(Entry file, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        var (url, limit) = ChunkRequest(file.Download, chunk);
        await Transfer(url, limit, async (input, _, ct) =>
            { await BlockPipeline.Decode(input, file.Download.Compression == 1, chunk, write, io, ct); return true; }, token,
            chunk.CompressedMd5.Length == 0 ? null : chunk.CompressedMd5);
    }
}
