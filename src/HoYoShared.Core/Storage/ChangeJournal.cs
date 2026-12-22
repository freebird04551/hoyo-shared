using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace HoYoShared.Core;

internal sealed record JournalPoint(ulong Id, long First, long Next);
internal sealed record FileChange(string Id, string Parent, string Name, uint Reason);
internal interface IChangeJournal
{
    JournalPoint? Capture(string root);
    IReadOnlyList<FileChange>? Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token);
}
internal sealed class ChangeJournal : IChangeJournal
{
    static readonly UnicodeEncoding FileNames = new(false, false, true);
    public JournalPoint? Capture(string root)
    {
        using var handle = Native.OpenJournal(root);
        return handle.IsInvalid ? null : Native.JournalPoint(handle);
    }
    public IReadOnlyList<FileChange>? Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token)
    {
        if (previous.Id != current.Id || previous.Next < current.First || previous.Next > current.Next)
            return null;
        using var handle = Native.OpenJournal(root);
        if (handle.IsInvalid)
            return null;
        string serial = Native.Stat(root).Id.Split(':')[0];
        var result = new List<FileChange>();
        long start = previous.Next;
        byte[] query = new byte[40], output = start < current.Next ? new byte[64 * 1024] : [];
        BinaryPrimitives.WriteUInt32LittleEndian(query.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(query.AsSpan(32), current.Id);
        int bytes = 0;
        while (start < current.Next)
        {
            token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt64LittleEndian(query, start);
            if (!Native.ReadJournal(handle, query, output, out int length) || length < 8 || (bytes += length) > 32 * 1024 * 1024)
                return null;
            long next = BinaryPrimitives.ReadInt64LittleEndian(output);
            if (next <= start || !TryAppend(output.AsSpan(8, length - 8), serial, start, current.Next, result))
                return null;
            start = next;
        }
        var after = Native.JournalPoint(handle);
        return after != null && after.Id == current.Id && after.First <= previous.Next ? result : null;
    }
    // On failure the caller discards the entire scan, including earlier batches.
    internal static bool TryAppend(ReadOnlySpan<byte> records, string serial, long first, long end, List<FileChange> result)
    {
        long lastUsn = first;
        while (!records.IsEmpty)
        {
            if (records.Length < 8)
                return false;
            int length = BinaryPrimitives.ReadInt32LittleEndian(records);
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(records[4..]);
            int minimum = version == 2 ? 60 : version == 3 ? 76 : int.MaxValue;
            if (length < minimum || length > records.Length || length % 8 != 0)
                return false;
            var record = records[..length];
            int usnOffset = version == 2 ? 24 : 40, nameFields = version == 2 ? 56 : 72;
            long usn = BinaryPrimitives.ReadInt64LittleEndian(record[usnOffset..]);
            int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(record[nameFields..]), nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[(nameFields + 2)..]);
            if (nameBytes % 2 != 0 || nameOffset < minimum || nameOffset > length - nameBytes || usn < lastUsn)
                return false;
            lastUsn = usn;
            if (usn < end)
            {
                UInt128 id = version == 2 ? BinaryPrimitives.ReadUInt64LittleEndian(record[8..]) : BinaryPrimitives.ReadUInt128LittleEndian(record[8..]);
                UInt128 parent = version == 2 ? BinaryPrimitives.ReadUInt64LittleEndian(record[16..]) : BinaryPrimitives.ReadUInt128LittleEndian(record[24..]);
                string name;
                try { name = FileNames.GetString(record.Slice(nameOffset, nameBytes)); }
                catch (DecoderFallbackException) { return false; }
                if (name is "" or "." or ".." || name.IndexOfAny(['\\', '/', '\0']) >= 0)
                    return false;
                uint reason = BinaryPrimitives.ReadUInt32LittleEndian(record[(usnOffset + 16)..]);
                result.Add(new(serial + ":" + id, serial + ":" + parent, name, reason));
            }
            records = records[length..];
        }
        return true;
    }
}
public static partial class Native
{
    internal static SafeFileHandle OpenJournal(string root) => OpenVolume(VolumeRoot(root), 0x80000000);
    internal static ulong? JournalId(SafeFileHandle handle, out byte[] output)
    {
        output = new byte[80];
        return DeviceIoControl(handle, 0x000900f4, null, 0, output, output.Length, out int length, IntPtr.Zero) && length >= 56
            ? BitConverter.ToUInt64(output) : null;
    }
    internal static JournalPoint? JournalPoint(SafeFileHandle handle)
    {
        if (JournalId(handle, out var output) is not ulong id) return null;
        long first = BitConverter.ToInt64(output, 8), next = BitConverter.ToInt64(output, 16);
        return id != 0 && first >= 0 && next >= first ? new(id, first, next) : null;
    }
    internal static bool ReadJournal(SafeFileHandle handle, byte[] query, byte[] output, out int length) => DeviceIoControl(handle, 0x000900bb, query, query.Length, output, output.Length, out length, IntPtr.Zero);
}
