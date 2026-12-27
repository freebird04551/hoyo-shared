namespace HoYoShared.Core;

// Read into owned scratch space so even an uncooperative timed-out transport
// cannot later modify a decoder's returned or pooled buffer.
internal sealed class DownloadStream(Stream source, int limit, TimeSpan timeout, Action<long, int> progress, bool hash, CancellationToken lifetime = default) : ReadOnlyStream
{
    readonly byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
    bool reusable = true;
    readonly IncrementalHash? digest = hash ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
    readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    long read;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lifetime.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        using var registration = token != lifetime && token.CanBeCanceled
            ? token.UnsafeRegister(static value => ((CancellationTokenSource)value!).Cancel(), cancellation) : default;
        int count;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            cancellation.CancelAfter(timeout);
            reusable = false; // A timed-out transport may still own the array.
            var pending = source.ReadAsync(scratch.AsMemory(0, Math.Min(buffer.Length, scratch.Length)), cancellation.Token);
            count = pending.IsCompletedSuccessfully ? pending.Result : await pending.AsTask().WaitAsync(cancellation.Token).ConfigureAwait(false);
            reusable = true;
            cancellation.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested) { throw new TimeoutException("官方下载读取超时，连接长时间未返回数据。"); }
        finally { cancellation.CancelAfter(Timeout.InfiniteTimeSpan); }
        token.ThrowIfCancellationRequested();
        if (count == 0) return 0;
        if (read + count > limit)
            throw new InvalidDataException("响应超出大小限制。");
        scratch.AsMemory(0, count).CopyTo(buffer);
        digest?.AppendData(scratch, 0, count);
        read += count;
        progress(read, count);
        return count;
    }
    internal async Task Drain(CancellationToken token)
    { while (await ReadAsync(scratch, token).ConfigureAwait(false) != 0) { } }
    public string Digest() => Hashes.Finish(digest!);
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            cancellation.Dispose();
            digest?.Dispose();
            if (reusable) ArrayPool<byte>.Shared.Return(scratch);
            reusable = false;
        }
        base.Dispose(disposing);
    }
}
