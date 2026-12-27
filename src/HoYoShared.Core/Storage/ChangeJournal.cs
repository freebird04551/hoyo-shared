namespace HoYoShared.Core;

internal sealed record JournalPoint(ulong Id, long First, long Next)
{
    public bool Covers(JournalPoint previous) => Id == previous.Id && previous.Next >= First && previous.Next <= Next;
}
internal readonly record struct FileChange(string Id, string Parent, string Name, uint Reason);
internal interface IChangeJournal
{
    JournalPoint? Capture(string root);
    bool Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token, Func<FileChange, bool> visit);
}
internal sealed class ChangeJournal : IChangeJournal
{
    static readonly UnicodeEncoding FileNames = new(false, false, true);
    public JournalPoint? Capture(string root)
    {
        using var handle = Native.OpenJournal(root);
        return handle.IsInvalid ? null : Native.JournalPoint(handle);
    }
    public bool Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token, Func<FileChange, bool> visit)
    {
        token.ThrowIfCancellationRequested();
        if (!current.Covers(previous)) return false;
        using var handle = Native.OpenJournal(root);
        if (handle.IsInvalid) return false;
        bool Covered() => Native.JournalPoint(handle) is { } after && after.Id == current.Id && after.First <= previous.Next;
        long start = previous.Next;
        if (start == current.Next) return Covered();
        string serial = Native.FileIdentity(root).Volume.ToString();
        using var buffer = new RentedArray<byte>(64 * 1024);
        byte[] query = new byte[40], output = buffer.Buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(query.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(query.AsSpan(32), current.Id);
        int bytes = 0;
        while (start < current.Next)
        {
            token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt64LittleEndian(query, start);
            if (!Native.ReadJournal(handle, query, output, out int length) || length < 8 || (bytes += length) > 32 * 1024 * 1024)
                return false;
            long next = BinaryPrimitives.ReadInt64LittleEndian(output);
            if (next <= start || !TryVisit(output.AsSpan(8, length - 8), serial, start, current.Next, visit))
                return false;
            start = next;
        }
        return Covered();
    }
    // On failure the caller discards the entire scan, including earlier batches.
    internal static bool TryVisit(ReadOnlySpan<byte> records, string serial, long lastUsn, long end, Func<FileChange, bool> visit)
    {
        while (!records.IsEmpty)
        {
            if (Native.ParseFileUsn(records, out int length, out int version) is not (var id, var usn) || length % 8 != 0)
                return false;
            var record = records[..length];
            int nameFields = version == 2 ? 56 : 72;
            int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(record[nameFields..]), nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[(nameFields + 2)..]);
            if (nameBytes % 2 != 0 || nameOffset < nameFields + 4 || nameOffset > length - nameBytes || usn < lastUsn)
                return false;
            lastUsn = usn;
            if (usn < end)
            {
                UInt128 parent = version == 2 ? BinaryPrimitives.ReadUInt64LittleEndian(record[16..]) : BinaryPrimitives.ReadUInt128LittleEndian(record[24..]);
                string name;
                try { name = FileNames.GetString(record.Slice(nameOffset, nameBytes)); }
                catch (DecoderFallbackException) { return false; }
                if (name is "" or "." or ".." || name.IndexOfAny(['\\', '/', '\0']) >= 0)
                    return false;
                uint reason = BinaryPrimitives.ReadUInt32LittleEndian(record[(nameFields - 16)..]);
                if (!visit(new($"{serial}:{id}", $"{serial}:{parent}", name, reason))) return false;
            }
            records = records[length..];
        }
        return true;
    }
}
public static partial class Native
{
    internal static SafeFileHandle OpenJournal(string root) => OpenVolume(VolumeRoot(root), 0x80000000);
    internal static ulong? JournalId(SafeFileHandle handle) =>
        DeviceIoControl(handle, 0x000900f4, null, 0, UsnBuffer, 80, out int length) && length >= 56
            ? BitConverter.ToUInt64(UsnBuffer) : null;
    internal static JournalPoint? JournalPoint(SafeFileHandle handle)
    {
        if (JournalId(handle) is not ulong id) return null;
        long first = BitConverter.ToInt64(UsnBuffer, 8), next = BitConverter.ToInt64(UsnBuffer, 16);
        return id != 0 && first >= 0 && next >= first ? new(id, first, next) : null;
    }
    internal static bool ReadJournal(SafeFileHandle handle, byte[] query, byte[] output, out int length) => DeviceIoControl(handle, 0x000900bb, query, query.Length, output, output.Length, out length);
}
