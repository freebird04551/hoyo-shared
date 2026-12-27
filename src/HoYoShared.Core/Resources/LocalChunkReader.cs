namespace HoYoShared.Core;

internal sealed class LocalChunkReader : IDisposable
{
    internal const int MaxHandles = 16;
    readonly object gate = new();
    readonly SemaphoreSlim slots = new(8);
    readonly Dictionary<string, Source> sources = new(StringComparer.OrdinalIgnoreCase);
    long clock;
    internal static SafeFileHandle Open(string path, bool writable) => File.OpenHandle(path, FileMode.Open, FileAccess.Read,
        FileShare.Delete | (writable ? FileShare.ReadWrite : FileShare.Read), FileOptions.Asynchronous | FileOptions.RandomAccess);
    internal Func<string, SafeFileHandle> OpenFile { get; init; } = path => Open(path, false);
    internal Action<long, int>? ReadIssued { get; init; }

    sealed class Source(string path, SafeFileHandle handle)
    {
        public readonly string Path = path;
        public readonly SafeFileHandle Handle = handle;
        public int Users;
        public long Used;
        public bool Retired;
        public readonly ChunkRequests<(long Offset, int Size), ReadOnlyMemory<byte>> Windows = new();
        public ((long Offset, int Size) Key, ReadOnlyMemory<byte> Bytes) Recent, Previous;
    }
    void Close(Source source)
    {
        sources.Remove(source.Path);
        source.Handle.Dispose();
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
                        Close(sources.Values.Where(x => x.Users == 0).MinBy(x => x.Used)!);
                    source = new(path, OpenFile(path));
                    sources.Add(path, source);
                }
                source.Users++;
                source.Used = ++clock;
            }
            int start = 0;
            ReadOnlyMemory<byte> buffer;
            if (plan is { Offset: >= 0, Size: > 0 and <= LocalReadPlan.MaxBytes } && offset >= plan.Offset && offset - plan.Offset <= plan.Size - size
                && string.Equals(path, Path.GetFullPath(plan.Path), StringComparison.OrdinalIgnoreCase))
            {
                var key = (plan.Offset, plan.Size);
                ReadOnlyMemory<byte>? cached;
                lock (gate)
                    cached = source.Recent.Key == key ? source.Recent.Bytes
                        : source.Previous.Key == key ? source.Previous.Bytes : (ReadOnlyMemory<byte>?)null;
                buffer = cached ?? await source.Windows.Get(key, async shared =>
                {
                    var bytes = await ReadRange(source, plan.Offset, plan.Size, shared);
                    lock (gate)
                        if (!source.Retired) { source.Previous = source.Recent; source.Recent = (key, bytes); }
                    return bytes;
                }, token);
                start = checked((int)(offset - plan.Offset));
            }
            else buffer = await ReadRange(source, offset, size, token);
            token.ThrowIfCancellationRequested();
            if (buffer.Length - start < size) throw new EndOfStreamException("本地资源块不完整：" + path);
            return buffer.Slice(start, size);
        }
        finally
        {
            lock (gate)
                if (source != null && --source.Users == 0 && source.Retired)
                    Close(source);
            slots.Release();
        }
    }
    async Task<ReadOnlyMemory<byte>> ReadRange(Source source, long offset, int size, CancellationToken token)
    {
        byte[] bytes = new byte[size];
        int read = 0;
        while (read < bytes.Length)
        {
            long position = checked(offset + read);
            ReadIssued?.Invoke(position, bytes.Length - read);
            int count = await RandomAccess.ReadAsync(source.Handle, bytes.AsMemory(read), position, token);
            if (count == 0) break;
            read += count;
        }
        token.ThrowIfCancellationRequested();
        return bytes.AsMemory(0, read);
    }
    public void Clear(string? path = null)
    {
        lock (gate)
            foreach (var source in sources.Values)
            {
                if (path != null && !sources.Comparer.Equals(source.Path, path)) continue;
                source.Retired = true;
                source.Recent = source.Previous = default;
                if (source.Users == 0) Close(source);
            }
    }
    public void Dispose() { Clear(); slots.Dispose(); }
}
