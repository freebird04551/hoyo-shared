using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
namespace HoYoShared.Core;

// One bounded comparison per volume; buffered reads remain the fallback.
internal static class DirectReader
{
    const int Page = 1024 * 1024;
    static readonly ConcurrentDictionary<string, bool> choices = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, byte> calibrating = new(StringComparer.OrdinalIgnoreCase);
    public static bool Prefer(string path, SafeFileHandle buffered, long length, CancellationToken token)
    {
        if (length < 256L * 1024 * 1024)
            return false;
        string volume = Native.VolumeRoot(path);
        if (choices.TryGetValue(volume, out bool known))
            return known;
        if (!calibrating.TryAdd(volume, 0))
            return false;
        try
        {
            if (!Native.DirectAlignment(volume))
                return choices[volume] = false;
            using var direct = Native.OpenDirectFile(path);
            if (Native.Stat(direct).Id != Native.Stat(buffered).Id)
                return false;
            byte[] bytes = ArrayPool<byte>.Shared.Rent(Page);
            IntPtr allocated = Marshal.AllocHGlobal(Page + 65536);
            IntPtr aligned = (IntPtr)((allocated.ToInt64() + 65535) & ~65535L);
            try
            {
                var timer = Stopwatch.StartNew();
                for (int i = 0; i < 8; i++)
                { token.ThrowIfCancellationRequested(); if (Native.DirectRead(direct, aligned, Page) != Page) return choices[volume] = false; Marshal.Copy(aligned, bytes, 0, Page); }
                double cold = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                for (int i = 0; i < 8; i++)
                { token.ThrowIfCancellationRequested(); if (RandomAccess.Read(buffered, bytes.AsSpan(0, Page), (long)i * Page) != Page) return choices[volume] = false; }
                return choices[volume] = cold < timer.Elapsed.TotalMilliseconds * 0.9;
            }
            finally { Marshal.FreeHGlobal(allocated); ArrayPool<byte>.Shared.Return(bytes); }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException) { return choices[volume] = false; }
        finally { calibrating.TryRemove(volume, out _); }
    }
    internal static string Digest(string path, long length, CancellationToken token, Action<long>? progress, string? identity = null)
    {
        using var file = Native.OpenDirectFile(path);
        if (identity != null && Native.Stat(file).Id != identity)
            throw new IOException("非缓冲读取来源身份发生变化。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(Page);
        IntPtr allocated = Marshal.AllocHGlobal(Page + 65536), aligned = (IntPtr)((allocated.ToInt64() + 65535) & ~65535L);
        try
        {
            long done = 0;
            progress?.Invoke(0);
            while (done < length)
            {
                token.ThrowIfCancellationRequested();
                int read = Native.DirectRead(file, aligned, Page);
                if (read == 0 || read > length - done)
                    throw new IOException("非缓冲读取期间文件大小发生变化。");
                Marshal.Copy(aligned, bytes, 0, read);
                hash.AppendData(bytes, 0, read);
                if (OperationMetrics.Active.Value is { } metrics) Interlocked.Add(ref metrics.HashBytes, read);
                done += read;
                progress?.Invoke(done);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { Marshal.FreeHGlobal(allocated); ArrayPool<byte>.Shared.Return(bytes); }
    }
}
public static partial class Native
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, int length, out int read, IntPtr overlapped);
    internal static SafeFileHandle OpenDirectFile(string path)
    {
        var handle = CreateFileW(path, 0x80000000, 5, IntPtr.Zero, 3, 0x28200000, IntPtr.Zero);
        if (handle.IsInvalid)
        { int code = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(code, path); }
        return handle;
    }
    internal static int DirectRead(SafeFileHandle handle, IntPtr buffer, int length)
    {
        if (!ReadFile(handle, buffer, length, out int read, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return read;
    }
    internal static bool DirectAlignment(string root)
    {
        using var handle = OpenVolume(root);
        if (handle.IsInvalid)
            return false;
        byte[] query = new byte[12], output = new byte[32];
        BitConverter.TryWriteBytes(query.AsSpan(), 6);
        if (!DeviceIoControl(handle, 0x002d1400, query, query.Length, output, output.Length, out int length, IntPtr.Zero) || length < 28)
            return false;
        int logical = BitConverter.ToInt32(output, 16), physical = BitConverter.ToInt32(output, 20);
        return logical is >= 512 and <= 65536 && physical is >= 512 and <= 65536 && (logical & (logical - 1)) == 0 && (physical & (physical - 1)) == 0;
    }
}
