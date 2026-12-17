using Microsoft.Win32.SafeHandles;

namespace HoYoShared.Core;

internal sealed class LocalChunkReader : IDisposable
{
    internal const int MaxHandles = 16;
    readonly object gate = new();
    readonly SemaphoreSlim slots = new(8);
    readonly Dictionary<string, Source> sources = new(StringComparer.OrdinalIgnoreCase);
    long clock;
    internal Func<string, SafeFileHandle> OpenFile { get; init; } = path => File.OpenHandle(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
    internal Action<long, int>? ReadIssued { get; init; }

    sealed record Window(long Offset, int Size, byte[] Bytes)
    {
        public byte[]? Match(LocalReadPlan plan) => Offset == plan.Offset && Size == plan.Size ? Bytes : null;
    }
    sealed class Source(string path, SafeFileHandle handle)
    {
        public readonly string Path = path;
        public readonly SafeFileHandle Handle = handle;
        public int Users;
        public long Used;
        public bool Retired;
        public readonly ChunkRequests<byte[]> Windows = new();
        public Window? Recent, Previous;
    }
    public async Task<ReadOnlyMemory<byte>> Read(string path, long offset, int size, CancellationToken token, LocalReadPlan? plan = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        await slots.WaitAsync(token);
        Source? source = null;
        try
        {
            token.ThrowIfCancellationRequested();
            path = Path.GetFullPath(path);
            lock (gate)
            {
                if (!sources.TryGetValue(path, out source))
                {
                    // At most seven other reads hold a slot, so a full cache has an idle victim.
                    if (sources.Count == MaxHandles)
                    {
                        var old = sources.Values.Where(x => x.Users == 0).MinBy(x => x.Used)!;
                        sources.Remove(old.Path);
                        old.Handle.Dispose();
                    }
                    source = new(path, OpenFile(path));
                    sources.Add(path, source);
                }
                source.Users++;
                source.Used = ++clock;
            }
            if (plan is { Offset: >= 0, Size: > 0 and <= LocalReadPlan.MaxBytes } && offset >= plan.Offset && offset - plan.Offset <= plan.Size - size
                && string.Equals(path, System.IO.Path.GetFullPath(plan.Path), StringComparison.OrdinalIgnoreCase))
            {
                byte[]? buffer;
                lock (gate)
                    buffer = source.Recent?.Match(plan) ?? source.Previous?.Match(plan);
                buffer ??= await source.Windows.Get((plan.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture), plan.Size), async shared =>
                {
                    byte[] bytes = await ReadRange(source, plan.Offset, plan.Size, false, shared);
                    lock (gate)
                        if (!source.Retired) { source.Previous = source.Recent; source.Recent = new(plan.Offset, plan.Size, bytes); }
                    return bytes;
                }, token);
                int start = checked((int)(offset - plan.Offset));
                token.ThrowIfCancellationRequested();
                if (buffer.Length - start < size) throw new EndOfStreamException("本地资源块不完整：" + path);
                return buffer.AsMemory(start, size);
            }
            return await ReadRange(source, offset, size, true, token);
        }
        finally
        {
            lock (gate)
                if (source != null && --source.Users == 0 && source.Retired)
                {
                    sources.Remove(source.Path);
                    source.Handle.Dispose();
                }
            slots.Release();
        }
    }
    async Task<byte[]> ReadRange(Source source, long offset, int size, bool exact, CancellationToken token)
    {
        byte[] bytes = new byte[size];
        int read = 0;
        while (read < bytes.Length)
        {
            long position = checked(offset + read);
            ReadIssued?.Invoke(position, bytes.Length - read);
            int count = await RandomAccess.ReadAsync(source.Handle, bytes.AsMemory(read), position, token);
            if (count == 0)
            {
                if (exact) throw new EndOfStreamException("本地资源块不完整：" + source.Path);
                Array.Resize(ref bytes, read);
                break;
            }
            read += count;
        }
        token.ThrowIfCancellationRequested();
        return bytes;
    }
    public void Clear()
    {
        lock (gate)
            foreach (var source in sources.Values)
            {
                source.Retired = true;
                source.Recent = source.Previous = null;
                if (source.Users != 0) continue;
                sources.Remove(source.Path);
                source.Handle.Dispose();
            }
    }
    public void Dispose() { Clear(); slots.Dispose(); }
}
