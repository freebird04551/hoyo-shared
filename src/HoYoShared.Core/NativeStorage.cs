using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HoYoShared.Core;

public static partial class Native
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputLength, byte[] output, int outputLength, out int returned, IntPtr overlapped);
    internal static SafeFileHandle OpenVolume(string volume, uint access = 0)
    {
        string name = volume.StartsWith("\\\\?\\", StringComparison.Ordinal) ? volume.TrimEnd('\\') : "\\\\.\\" + volume.TrimEnd('\\');
        return CreateFileW(name, access, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
    }
    internal static (string Id, bool? Seeks) StorageDevice(string volume)
    {
        using var handle = OpenVolume(volume);
        if (handle.IsInvalid)
            return (volume, null);
        byte[] output = new byte[32];
        string id = volume;
        if (DeviceIoControl(handle, 0x002d1080, null, 0, output, output.Length, out int length, IntPtr.Zero) && length >= 12)
            id = "disk:" + BitConverter.ToUInt32(output, 4);
        byte[] query = new byte[12];
        BitConverter.TryWriteBytes(query.AsSpan(), 7);
        bool? seeks = DeviceIoControl(handle, 0x002d1400, query, query.Length, output, output.Length, out length, IntPtr.Zero) && length >= 9 ? output[8] != 0 : null;
        return (id, seeks);
    }
    internal static bool MakeSparse(SafeFileHandle file, bool sparse = true) => DeviceIoControl(file, 0x000900c4, [sparse ? (byte)1 : (byte)0], 1, [], 0, out _, IntPtr.Zero);
    internal static List<(long Offset, long Length)>? AllocatedRanges(SafeFileHandle file, long size, CancellationToken token)
    {
        var result = new List<(long, long)>();
        long offset = 0;
        byte[] input = new byte[16], output = new byte[64 * 1024];
        while (offset < size)
        {
            token.ThrowIfCancellationRequested();
            BitConverter.TryWriteBytes(input.AsSpan(), offset);
            BitConverter.TryWriteBytes(input.AsSpan(8), size - offset);
            bool complete = DeviceIoControl(file, 0x000940cf, input, input.Length, output, output.Length, out int count, IntPtr.Zero);
            if (!complete && Marshal.GetLastWin32Error() != 234 || count < 0 || count > output.Length || count % 16 != 0)
                return null;
            long next = offset;
            for (int at = 0; at < count; at += 16)
            {
                long start = BitConverter.ToInt64(output, at), length = BitConverter.ToInt64(output, at + 8);
                if (start < 0 || length <= 0 || start > size - length)
                    return null;
                if (result.Count > 0 && start < result[^1].Item1 + result[^1].Item2)
                    return null;
                result.Add((start, length));
                next = Math.Max(next, start + length);
            }
            if (complete)
                return result;
            if (next <= offset || result.Count > 1_000_000)
                return null;
            offset = next;
        }
        return result;
    }
}
