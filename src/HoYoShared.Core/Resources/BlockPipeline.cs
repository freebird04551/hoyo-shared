using System.Threading.Channels;
using ZstdSharp;

namespace HoYoShared.Core;

internal delegate Task ChunkWriter(long offset, ReadOnlyMemory<byte> bytes, CancellationToken token);

internal sealed class BlockWriteFailure(Exception error) : Exception("写入重建文件失败。", error);

internal static class BlockPipeline
{
    internal const int PageSize = 1024 * 1024;
    public static Task Copy(Stream input, Chunk chunk, ChunkWriter write, IoScheduler io, CancellationToken token)
        => Run(input, false, chunk, write, io, token);
    public static async Task<bool> Decode(Stream input, bool compressed, Chunk chunk, ChunkWriter write, IoScheduler io, CancellationToken token)
    {
        using var scheduled = input is FileStream local ? new Scheduled(local, io) : null;
        try
        { await Run(scheduled ?? input, compressed, chunk, write, io, token); return true; }
        catch (ZstdException error) { throw new InvalidDataException("资源解压失败或超出官方声明大小。", error); }
    }
    sealed class Scheduled(FileStream input, IoScheduler io) : ReadOnlyStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            new(io.Read(input.Name, input.Position, () => input.ReadAsync(buffer, token).AsTask(), token, buffer.Length));
    }

    const int InputSize = 256 * 1024;
    internal const int ReservedBytes = 3 * PageSize;
    readonly record struct Page(byte[] Buffer, int Count, long Offset);
    static Channel<Page> Queue() => Channel.CreateBounded<Page>(new BoundedChannelOptions(2)
    { SingleReader = true, SingleWriter = true });

    // All pages stay owned until the three stages have stopped, including on failure.
    static async Task Run(Stream input, bool compressed, Chunk chunk,
        ChunkWriter write, IoScheduler io, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = cancellation.Token;
        int inputSize = compressed ? InputSize : PageSize;
        using var first = new RentedArray<byte>(inputSize);
        using var second = new RentedArray<byte>(inputSize);
        using RentedArray<byte>? decodedA = compressed ? new(PageSize) : null;
        using RentedArray<byte>? decodedB = compressed ? new(PageSize) : null;
        var incoming = Pages(first.Buffer, second.Buffer);
        var decoded = decodedA is { } a && decodedB is { } b ? Pages(a.Buffer, b.Buffer) : incoming;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var decompressor = compressed ? new Decompressor() : null;
        decompressor?.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 26);
        var encoded = Queue();
        var ready = Queue();
        Exception? failure = null;
        Task Start(Func<Task> action, ChannelWriter<Page>? end = null) => Task.Run(async () =>
        {
            try
            { await action().ConfigureAwait(false); }
            catch (Exception error)
            {
                // A failed write takes precedence over any upstream failure.
                if (error is BlockWriteFailure) Interlocked.Exchange(ref failure, error);
                else Interlocked.CompareExchange(ref failure, error, null);
                try
                { cancellation.Cancel(); }
                catch (Exception) { /* Keep the originating failure while all stages drain. */ }
            }
            finally { end?.TryComplete(); }
        });
        async Task Read()
        {
            long received = 0;
            while (true)
            {
                byte[] buffer = await incoming.Reader.ReadAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!compressed && received >= chunk.Size)
                {
                    if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("资源块大小不一致。");
                    return;
                }
                int wanted = compressed ? InputSize : (int)Math.Min(PageSize, chunk.Size - received);
                int filled = await input.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, false, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!compressed && filled != wanted) throw new InvalidDataException("资源块不完整。");
                if (filled == 0) return;
                await encoded.Writer.WriteAsync(new(buffer, filled, received), ct).ConfigureAwait(false);
                received += filled;
                if (filled < wanted) return;
            }
        }
        async Task Decode()
        {
            long produced = 0;
            byte[]? output = null;
            int filled = 0;
            bool frameComplete = true;
            await foreach (var page in encoded.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!compressed)
                {
                    await io.Decode(() =>
                    { hash.AppendData(page.Buffer, 0, page.Count); return Task.FromResult(page.Count); }, ct, page.Count).ConfigureAwait(false);
                    produced += page.Count;
                    await ready.Writer.WriteAsync(page, ct).ConfigureAwait(false);
                    continue;
                }
                int consumed = 0;
                bool drain;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    output ??= await decoded.Reader.ReadAsync(ct);
                    int capacity = (int)Math.Min(PageSize - filled, Math.Max(1, chunk.Size - produced));
                    var (status, used, written) = await io.Decode(() =>
                    {
                        var status = decompressor!.UnwrapStream(page.Buffer.AsSpan(consumed, page.Count - consumed), output.AsSpan(filled, capacity), out int used, out int written);
                        if (status == OperationStatus.InvalidData)
                            throw new InvalidDataException("资源解压失败或超出官方声明大小。");
                        if (written > chunk.Size - produced)
                            throw new InvalidDataException("资源块大小不一致。");
                        hash.AppendData(output, filled, written);
                        return Task.FromResult((Status: status, Used: used, Written: written));
                    }, ct, capacity, part => part.Written).ConfigureAwait(false);
                    if (used > 0 || written > 0)
                        frameComplete = status == OperationStatus.Done;
                    consumed += used;
                    filled += written;
                    produced += written;
                    if (filled > 0 && (filled == PageSize || produced == chunk.Size))
                    {
                        await ready.Writer.WriteAsync(new(output, filled, produced - filled), ct).ConfigureAwait(false);
                        output = null;
                        filled = 0;
                    }
                    if (used == 0 && written == 0 && consumed < page.Count)
                        throw new InvalidDataException("资源解压未能继续。");
                    drain = written == capacity;
                } while (consumed < page.Count || drain);
                Return(incoming, page.Buffer);
            }
            ct.ThrowIfCancellationRequested();
            if (produced != chunk.Size || !frameComplete)
                throw new InvalidDataException("资源块不完整。");
            if (!Hashes.FinishBlock(hash, chunk.Md5))
                throw new InvalidDataException("资源块校验失败。");
        }
        async Task Write()
        {
            await foreach (var page in ready.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    await write(page.Offset, page.Buffer.AsMemory(0, page.Count), ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException) { throw new BlockWriteFailure(error); }
                finally { Return(decoded, page.Buffer); }
            }
        }
        await Task.WhenAll(Start(Read, encoded.Writer), Start(Decode, ready.Writer), Start(Write)).ConfigureAwait(false);
        if (failure != null) ExceptionDispatchInfo.Throw(failure);
        token.ThrowIfCancellationRequested();
    }

    static Channel<byte[]> Pages(byte[] first, byte[] second)
    {
        var free = Channel.CreateBounded<byte[]>(2);
        Return(free, first);
        Return(free, second);
        return free;
    }
    static void Return(Channel<byte[]> pages, byte[] bytes)
    {
        if (!pages.Writer.TryWrite(bytes)) throw new InvalidOperationException("资源缓冲状态无效。");
    }
}
