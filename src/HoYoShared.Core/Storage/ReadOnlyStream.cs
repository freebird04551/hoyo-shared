namespace HoYoShared.Core;

internal abstract class NonSeekableStream : Stream
{
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal abstract class ReadOnlyStream : NonSeekableStream
{
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public abstract override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = ReadAsync(buffer.AsMemory(offset, count));
        return read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();
    }
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
