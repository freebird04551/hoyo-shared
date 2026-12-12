using Microsoft.Win32.SafeHandles;

namespace HoYoShared.Core;

internal readonly record struct UsnProbe(string? Key, bool Available);

// Query the actual opened file, not a historical notification or path guess.
// Share.Read excludes active writers while its USN identity is inspected.
internal sealed class UsnTracker : IDisposable
{
    readonly object gate = new();
    readonly Dictionary<string, Volume> directories = new(StringComparer.OrdinalIgnoreCase), volumes = new(StringComparer.OrdinalIgnoreCase);
    sealed record Volume(SafeFileHandle Handle, string Serial, bool Available);
    Volume For(string path)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        lock (gate)
        {
            if (directories.TryGetValue(directory, out var known)) return known;
            string root = Native.VolumeRoot(directory);
            if (!volumes.TryGetValue(root, out known))
            {
                var handle = Native.OpenVolume(root);
                bool available = !handle.IsInvalid && Native.JournalId(handle) != null;
                known = new(handle, available ? Native.Stat(root).Id.Split(':')[0] : "", available);
                volumes.Add(root, known);
            }
            directories.Add(directory, known);
            return known;
        }
    }
    public UsnProbe Probe(string path)
    {
        var volume = For(path);
        if (!volume.Available) return default;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return Read(file, volume);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(null, true); }
    }
    public UsnProbe Probe(SafeFileHandle file, string path) => Read(file, For(path));
    static UsnProbe Read(SafeFileHandle file, Volume volume)
    {
        if (!volume.Available) return default;
        ulong? before = Native.JournalId(volume.Handle);
        var record = Native.FileUsn(file);
        ulong? after = Native.JournalId(volume.Handle);
        return before != null && before == after && record is { } value
            ? new($"usn:{volume.Serial}:{before}:{value.Id}:{value.Usn}", true) : new(null, true);
    }
    public void Dispose() { lock (gate) { foreach (var volume in volumes.Values) volume.Handle.Dispose(); volumes.Clear(); directories.Clear(); } }
}

public static partial class Native
{
    internal static SafeFileHandle OpenVolume(string volume)
    {
        string name = volume.StartsWith("\\\\?\\", StringComparison.Ordinal) ? volume.TrimEnd('\\') : "\\\\.\\" + volume.TrimEnd('\\');
        return CreateFileW(name, 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
    }
    internal static ulong? JournalId(SafeFileHandle volume)
    {
        byte[] output = new byte[80];
        return DeviceIoControl(volume, 0x000900f4, null, 0, output, output.Length, out int length, IntPtr.Zero) && length >= 56
            ? BitConverter.ToUInt64(output) : null;
    }
    internal static (UInt128 Id, long Usn)? FileUsn(SafeFileHandle file)
    {
        byte[] output = new byte[1024], versions = [2, 0, 3, 0];
        if (!DeviceIoControl(file, 0x000900eb, versions, versions.Length, output, output.Length, out int length, IntPtr.Zero) || length < 60) return null;
        return ParseFileUsn(output.AsSpan(0, length));
    }
    internal static (UInt128 Id, long Usn)? ParseFileUsn(ReadOnlySpan<byte> output)
    {
        if (output.Length < 60) return null;
        int size = BitConverter.ToInt32(output); ushort version = BitConverter.ToUInt16(output[4..]);
        if (size > output.Length || size < 60) return null;
        if (version == 2 && BitConverter.ToInt64(output[24..]) >= 0) return (BitConverter.ToUInt64(output[8..]), BitConverter.ToInt64(output[24..]));
        if (version == 3 && size >= 76 && BitConverter.ToInt64(output[40..]) >= 0)
            return (((UInt128)BitConverter.ToUInt64(output[16..]) << 64) | BitConverter.ToUInt64(output[8..]), BitConverter.ToInt64(output[40..]));
        return null;
    }
}
