using System.Buffers.Binary;
using System.Security.Cryptography;

namespace HoYoShared.Core;

// A compact bitmap followed by checksummed, sequenced changes. It is a hint;
// recovered data is always hashed before reuse, including after a torn record.
internal sealed class ResumeJournal(string root, string identity, int count)
{
    const int FixedHeader = 48, DigestSize = 16, RecordSize = 24;
    readonly string path = Paths.Safe(root, identity + ".journal");
    readonly string temporary = Paths.Safe(root, identity + ".next");
    readonly byte[] identityBytes = Convert.FromHexString(identity);
    int BitmapSize => checked((int)(((long)count + 7) / 8));
    long BaseSize => FixedHeader + (long)BitmapSize + DigestSize;
    long Limit => BaseSize + Math.Max(64 * 1024, (long)BitmapSize * 16);
    long committed, observedLength;
    string? journalId;
    uint sequence;
    byte[] chain = [];

    static string? Validate(string file, long? length = null)
    {
        var info = Native.TryStat(file);
        if (info is { Links: not 1 }) throw new IOException("续做记录不能使用硬链接。");
        if (length.HasValue && info?.Length != length) throw new IOException("续做记录长度发生变化，已停止写入。");
        return info?.Id;
    }
    public bool[] Read()
    {
        committed = 0; sequence = 0; chain = [];
        var result = new bool[count];
        journalId = Validate(path);
        if (journalId == null) return result;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Native.ConfirmPrivateFile(input.SafeFileHandle, path, journalId);
        observedLength = input.Length;
        if (observedLength < BaseSize) return result;
        byte[] header = new byte[checked(FixedHeader + BitmapSize)];
        input.ReadExactly(header);
        if (!header.AsSpan(0, 8).SequenceEqual("HYRSM001"u8) || !header.AsSpan(8, 32).SequenceEqual(identityBytes)
            || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(40)) != count
            || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(44)) != BitmapSize) return result;
        byte[] digest = new byte[DigestSize]; input.ReadExactly(digest);
        if (!SHA256.HashData(header).AsSpan(0, DigestSize).SequenceEqual(digest)) return result;
        for (int i = 0; i < count; i++) result[i] = (header[FixedHeader + i / 8] & (1 << (i % 8))) != 0;
        committed = BaseSize; chain = digest;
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
        string? id = Validate(path, journalId == null ? null : observedLength);
        if (id != null && id != journalId) throw new IOException("续做记录已被替换，已停止写入。");
        if (committed == 0 || committed + (long)changed.Count * RecordSize > Limit || id == null)
        { Snapshot(completed); return; }
        using var output = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        Native.ConfirmPrivateFile(output.SafeFileHandle, path, id);
        if (output.Length != observedLength) throw new IOException("续做记录在追加前发生变化。");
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
        observedLength = committed = output.Position; sequence = nextSequence; chain = nextChain;
    }
    void Snapshot(bool[] completed)
    {
        string? id = Validate(temporary);
        byte[] header = new byte[checked(FixedHeader + BitmapSize)];
        "HYRSM001"u8.CopyTo(header); identityBytes.CopyTo(header, 8);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), count);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(44), BitmapSize);
        for (int i = 0; i < count; i++) if (completed[i]) header[FixedHeader + i / 8] |= (byte)(1 << (i % 8));
        byte[] digest = SHA256.HashData(header).AsSpan(0, DigestSize).ToArray();
        using (var output = new FileStream(temporary, id == null ? FileMode.CreateNew : FileMode.Open, FileAccess.Write, FileShare.None))
        {
            id = Native.ConfirmPrivateFile(output.SafeFileHandle, temporary, id);
            output.SetLength(0);
            output.Write(header); output.Write(digest); OperationMetrics.Flush(output);
        }
        string? previous = Validate(path, journalId == null ? null : observedLength);
        if (previous != null && previous != journalId || Validate(temporary) != id)
            throw new IOException("续做记录已被替换，已停止发布。");
        Native.MovePrivateFile(temporary, path, id, previous != null);
        journalId = id;
        observedLength = committed = BaseSize; sequence = 0; chain = digest;
    }
    public void Delete()
    {
        if (journalId != null && Validate(path) == journalId) Native.DeleteName(path, journalId);
        if (Validate(temporary) is { } id) Native.DeleteName(temporary, id);
    }
}
