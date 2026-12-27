namespace HoYoShared.Core;

public static partial class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceW(string root, out uint sectors, out uint bytes, out uint free, out uint total);
    internal static long AllocationUnit(string path) =>
        GetDiskFreeSpaceW(VolumeRoot(path), out var sectors, out var bytes, out _, out _) ? Math.Max(1, (long)sectors * bytes) : 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputLength, byte[] output, int outputLength, out int returned, IntPtr overlapped = default);
    internal static SafeFileHandle OpenVolume(string volume, uint access = 0)
    {
        string prefix = volume.StartsWith("\\\\?\\", StringComparison.Ordinal) ? "" : "\\\\.\\";
        return CreateFileW(prefix + volume.TrimEnd('\\'), access, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
    }
    internal static (string Id, bool? Seeks) StorageDevice(string volume)
    {
        using var handle = OpenVolume(volume);
        if (handle.IsInvalid)
            return (volume, null);
        byte[] output = new byte[32];
        string id = volume;
        if (DeviceIoControl(handle, 0x002d1080, null, 0, output, output.Length, out int length) && length >= 12)
            id = "disk:" + BitConverter.ToUInt32(output, 4);
        return (id, QueryStorage(handle, 7, output) >= 9 ? output[8] != 0 : null);
    }
    static int QueryStorage(SafeFileHandle handle, int property, byte[] output)
    {
        byte[] query = new byte[12];
        BitConverter.TryWriteBytes(query.AsSpan(), property);
        return DeviceIoControl(handle, 0x002d1400, query, query.Length, output, output.Length, out int length) ? length : 0;
    }
    internal static bool MakeSparse(SafeFileHandle file, bool sparse = true) => DeviceIoControl(file, 0x000900c4, [sparse ? (byte)1 : (byte)0], 1, [], 0, out _);
    internal static List<(long Offset, long End)>? AllocatedRanges(SafeFileHandle file, long size, CancellationToken token)
    {
        using var rented = new RentedArray<byte>(64 * 1024);
        var output = rented.Buffer;
        var result = new List<(long, long)>();
        long offset = 0;
        byte[] input = new byte[16];
        while (offset < size)
        {
            token.ThrowIfCancellationRequested();
            BitConverter.TryWriteBytes(input.AsSpan(), offset);
            BitConverter.TryWriteBytes(input.AsSpan(8), size - offset);
            bool complete = DeviceIoControl(file, 0x000940cf, input, input.Length, output, output.Length, out int count);
            if (!complete && Marshal.GetLastWin32Error() != 234 || count < 0 || count > output.Length || count % 16 != 0)
                return null;
            long next = offset;
            for (int at = 0; at < count; at += 16)
            {
                long start = BitConverter.ToInt64(output, at), length = BitConverter.ToInt64(output, at + 8);
                if (start < next || length <= 0 || start > size - length) return null;
                next = start + length;
                result.Add((start, next));
            }
            if (complete) return result;
            if (next == offset || result.Count > 1_000_000) return null;
            offset = next;
        }
        return result;
    }
}
