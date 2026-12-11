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

    sealed class Source(string path, SafeFileHandle handle)
    {
        public readonly string Path = path;
        public readonly SafeFileHandle Handle = handle;
        public int Users;
        public long Used;
        public bool Retired;
    }
    public async Task<byte[]> Read(string path, long offset, int size, CancellationToken token)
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
            byte[] bytes = new byte[size];
            int read = 0;
            while (read < bytes.Length)
            {
                int count = await RandomAccess.ReadAsync(source.Handle, bytes.AsMemory(read), checked(offset + read), token);
                if (count == 0) throw new EndOfStreamException("本地资源块不完整：" + path);
                read += count;
            }
            return bytes;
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
    public void Clear()
    {
        lock (gate)
            foreach (var source in sources.Values.ToArray())
            {
                source.Retired = true;
                if (source.Users != 0) continue;
                sources.Remove(source.Path);
                source.Handle.Dispose();
            }
    }
    public void Dispose() { Clear(); slots.Dispose(); }
}
