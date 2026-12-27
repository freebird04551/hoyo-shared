namespace HoYoShared.Core;

internal sealed class ChunkCache(string directory)
{
    // Keep small directories exact. Overflow collisions only cause an extra verified read.
    internal sealed class Lookup
    {
        readonly HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
        System.Collections.BitArray? overflow;
        const int Bits = 1 << 23;
        static int Slot(ReadOnlySpan<char> digest) => string.GetHashCode(digest, StringComparison.OrdinalIgnoreCase) & (Bits - 1);
        public void Add(ReadOnlySpan<char> digest)
        {
            if (keys.Count < 8192) keys.Add(digest.ToString());
            else (overflow ??= new(Bits))[Slot(digest)] = true;
        }
        public bool Contains(string digest) => keys.Contains(digest) || overflow?[Slot(digest)] == true;
    }

    // One lazy snapshot per update. A partial listing must never rule out a cache hit.
    internal static Lookup? Index(string directory, CancellationToken token, ChunkKey[]? probes = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            string root = Paths.Safe(directory, WorkspaceLayout.ChunksFolder, out bool exists);
            var keys = new Lookup();
            if (!exists || !Directory.Exists(root)) return keys;
            if (probes != null)
                foreach (var (digest, _) in probes)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Hashes.IsDigest(digest)) return null;
                    if (File.Exists(Path.Combine(root, digest + ".zchunk")) || File.Exists(Path.Combine(root, digest + ".chunk")))
                        keys.Add(digest);
                }
            else
                foreach (string path in Directory.EnumerateFileSystemEntries(root))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path.AsSpan());
                    if (name.Length > 32 && (name[32..].Equals(".chunk", StringComparison.OrdinalIgnoreCase) ||
                        name[32..].Equals(".zchunk", StringComparison.OrdinalIgnoreCase))) keys.Add(name[..32]);
                }
            return keys;
        }
        catch (Exception e) when (Paths.IsFileError(e)) { return null; }
    }

    // Bound retained buffers across caches; oversized requests are not retained.
    static readonly ArrayPool<byte> readBuffers = ArrayPool<byte>.Create(8 * 1024 * 1024, 2);
    internal ArrayPool<byte> Buffers { get; init; } = readBuffers;
    internal const int CompressedLimit = Chunk.MaxCompressedSize + 1024;
    const int BufferSize = 128 * 1024;
    static readonly bool[] formats = [true, false]; // Prefer the compressed cache.
    async Task<T?> TryRead<T>(Chunk chunk, CancellationToken token, Func<FileStream, bool, Task<T>> read)
    {
        foreach (bool compressed in formats)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string name = chunk.Md5 + (compressed ? ".zchunk" : ".chunk");
                string path = Paths.Safe(directory, WorkspaceLayout.ChunksFolder + "/" + name, out bool exists);
                if (!exists || !File.Exists(path)) continue;
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                try
                {
                    if (compressed ? file.Length <= CompressedLimit : file.Length == chunk.Size)
                        return await read(file, compressed);
                }
                catch (InvalidDataException) { /* Discard only the exact invalid block we inspected. */ }
                token.ThrowIfCancellationRequested();
                if (!Hashes.IsDigest(chunk.Md5)) continue;
                try
                {
                    var stamp = Native.Stamp(file.SafeFileHandle);
                    await file.DisposeAsync();
                    Native.TryDeletePrivate(path, stamp);
                }
                catch (Exception e) when (Paths.IsFileError(e)) { }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return default;
    }

    public Task<bool> Stream(Chunk chunk, ChunkWriter write, IoScheduler io, CancellationToken token) =>
        TryRead(chunk, token, (file, compressed) => BlockPipeline.Decode(file, compressed, chunk, write, io, token));

    public Task<byte[]?> Read(Chunk chunk, CancellationToken token, Action<long, long>? progress = null) =>
        TryRead(chunk, token, async (file, compressed) =>
        {
            int size = checked((int)file.Length);
            progress?.Invoke(0, size);
            byte[] decoded;
            if (compressed && size > chunk.InputBytes)
            {
                decoded = await Official.ReadExact(file, chunk.Size, token, compressed: true);
                progress?.Invoke(size, size);
            }
            else
            {
                using RentedArray<byte>? rented = compressed ? new(size, Buffers) : null;
                byte[] data = rented?.Buffer ?? new byte[size];
                int read = 0;
                while (read < size)
                {
                    int count = await file.ReadAsync(data.AsMemory(read, Math.Min(BufferSize, size - read)), token).ConfigureAwait(false);
                    if (count == 0) throw new InvalidDataException("缓存块不完整。");
                    read += count;
                    progress?.Invoke(read, size);
                }
                decoded = compressed ? Official.DecodeCompressed(data.AsSpan(0, size), chunk.Size) : data;
            }
            token.ThrowIfCancellationRequested();
            return chunk.Verify(decoded, "缓存块校验失败。");
        });
}
