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
    long committed;
    uint sequence;
    byte[] chain = [];

    static void Validate(string file)
    {
        if (Native.TryStat(file) is { Links: not 1 }) throw new IOException("续做记录不能使用硬链接。");
    }
    public bool[] Read()
    {
        committed = 0; sequence = 0; chain = [];
        var result = new bool[count];
        Validate(path);
        if (!File.Exists(path)) return result;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length < BaseSize) return result;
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
            result[index] = value >= 0; sequence = next; chain = record[8..].ToArray(); committed += RecordSize;
        }
        return result;
    }
    public void Append(IReadOnlyCollection<int> changed, bool[] completed)
    {
        if (changed.Count == 0) return;
        Validate(path);
        if (committed == 0 || committed + (long)changed.Count * RecordSize > Limit || !File.Exists(path))
        { Snapshot(completed); return; }
        using var output = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        output.SetLength(committed); output.Position = committed;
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
        output.Flush(true);
        committed = output.Position; sequence = nextSequence; chain = nextChain;
    }
    void Snapshot(bool[] completed)
    {
        Validate(temporary);
        byte[] header = new byte[checked(FixedHeader + BitmapSize)];
        "HYRSM001"u8.CopyTo(header); identityBytes.CopyTo(header, 8);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), count);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(44), BitmapSize);
        for (int i = 0; i < count; i++) if (completed[i]) header[FixedHeader + i / 8] |= (byte)(1 << (i % 8));
        byte[] digest = SHA256.HashData(header).AsSpan(0, DigestSize).ToArray();
        try
        {
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            { output.Write(header); output.Write(digest); output.Flush(true); }
            File.Move(temporary, path, true);
            committed = BaseSize; sequence = 0; chain = digest;
        }
        finally { File.Delete(temporary); }
    }
    public void Delete() { File.Delete(path); File.Delete(temporary); }
}
