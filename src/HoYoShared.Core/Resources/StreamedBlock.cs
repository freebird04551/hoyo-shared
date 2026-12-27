namespace HoYoShared.Core;

// The active request owns this handle until all consumers have finished copying.
internal sealed class StreamedBlock(string path, long offset, Chunk chunk, bool writable) : IDisposable
{
    readonly SafeFileHandle handle = Open(path, offset, chunk.Size, writable);

    static SafeFileHandle Open(string path, long offset, int size, bool writable)
    {
        if (Native.IsReparsePoint(path)) throw new IOException("资源来源包含目录链接。");
        var handle = LocalChunkReader.Open(path, writable);
        try
        {
            Native.ConfirmPath(handle, Path.GetFullPath(path));
            if (offset < 0 || RandomAccess.GetLength(handle) - offset < size) throw new InvalidDataException("来源范围不完整。");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
    public async Task CopyTo(ChunkWriter write, IoScheduler io, CancellationToken token)
    {
        using var range = new Range(handle, path, offset, chunk.Size, io);
        await BlockPipeline.Copy(range, chunk, write, io, token);
    }
    public void Dispose() => handle.Dispose();
    internal sealed class Range(SafeFileHandle handle, string path, long start, int size, IoScheduler io, Stream? tail = null) : ReadOnlyStream
    {
        long position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int wanted = (int)Math.Min(buffer.Length, size - position);
            if (wanted == 0) return tail == null ? 0 : await tail.ReadAsync(buffer, token);
            long offset = start + position;
            int read = await io.Read(path, offset, () => RandomAccess.ReadAsync(handle, buffer[..wanted], offset, token).AsTask(), token, wanted);
            position += read;
            return read;
        }
    }
}
