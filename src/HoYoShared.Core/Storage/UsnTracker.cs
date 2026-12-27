namespace HoYoShared.Core;

internal readonly record struct UsnProbe(string? Key, bool Available, long? ReadUsn = null);

// Query the actual opened file, not a historical notification or path guess.
// Share.Read excludes active writers while its USN identity is inspected.
internal sealed class UsnTracker : IDisposable
{
    readonly object gate = new();
    readonly Dictionary<string, Volume> directories = new(StringComparer.OrdinalIgnoreCase), volumes = new(StringComparer.OrdinalIgnoreCase);
    sealed record Volume(SafeFileHandle Handle, string? Serial);
    Volume For(string path)
    {
        lock (gate)
        {
            var lookup = directories.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(Path.GetDirectoryName(path.AsSpan()), out var known)) return known;
            string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
            if (directories.TryGetValue(directory, out known)) return known;
            string root = Native.VolumeRoot(directory);
            if (!volumes.TryGetValue(root, out known))
            {
                var handle = Native.OpenVolume(root);
                known = new(handle, !handle.IsInvalid && Native.JournalId(handle) != null ? Native.FileIdentity(root).Volume.ToString() : null);
                volumes.Add(root, known);
            }
            directories.Add(directory, known);
            return known;
        }
    }
    public UsnProbe Probe(string path)
    {
        var volume = For(path);
        if (volume.Serial == null) return default;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return Read(file, volume);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(null, true); }
    }
    public UsnProbe Probe(SafeFileHandle file, string path, bool contentRead = false) => Read(file, For(path), contentRead);
    internal UsnProbe Published(SafeFileHandle file, string path)
    {
        // A rename/unlink can defer its final USN until the last read handle closes.
        // Finalize that record while the verified handle still excludes writers.
        Native.CloseUsnRecord(file);
        return Probe(file, path, contentRead: true);
    }
    static UsnProbe Read(SafeFileHandle file, Volume volume, bool contentRead = false)
    {
        // Without a journal ID, a file USN can invalidate a fresh digest but cannot be a persistent key.
        if (volume.Serial == null) return contentRead ? new(null, false, Native.FileUsn(file)?.Usn) : default;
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
    // Synchronous USN queries consume the result before the next call on this thread.
    [ThreadStatic] static byte[]? usnBuffer;
    static byte[] UsnBuffer => usnBuffer ??= new byte[1024];
    static readonly byte[] UsnVersions = [2, 0, 3, 0];
    internal static void CloseUsnRecord(SafeFileHandle file) =>
        DeviceIoControl(file, 0x000900ef, null, 0, UsnBuffer, 8, out _); // FSCTL_WRITE_USN_CLOSE_RECORD

    internal static (UInt128 Id, long Usn)? FileUsn(SafeFileHandle file)
    {
        var output = UsnBuffer;
        if (!DeviceIoControl(file, 0x000900eb, UsnVersions, UsnVersions.Length, output, output.Length, out int length) || (uint)length > output.Length) return null;
        return ParseFileUsn(output.AsSpan(0, length), out _, out _);
    }
    internal static (UInt128 Id, long Usn)? ParseFileUsn(ReadOnlySpan<byte> output, out int size, out int version)
    {
        size = version = 0;
        if (output.Length < 60) return null;
        size = BitConverter.ToInt32(output);
        version = BitConverter.ToUInt16(output[4..]);
        if (size > output.Length || version is not (2 or 3) || size < (version == 2 ? 60 : 76)) return null;
        long usn = BitConverter.ToInt64(output[(version == 2 ? 24 : 40)..]);
        UInt128 id = version == 2 ? BitConverter.ToUInt64(output[8..]) : BinaryPrimitives.ReadUInt128LittleEndian(output[8..]);
        return usn < 0 ? null : (id, usn);
    }
}
