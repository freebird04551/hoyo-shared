namespace HoYoShared.Core;

// One bounded comparison per volume; buffered reads remain the fallback.
internal static class DirectReader
{
    const int Page = 1024 * 1024;
    sealed class AlignedPage : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, int length, out int read, IntPtr overlapped);
        readonly RentedArray<byte> memory = new(Page + 65535);
        GCHandle pin;
        readonly int offset;
        public AlignedPage()
        {
            pin = GCHandle.Alloc(memory.Buffer, GCHandleType.Pinned);
            offset = (int)(-pin.AddrOfPinnedObject().ToInt64() & 65535);
        }
        public Span<byte> Bytes => memory.Buffer.AsSpan(offset, Page);
        public int Read(SafeFileHandle file)
        {
            Native.CheckWin32(ReadFile(file, pin.AddrOfPinnedObject() + offset, Page, out int read, IntPtr.Zero));
            return read;
        }
        public void Dispose() { pin.Free(); memory.Dispose(); }
    }
    // A null decision means another reader is calibrating this volume.
    static readonly ConcurrentDictionary<string, bool?> choices = new(StringComparer.OrdinalIgnoreCase);
    public static bool Prefer(string path, SafeFileHandle buffered, CancellationToken token)
    {
        string volume = Native.VolumeRoot(path);
        if (choices.TryGetValue(volume, out var known)) return known == true;
        if (!choices.TryAdd(volume, null)) return false;
        bool Remember(bool direct) { choices[volume] = direct; return direct; }
        try
        {
            if (!Native.DirectAlignment(volume))
                return Remember(false);
            using var direct = Native.OpenDirectFile(path);
            if (Native.Stamp(direct).Identity != Native.Stamp(buffered).Identity)
                return false;
            using var page = new AlignedPage();
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 8; i++)
            { token.ThrowIfCancellationRequested(); if (page.Read(direct) != Page) return Remember(false); }
            double cold = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            for (int i = 0; i < 8; i++)
            { token.ThrowIfCancellationRequested(); if (RandomAccess.Read(buffered, page.Bytes, (long)i * Page) != Page) return Remember(false); }
            return Remember(cold < timer.Elapsed.TotalMilliseconds * 0.9);
        }
        catch (Exception error) when (Paths.IsFileError(error)) { return Remember(false); }
        finally { choices.TryRemove(new(volume, null)); }
    }
    internal static string Digest(string path, long length, CancellationToken token, Action<long>? progress, string identity)
    {
        using var file = Native.OpenDirectFile(path);
        if (Native.Stamp(file).Id != identity)
            throw new IOException("非缓冲读取来源身份发生变化。");
        using var page = new AlignedPage();
        return Hashes.ComputeDigest(_ =>
        {
            if (length == 0) return 0;
            int read = page.Read(file);
            if (read == 0 || read > length)
                throw new IOException("非缓冲读取期间文件大小发生变化。");
            length -= read;
            return read;
        }, page.Bytes, token, progress);
    }
}
public static partial class Native
{
    internal static SafeFileHandle OpenDirectFile(string path) => Open(path, 0x80000000, 0x28200000, share: 5);
    internal static bool DirectAlignment(string root)
    {
        using var handle = OpenVolume(root);
        if (handle.IsInvalid) return false;
        byte[] output = new byte[32];
        if (QueryStorage(handle, 6, output) < 28) return false;
        int logical = BitConverter.ToInt32(output, 16), physical = BitConverter.ToInt32(output, 20);
        static bool Valid(int size) => size is >= 512 and <= 65536 && int.IsPow2(size);
        return Valid(logical) && Valid(physical);
    }
}
