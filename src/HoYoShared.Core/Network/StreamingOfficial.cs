namespace HoYoShared.Core;

internal sealed class StreamingOfficial : Official
{
    public StreamingOfficial(GameDefinition game) : base(game) { }
    internal StreamingOfficial(GameDefinition game, HttpMessageHandler handler) : base(game, handler) { }
    internal override async Task StreamChunk(Entry file, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        if (file.Download.Encryption != 0 || file.Download.Compression is not (0 or 1) || chunk.Size < 0 || chunk.Size > 64 * 1024 * 1024)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        await Transfer(file.Download.UrlPrefix.TrimEnd('/') + "/" + chunk.Id + file.Download.UrlSuffix,
            checked((int)Math.Max(chunk.CompressedSize + 1024, 16 * 1024 * 1024)), async (input, _, ct) =>
            { await BlockPipeline.Decode(input, file.Download.Compression == 1, chunk, write, io, ct); return true; }, token,
            chunk.CompressedMd5.Length == 0 ? null : chunk.CompressedMd5);
    }
}
