using ZstdSharp;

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
    internal override Task<byte[]> DownloadChunk(Entry file, Chunk chunk, CancellationToken token)
    {
        if (file.Download.Encryption != 0 || file.Download.Compression is not (0 or 1) || chunk.Size < 0 || chunk.Size > 64 * 1024 * 1024)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        if (chunk.Size < 4 * 1024 * 1024) return base.DownloadChunk(file, chunk, token);
        return Transfer(file.Download.UrlPrefix.TrimEnd('/') + "/" + chunk.Id + file.Download.UrlSuffix,
            checked((int)Math.Max(chunk.CompressedSize + 1024, 16 * 1024 * 1024)), async (input, _, ct) =>
            {
                using var decompressor = file.Download.Compression == 1 ? new Decompressor() : null;
                decompressor?.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 26);
                using var decoder = decompressor != null ? new DecompressionStream(input, decompressor, 64 * 1024, true, true, true) : null;
                Stream decoded = decoder ?? input;
                byte[] result = new byte[chunk.Size];
                int read = 0;
                try
                {
                    while (read < result.Length)
                    {
                        int count = await decoded.ReadAsync(result.AsMemory(read), ct);
                        if (count == 0) throw new InvalidDataException("解压资源块大小不一致。");
                        read += count;
                    }
                    byte[] tail = new byte[1];
                    if (await decoded.ReadAsync(tail, ct) != 0) throw new InvalidDataException("解压资源块大小不一致。");
                }
                catch (ZstdException error) { throw new InvalidDataException("资源解压失败或超出官方声明大小。", error); }
                return result;
            }, token, chunk.CompressedMd5.Length == 0 ? null : chunk.CompressedMd5);
    }
}
