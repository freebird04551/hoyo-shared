using System.Buffers;
using System.Security.Cryptography;

namespace HoYoShared.Core;

// Bounded verified replacement bytes let the source scan hash the complete new
// image before writing. Read-back then proves only the ranges that actually changed.
internal sealed class PatchPayloads(IDisposable lease, PatchPayloads.Part[] parts) : IDisposable
{
    internal const int MaximumBytes = 128 * 1024 * 1024;
    internal const int ScanBytes = 4 * BlockPipeline.PageSize;
    internal const long ParallelHashMinimumBytes = 8L * 1024 * 1024;
    internal static int Limit(MemoryPolicy policy) => Math.Min(MaximumBytes, (policy.PayloadBytes - ScanBytes) / 3);
    internal sealed record Part(Chunk Chunk, byte[] Bytes);
    int next;
    public static Task<PatchPayloads>? TryRead(PatchPlan plan, IoScheduler io,
        Func<Entry, Chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task>, CancellationToken, Task> transfer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long bytes = plan.Changes.Sum(chunk => (long)chunk.Size);
        if (bytes > MaximumBytes && bytes == plan.UndoBytes)
            return null;
        if (bytes <= 0 || bytes != plan.UndoBytes || plan.Changes.Any(chunk => chunk.Size <= 0))
            throw new ArgumentOutOfRangeException(nameof(plan));
        if (bytes > Limit(io.Policy))
            return null;
        // Reserve retained bytes, scanning scratch and both largest concurrent
        // providers together. Providers must not acquire this budget recursively.
        int providers = plan.Changes.OrderByDescending(chunk => chunk.Size).Take(2).Sum(chunk => ChunkResolver.BufferedBytes(chunk));
        var lease = io.TryReserve(checked((int)bytes + ScanBytes + providers));
        return lease == null ? null : Capture(plan, lease, transfer, token);
    }
    static async Task<PatchPayloads> Capture(PatchPlan plan, IDisposable lease,
        Func<Entry, Chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task>, CancellationToken, Task> transfer, CancellationToken token)
    {
        var parts = new Part[plan.Changes.Length];
        try
        {
            async ValueTask ReadPart(int index, CancellationToken ct)
            {
                var chunk = plan.Changes[index];
                byte[] bytes = GC.AllocateUninitializedArray<byte>(chunk.Size);
                int received = 0;
                await transfer(plan.Latest, chunk, (offset, page, cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (offset == 0)
                        received = 0; // Official retries restart this block.
                    if (offset != received || page.Length > bytes.Length - received)
                        throw new InvalidDataException("局部更新资源块范围不完整。");
                    page.CopyTo(bytes.AsMemory(received));
                    received += page.Length;
                    return Task.CompletedTask;
                }, ct);
                if (received != bytes.Length)
                    throw new InvalidDataException("局部更新资源块不完整。");
                parts[index] = new(chunk, bytes);
            }
            if (parts.Length == 1)
                await ReadPart(0, token);
            else
                await Parallel.ForEachAsync(Enumerable.Range(0, parts.Length), new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, ReadPart);
            return new(lease, parts);
        }
        catch { lease.Dispose(); throw; }
    }
    public void Append(IncrementalHash hash, byte[] source, int count, long position)
    {
        int at = 0;
        while (next < parts.Length && parts[next].Chunk.Offset < position + count)
        {
            var part = parts[next];
            long from = Math.Max(position, part.Chunk.Offset), to = Math.Min(position + count, part.Chunk.Offset + part.Chunk.Size);
            int before = (int)(from - position);
            hash.AppendData(source.AsSpan(at, before - at));
            hash.AppendData(part.Bytes.AsSpan((int)(from - part.Chunk.Offset), (int)(to - from)));
            at = (int)(to - position);
            if (to == part.Chunk.Offset + part.Chunk.Size)
                next++;
            else
                break;
        }
        hash.AppendData(source.AsSpan(at, count - at));
    }
    // Match rollback write boundaries so a second interruption leaves provable ranges.
    public PatchRange[] RecoveryRanges()
    {
        var ranges = new List<PatchRange>(parts.Length);
        foreach (var (chunk, bytes) in parts)
            for (int at = 0; at < bytes.Length; at += ScanBytes)
            {
                int size = Math.Min(ScanBytes, bytes.Length - at);
                ranges.Add(new(chunk.Offset + at, size, size == chunk.Size ? chunk.Md5 : Hashes.DigestMemory(bytes.AsMemory(at, size))));
            }
        return ranges.ToArray();
    }
    public async Task Write(Func<Chunk, long, ReadOnlyMemory<byte>, CancellationToken, Task> write, CancellationToken token)
    {
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            await write(part.Chunk, 0, part.Bytes, token);
        }
    }
    public async Task Verify(FileStream file, Action<long, long> progress, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockPipeline.PageSize);
        long done = 0, total = parts.Sum(part => (long)part.Bytes.Length);
        try
        {
            foreach (var part in parts)
            {
                int offset = 0;
                while (offset < part.Bytes.Length)
                {
                    int wanted = Math.Min(buffer.Length, part.Bytes.Length - offset);
                    int count = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer.AsMemory(0, wanted), part.Chunk.Offset + offset, token);
                    if (count == 0 || !buffer.AsSpan(0, count).SequenceEqual(part.Bytes.AsSpan(offset, count)))
                        throw new InvalidDataException("局部更新写入校验失败。");
                    offset += count;
                    done += count;
                    progress(done, total);
                }
            }
            token.ThrowIfCancellationRequested();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    public void Dispose() { Array.Clear(parts); lease.Dispose(); }
}
