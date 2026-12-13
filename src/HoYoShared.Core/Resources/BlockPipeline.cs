using Microsoft.Win32.SafeHandles;
using ZstdSharp;
namespace HoYoShared.Core;

internal sealed class BlockWriteFailure(Exception error) : Exception("写入重建文件失败。", error);

internal static class BlockPipeline
{
    internal const int PageSize = 1024 * 1024;
    public static Task Copy(Stream input, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
        => BlockFlow.Run(input, false, chunk, write, io, token);
    public static async Task Decode(Stream input, bool compressed, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        using var scheduled = input is FileStream local ? new Scheduled(local, io) : null;
        Stream source = scheduled ?? input;
        try
        { await BlockFlow.Run(source, compressed, chunk, write, io, token); }
        catch (ZstdException error) { throw new InvalidDataException("资源解压失败或超出官方声明大小。", error); }
    }
    sealed class Scheduled(FileStream input, IoScheduler io) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => input.Length; public override long Position { get => input.Position; set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => new(io.Read(input.Name, input.Position, async () => await input.ReadAsync(buffer, token), token, buffer.Length));
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

}

// The active request owns this handle until all consumers have finished copying.
internal sealed class StreamedBlock : IDisposable
{
    readonly SafeFileHandle handle;
    readonly string path;
    readonly long offset;
    readonly Chunk chunk;
    readonly RebuildStore.Session? original;
    readonly int originalIndex;
    public StreamedBlock(string path, long offset, Chunk chunk, RebuildStore.Session? original = null, int originalIndex = -1, bool writable = false)
    {
        if (!Paths.Equal(path, Paths.Canonical(path)))
            throw new IOException("资源来源包含目录链接。");
        _ = Native.TryStat(path) ?? throw new FileNotFoundException("资源来源不存在。", path);
        this.path = path;
        this.offset = offset;
        this.chunk = chunk;
        this.original = original;
        this.originalIndex = originalIndex;
        handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete | (writable ? FileShare.Write : 0), FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        { if (offset < 0 || RandomAccess.GetLength(handle) - offset < chunk.Size) throw new InvalidDataException("来源范围不完整。"); }
        catch { handle.Dispose(); throw; }
    }
    public async Task CopyTo(RebuildStore.Session session, int index, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        if (ReferenceEquals(original, session) && originalIndex == index)
            return;
        using var range = new Range(handle, path, offset, chunk.Size, io);
        await BlockPipeline.Copy(range, chunk, write, io, token);
    }
    public void Dispose() => handle.Dispose();
    sealed class Range(SafeFileHandle handle, string path, long start, int size, IoScheduler io) : Stream
    {
        long position;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => size; public override long Position { get => position; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int wanted = (int)Math.Min(buffer.Length, size - position);
            if (wanted == 0)
                return 0;
            int read = await io.Read(path, start + position, async () => await RandomAccess.ReadAsync(handle, buffer[..wanted], start + position, token), token, wanted);
            position += read;
            return read;
        }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
