using System.Buffers.Binary;
using System.Security.Cryptography;

namespace HoYoShared.Core;

// A compact bitmap followed by checksummed, sequenced changes. It is a hint;
// recovered data is always hashed before reuse, including after a torn record.
internal sealed class ResumeJournal(string root, string identity, int count)
{
    const int FixedHeader = 48, DigestSize = 16, RecordSize = 24;
    readonly string path = Paths.Safe(root, identity + ".journal");
    readonly string fixedSnapshot = Paths.Safe(root, identity + ".next");
    static int BitmapBytes(int chunks) => (int)((chunks + 7L) / 8);
    readonly int bitmapSize = BitmapBytes(count);
    long BaseSize => FixedHeader + (long)bitmapSize + DigestSize;
    long Limit => BaseSize + Math.Max(64 * 1024, (long)bitmapSize * 16);
    long committed;
    Native.FileStamp? observed;
    long? usn;
    uint sequence;
    byte[] chain = [];

    static byte[]? ReadSnapshot(FileStream input, string identity, int? count)
    {
        if (input.Length < FixedHeader + DigestSize) return null;
        Span<byte> header = stackalloc byte[FixedHeader];
        input.ReadExactly(header);
        int chunks = BinaryPrimitives.ReadInt32LittleEndian(header[40..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header[44..]);
        if (!header[..8].SequenceEqual("HYRSM001"u8) || !header[8..40].SequenceEqual(Convert.FromHexString(identity))
            || chunks < 0 || count != null && chunks != count || size != BitmapBytes(chunks)
            || input.Length < FixedHeader + (long)size + DigestSize) return null;
        byte[] bytes = new byte[FixedHeader + size + DigestSize];
        header.CopyTo(bytes);
        input.ReadExactly(bytes.AsSpan(FixedHeader));
        var hash = SHA256.HashData(bytes.AsSpan(..^DigestSize));
        return hash.AsSpan(0, DigestSize).SequenceEqual(bytes.AsSpan(^DigestSize..)) ? bytes : null;
    }
    (Native.FileStamp, long?) Inspect(FileStream input, string? id)
    {
        var handle = input.SafeFileHandle;
        Native.ConfirmPrivateFile(handle, path, id);
        return (Native.Stamp(handle), Native.FileUsn(handle)?.Usn);
    }
    public bool[] Read()
    {
        committed = 0; sequence = 0; chain = []; observed = null;
        var result = new bool[count];
        using var input = Json.OpenExisting(path);
        if (input == null) return result;
        (observed, usn) = Inspect(input, null);
        if (ReadSnapshot(input, identity, count) is not { } snapshot) return result;
        for (int i = 0; i < count; i++) result[i] = (snapshot[FixedHeader + i / 8] & (1 << (i % 8))) != 0;
        committed = BaseSize; chain = snapshot[^DigestSize..];
        Span<byte> record = stackalloc byte[RecordSize], signed = stackalloc byte[RecordSize];
        while (input.Position <= input.Length - RecordSize && committed <= Limit - RecordSize)
        {
            input.ReadExactly(record);
            int value = BinaryPrimitives.ReadInt32LittleEndian(record);
            int index = value >= 0 ? value : ~value;
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(record[4..]);
            chain.CopyTo(signed); record[..8].CopyTo(signed[DigestSize..]);
            if ((uint)index >= count || next != sequence + 1 || !SHA256.HashData(signed).AsSpan(0, DigestSize).SequenceEqual(record[8..])) break;
            result[index] = value >= 0; sequence = next; record[8..].CopyTo(chain); committed += RecordSize;
        }
        return result;
    }
    public void Append(IReadOnlyCollection<int> changed, bool[] completed)
    {
        if (changed.Count == 0) return;
        if (committed == 0 || committed + (long)changed.Count * RecordSize > Limit)
        { Snapshot(completed); return; }
        using var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        CheckOriginal(output);
        output.SetLength(committed);
        output.Position = committed;
        byte[] nextChain = chain;
        uint nextSequence = sequence;
        Span<byte> record = stackalloc byte[RecordSize], signed = stackalloc byte[RecordSize];
        foreach (int index in changed.Order())
        {
            BinaryPrimitives.WriteInt32LittleEndian(record, completed[index] ? index : ~index);
            BinaryPrimitives.WriteUInt32LittleEndian(record[4..], ++nextSequence);
            nextChain.CopyTo(signed); record[..8].CopyTo(signed[DigestSize..]);
            nextChain = SHA256.HashData(signed).AsSpan(0, DigestSize).ToArray(); nextChain.CopyTo(record[8..]);
            output.Write(record);
        }
        OperationMetrics.Flush(output);
        committed = output.Position;
        output.Dispose();
        Refresh(observed!.Id);
        sequence = nextSequence; chain = nextChain;
    }
    void CheckOriginal(FileStream file)
    {
        if (Inspect(file, observed?.Id) != (observed, usn))
            throw new IOException("续做记录发生变化，已停止写入。");
    }
    void Refresh(string id)
    {
        // NTFS finalizes write and rename metadata on close.
        using var input = File.OpenRead(path);
        (observed, usn) = Inspect(input, id);
        if (observed.Length != committed) throw new IOException("续做记录长度发生变化。");
    }
    static void WriteHeader(Span<byte> header, string identity, int chunks)
    {
        "HYRSM001"u8.CopyTo(header);
        Convert.FromHexString(identity).CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], chunks);
        BinaryPrimitives.WriteInt32LittleEndian(header[44..], BitmapBytes(chunks));
    }
    void Snapshot(bool[] completed)
    {
        if (File.Exists(fixedSnapshot)) DeleteSnapshot(fixedSnapshot, identity, count);
        string temporary = Path.ChangeExtension(path, $"{Guid.NewGuid():N}.next");
        string id;
        byte[] header = new byte[FixedHeader + bitmapSize];
        WriteHeader(header, identity, count);
        for (int i = 0; i < count; i++) if (completed[i]) header[FixedHeader + i / 8] |= (byte)(1 << (i % 8));
        byte[] digest = SHA256.HashData(header).AsSpan(0, DigestSize).ToArray();
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            id = Native.ConfirmPrivateFile(output.SafeFileHandle, temporary, null);
            output.Write(header); output.Write(digest); OperationMetrics.Flush(output);
        }
        if (observed != null)
        {
            using var prior = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            CheckOriginal(prior);
        }
        Native.MovePrivateFile(temporary, path, id, observed != null);
        committed = BaseSize; sequence = 0; chain = digest;
        Refresh(id);
    }
    internal static long DeleteSnapshot(string path, string identity, int? count = null)
    {
        using var input = new FileStream(Native.OpenForDeletion(path), FileAccess.Read);
        string id = Native.ConfirmPrivateFile(input.SafeFileHandle, path, null);
        // A matching prefix can be left alone on retry, never used as evidence for deletion.
        if (count is int chunks && input.Length < FixedHeader + BitmapBytes(chunks) + DigestSize)
        {
            Span<byte> header = stackalloc byte[FixedHeader];
            Span<byte> prefix = stackalloc byte[(int)Math.Min(input.Length, FixedHeader)];
            WriteHeader(header, identity, chunks);
            input.ReadExactly(prefix);
            if (prefix.SequenceEqual(header[..prefix.Length])) return 0;
        }
        else if (ReadSnapshot(input, identity, count) != null && input.Position == input.Length)
        {
            Native.DeleteName(path, id, input.SafeFileHandle);
            return input.Length;
        }
        throw new IOException("无法确认续做临时文件的归属，已保留：" + path);
    }
    public void Delete()
    {
        if (File.Exists(fixedSnapshot)) DeleteSnapshot(fixedSnapshot, identity, count);
        if (observed == null || Native.TryStamp(path) != observed) return;
        using var file = new FileStream(Native.OpenForDeletion(path), FileAccess.Read);
        CheckOriginal(file);
        Native.DeleteName(path, observed.Id, file.SafeFileHandle);
    }
}
