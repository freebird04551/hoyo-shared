using System.Buffers;

namespace HoYoShared.Core;

internal sealed class ChunkCache(string directory)
{
    // Bound retained buffers across caches; oversized requests are not retained.
    static readonly ArrayPool<byte> readBuffers = ArrayPool<byte>.Create(8 * 1024 * 1024, 2);
    internal ArrayPool<byte> Buffers { get; init; } = readBuffers;
    const int BufferSize = 128 * 1024;
    static readonly bool[] formats = [true, false]; // Prefer the compressed cache.
    FileStream? Open(Chunk chunk, bool compressed)
    {
        string name = chunk.Md5 + (compressed ? ".zchunk" : ".chunk");
        string path = Paths.Safe(directory, WorkspaceLayout.ChunksFolder + "/" + name);
        return File.Exists(path) ? new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan) : null;
    }
    static bool ValidLength(Chunk chunk, bool compressed, long length) =>
        compressed ? length <= Chunk.MaxCompressedSize + 1024 : length == chunk.Size;

    public async Task<bool> Stream(Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        foreach (bool compressed in formats)
        {
            try
            {
                await using var file = Open(chunk, compressed);
                if (file == null || !ValidLength(chunk, compressed, file.Length)) continue;
                await BlockPipeline.Decode(file, compressed, chunk, write, io, token);
                return true;
            }
            catch (Exception e) when (e is InvalidDataException or FileNotFoundException or DirectoryNotFoundException) { }
        }
        return false;
    }
    public async Task<byte[]?> Read(Chunk chunk, CancellationToken token, Action<long, long>? progress = null)
    {
        foreach (bool compressed in formats)
        {
            token.ThrowIfCancellationRequested();
            byte[]? rented = null;
            try
            {
                await using var file = Open(chunk, compressed);
                if (file?.Length is not long length || !ValidLength(chunk, compressed, length)) continue;
                int size = checked((int)length);
                if (compressed && size <= chunk.InputBytes) rented = Buffers.Rent(size);
                progress?.Invoke(0, length);
                byte[] decoded;
                if (compressed && rented == null)
                {
                    decoded = await Official.ReadExact(file, chunk.Size, token, compressed: true);
                    progress?.Invoke(length, length);
                }
                else
                {
                    byte[] data = rented ?? new byte[size];
                    int read = 0;
                    while (read < size)
                    {
                        int count = await file.ReadAsync(data.AsMemory(read, Math.Min(BufferSize, size - read)), token).ConfigureAwait(false);
                        if (count == 0) throw new InvalidDataException("缓存块不完整。");
                        read += count;
                        progress?.Invoke(read, length);
                    }
                    decoded = rented == null ? data : Official.DecodeCompressed(rented.AsSpan(0, size), chunk.Size);
                }
                token.ThrowIfCancellationRequested();
                if (Hashes.Digest(decoded) == chunk.Md5) return decoded;
            }
            catch (Exception e) when (e is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
            { /* A damaged disposable block can be downloaded again. */ }
            finally { if (rented != null) Buffers.Return(rented); }
        }
        return null;
    }
}
