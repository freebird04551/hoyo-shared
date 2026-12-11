using System.Buffers;

namespace HoYoShared.Core;

internal sealed class ChunkCache(string directory)
{
    // Bound retained buffers across caches; oversized requests are not retained.
    static readonly ArrayPool<byte> readBuffers = ArrayPool<byte>.Create(8 * 1024 * 1024, 2);
    internal ArrayPool<byte> Buffers { get; init; } = readBuffers;
    string PathFor(string md5, bool compressed) => Paths.Safe(directory, "chunks/" + md5 + (compressed ? ".zchunk" : ".chunk"));
    public async Task<byte[]?> Read(Chunk chunk, CancellationToken token, Action<long, long>? progress = null)
    {
        foreach (bool compressed in new[] { true, false })
        {
            token.ThrowIfCancellationRequested();
            string path = PathFor(chunk.Md5, compressed);
            if (!File.Exists(path)) continue;
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long length = file.Length;
                if (compressed ? length > 80L * 1024 * 1024 + 1024 : length != chunk.Size) continue;
                int size = checked((int)length);
                byte[] data = compressed ? Buffers.Rent(size) : new byte[size];
                try
                {
                    int read = 0;
                    progress?.Invoke(0, length);
                    while (read < size)
                    {
                        int count = await file.ReadAsync(data.AsMemory(read, Math.Min(128 * 1024, size - read)), token).ConfigureAwait(false);
                        if (count == 0) throw new InvalidDataException("缓存块不完整。");
                        read += count;
                        progress?.Invoke(read, length);
                    }
                    byte[] decoded = compressed ? Official.DecodeCompressed(data.AsSpan(0, size), chunk.Size) : data;
                    token.ThrowIfCancellationRequested();
                    if (Hashes.Digest(decoded) == chunk.Md5) return decoded;
                }
                finally { if (compressed) Buffers.Return(data); }
            }
            catch (InvalidDataException) { /* A damaged disposable block can be downloaded again. */ }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return null;
    }
    public async Task Store(Chunk chunk, byte[] data, byte[] compressed, Download download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool smaller = download.Compression == 1 && compressed.Length < data.Length;
        string path = PathFor(chunk.Md5, smaller);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await File.WriteAllBytesAsync(temp, smaller ? compressed : data, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
