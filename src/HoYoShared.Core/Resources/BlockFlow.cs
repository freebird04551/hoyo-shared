using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using ZstdSharp;

namespace HoYoShared.Core;

// All pages stay owned until the three stages have stopped, including on failure.
internal static class BlockFlow
{
    const int InputSize = 256 * 1024;
    internal const int ReservedBytes = 3 * BlockPipeline.PageSize;
    readonly record struct Page(byte[] Buffer, int Count, long Offset);
    static Channel<Page> Queue() => Channel.CreateBounded<Page>(new BoundedChannelOptions(2)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

    public static async Task Run(Stream input, bool compressed, Chunk chunk,
        Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = cancellation.Token;
        using var incoming = new Pages(compressed ? InputSize : BlockPipeline.PageSize);
        using var decoded = compressed ? new Pages(BlockPipeline.PageSize) : null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var decompressor = compressed ? new Decompressor() : null;
        decompressor?.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 26);
        var encoded = Queue();
        var ready = Queue();
        Exception? failure = null, destinationFailure = null;
        Task Start(Func<Task> action, ChannelWriter<Page>? end = null) => Task.Run(async () =>
        {
            try
            { await action().ConfigureAwait(false); }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref failure, error, null);
                if (error is BlockWriteFailure)
                    Interlocked.CompareExchange(ref destinationFailure, error, null);
                try
                { cancellation.Cancel(); }
                catch (Exception) { /* Keep the originating failure while all stages drain. */ }
            }
            finally { end?.TryComplete(); }
        });
        async Task Read()
        {
            long received = 0;
            while (compressed || received < chunk.Size)
            {
                byte[]? buffer = await incoming.Take(ct);
                bool ended = false;
                try
                {
                    int wanted = compressed ? InputSize : (int)Math.Min(BlockPipeline.PageSize, chunk.Size - received);
                    int filled = 0;
                    while (filled < wanted)
                    {
                        ct.ThrowIfCancellationRequested();
                        int count = await input.ReadAsync(buffer.AsMemory(filled, wanted - filled), ct).ConfigureAwait(false);
                        if (count == 0)
                        { ended = true; break; }
                        filled += count;
                    }
                    ct.ThrowIfCancellationRequested();
                    if (!compressed && filled != wanted)
                        throw new InvalidDataException("资源块不完整。");
                    if (filled == 0)
                        break;
                    await encoded.Writer.WriteAsync(new(buffer, filled, received), ct).ConfigureAwait(false);
                    received += filled;
                    buffer = null;
                }
                finally { if (buffer != null) incoming.Return(buffer); }
                if (ended)
                    break;
            }
            if (!compressed)
            {
                byte[] buffer = await incoming.Take(ct);
                try
                { if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0) throw new InvalidDataException("资源块大小不一致。"); }
                finally { incoming.Return(buffer); }
            }
        }
        async Task Decode()
        {
            long produced = 0;
            byte[]? output = null;
            int filled = 0;
            bool frameComplete = true;
            try
            {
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
                    try
                    {
                        int consumed = 0;
                        bool drain;
                        do
                        {
                            ct.ThrowIfCancellationRequested();
                            output ??= await decoded!.Take(ct);
                            int capacity = (int)Math.Min(BlockPipeline.PageSize - filled, Math.Max(1, chunk.Size - produced));
                            var part = await io.Decode(() =>
                            {
                                var status = decompressor!.UnwrapStream(page.Buffer.AsSpan(consumed, page.Count - consumed), output.AsSpan(filled, capacity), out int used, out int written);
                                if (status == OperationStatus.InvalidData)
                                    throw new InvalidDataException("资源解压失败或超出官方声明大小。");
                                if (written > chunk.Size - produced)
                                    throw new InvalidDataException("资源块大小不一致。");
                                hash.AppendData(output, filled, written);
                                return Task.FromResult((Status: status, Used: used, Written: written));
                            }, ct, capacity, part => part.Written).ConfigureAwait(false);
                            if (part.Used > 0 || part.Written > 0)
                                frameComplete = part.Status == OperationStatus.Done;
                            consumed += part.Used;
                            filled += part.Written;
                            produced += part.Written;
                            if (filled > 0 && (filled == BlockPipeline.PageSize || produced == chunk.Size))
                            {
                                await ready.Writer.WriteAsync(new(output, filled, produced - filled), ct).ConfigureAwait(false);
                                output = null;
                                filled = 0;
                            }
                            if (part.Used == 0 && part.Written == 0 && consumed < page.Count)
                                throw new InvalidDataException("资源解压未能继续。");
                            drain = part.Written == capacity;
                        } while (consumed < page.Count || drain);
                    }
                    finally { incoming.Return(page.Buffer); }
                }
                ct.ThrowIfCancellationRequested();
                if (produced != chunk.Size || !frameComplete)
                    throw new InvalidDataException("资源块不完整。");
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != chunk.Md5)
                    throw new InvalidDataException("资源块校验失败。");
            }
            finally { if (output != null) decoded!.Return(output); }
        }
        async Task Write()
        {
            await foreach (var page in ready.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    { await write(page.Offset, page.Buffer.AsMemory(0, page.Count), ct).ConfigureAwait(false); }
                    catch (Exception error) when (error is not OperationCanceledException) { throw new BlockWriteFailure(error); }
                }
                finally { (decoded ?? incoming).Return(page.Buffer); }
            }
        }
        await Task.WhenAll(Start(Read, encoded.Writer), Start(Decode, ready.Writer), Start(Write)).ConfigureAwait(false);
        if ((destinationFailure ?? failure) is { } error)
            ExceptionDispatchInfo.Capture(error).Throw();
        token.ThrowIfCancellationRequested();
    }

    sealed class Pages : IDisposable
    {
        readonly Channel<byte[]> free = Channel.CreateBounded<byte[]>(2);
        readonly byte[] first, second;
        public Pages(int size)
        {
            first = ArrayPool<byte>.Shared.Rent(size);
            try
            { second = ArrayPool<byte>.Shared.Rent(size); }
            catch { ArrayPool<byte>.Shared.Return(first); throw; }
            free.Writer.TryWrite(first);
            free.Writer.TryWrite(second);
        }
        public ValueTask<byte[]> Take(CancellationToken token) => free.Reader.ReadAsync(token);
        public void Return(byte[] bytes)
        { if (!free.Writer.TryWrite(bytes)) throw new InvalidOperationException("资源缓冲状态无效。"); }
        public void Dispose() { ArrayPool<byte>.Shared.Return(first); ArrayPool<byte>.Shared.Return(second); }
    }
}
