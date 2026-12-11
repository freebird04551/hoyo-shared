namespace HoYoShared.Core;

internal sealed class ChunkCache(string directory)
{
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
                byte[] data = new byte[checked((int)length)];
                int read = 0;
                progress?.Invoke(0, length);
                while (read < data.Length)
                {
                    int count = await file.ReadAsync(data.AsMemory(read, Math.Min(128 * 1024, data.Length - read)), token).ConfigureAwait(false);
                    if (count == 0) throw new InvalidDataException("缓存块不完整。");
                    read += count;
                    progress?.Invoke(read, length);
                }
                if (compressed) data = Official.Decode(data, new() { Compression = 1 }, chunk.Size);
                token.ThrowIfCancellationRequested();
                if (Hashes.Digest(data) == chunk.Md5) return data;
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
