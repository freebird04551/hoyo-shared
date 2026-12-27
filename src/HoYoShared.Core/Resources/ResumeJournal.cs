namespace HoYoShared.Core;

// A compact bitmap followed by checksummed runs of equal changes. It is a hint;
// recovered data is always hashed before reuse, including after a torn record.
internal sealed class ResumeJournal(string root, string identity, int count)
{
    const int FixedHeader = 48, DigestSize = 16, RecordSize = 24;
    readonly string path = Paths.Safe(root, identity + ".journal");
    readonly string fixedSnapshot = Paths.Safe(root, identity + ".next");
    static int BitmapBytes(int chunks) => (int)((chunks + 7L) / 8);
    static int SnapshotSize(int chunks, bool bound) => FixedHeader + BitmapBytes(chunks) + (bound ? 2 : 1) * DigestSize;
    internal string? DataId { get; set; }
    static long MaxBytes(int chunks, bool bound) =>
        SnapshotSize(chunks, bound) + Math.Max(64 * 1024, (long)BitmapBytes(chunks) * 16);
    // Compaction creates the new snapshot before replacing the live journal.
    internal static long PeakAllocation(int chunks, long unit, long allocated = 0, bool bound = true) =>
        Math.Max(0, Preflight.Allocated(MaxBytes(chunks, bound), unit) - allocated / unit * unit)
        + Preflight.Allocated(SnapshotSize(chunks, bound), unit);
    internal static long Allocated(string path, string identity, int chunks, string dataId)
    {
        try
        {
            if (!File.Exists(path)) return 0;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Native.ConfirmPrivateFile(input.SafeFileHandle, path);
            var stamp = Native.Stamp(input.SafeFileHandle);
            if (stamp.Length > MaxBytes(chunks, true) || ReadSnapshot(input, stamp.Length, identity, chunks, dataId, true) == null) return 0;
            return Native.PrivateAllocation(input.SafeFileHandle, stamp) ?? 0;
        }
        catch (Exception error) when (Paths.IsFileError(error)) { return 0; }
    }
    long Limit => MaxBytes(count, DataId != null);
    long committed;
    Native.FileStamp? observed;
    long? usn;
    uint sequence;
    byte[] chain = [];

    // A file ID is needed only for early retirement. Older snapshots still support verified recovery.
    static byte[] DataTag(string id) => SHA256.HashData(Encoding.UTF8.GetBytes(id))[..DigestSize];
    static byte[]? ReadSnapshot(FileStream input, long available, string identity, int? count, string? dataId = null, bool requireBound = false)
    {
        if (available < SnapshotSize(0, false)) return null;
        Span<byte> header = stackalloc byte[FixedHeader];
        input.ReadExactly(header);
        int chunks = BinaryPrimitives.ReadInt32LittleEndian(header[40..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header[44..]);
        bool bound = header[..8].SequenceEqual("HYRSM002"u8);
        if (!bound && (requireBound || !header[..8].SequenceEqual("HYRSM001"u8))) return null;
        if (!header[8..40].SequenceEqual(Convert.FromHexString(identity))
            || chunks < 0 || count != null && chunks != count || size != BitmapBytes(chunks)) return null;
        int length = SnapshotSize(chunks, bound);
        if (available < length) return null;
        byte[] bytes = new byte[length];
        header.CopyTo(bytes);
        input.ReadExactly(bytes.AsSpan(FixedHeader));
        if (bound && dataId != null && !bytes.AsSpan(FixedHeader + size, DigestSize).SequenceEqual(DataTag(dataId))) return null;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes.AsSpan(..^DigestSize), hash);
        return hash[..DigestSize].SequenceEqual(bytes.AsSpan(^DigestSize..)) ? bytes : null;
    }
    (Native.FileStamp, long?) Inspect(FileStream input, string? id)
    {
        var handle = input.SafeFileHandle;
        Native.ConfirmPrivateFile(handle, path, id);
        return (Native.Stamp(handle), Native.FileUsn(handle)?.Usn);
    }
    static bool AdvanceChain(Span<byte> digest, ReadOnlySpan<byte> header, ReadOnlySpan<byte> expected = default)
    {
        Span<byte> signed = stackalloc byte[RecordSize], hash = stackalloc byte[SHA256.HashSizeInBytes];
        digest.CopyTo(signed);
        header.CopyTo(signed[DigestSize..]);
        SHA256.HashData(signed, hash);
        if (!expected.IsEmpty && !hash[..DigestSize].SequenceEqual(expected)) return false;
        hash[..DigestSize].CopyTo(digest);
        return true;
    }
    public bool[] Read(bool recover = true)
    {
        committed = 0; sequence = 0; chain = []; observed = null;
        var result = new bool[count];
        using var input = Json.OpenExisting(path);
        if (input == null) return result;
        (observed, usn) = Inspect(input, null);
        if (!recover || ReadSnapshot(input, observed.Length, identity, count) is not { } snapshot) return result;
        for (int i = 0; i < count; i++) result[i] = (snapshot[FixedHeader + i / 8] & (1 << (i % 8))) != 0;
        committed = input.Position; chain = snapshot[^DigestSize..];
        Span<byte> record = stackalloc byte[RecordSize];
        long lastStart = Math.Min(observed.Length, Limit) - RecordSize;
        while (committed <= lastStart)
        {
            input.ReadExactly(record);
            int value = BinaryPrimitives.ReadInt32LittleEndian(record);
            int index = value >= 0 ? value : ~value;
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(record[4..]);
            uint length = next - sequence;
            if ((uint)index >= count || length == 0 || length > count - index) break;
            if (!AdvanceChain(chain, record[..8], record[8..])) break;
            Array.Fill(result, value >= 0, index, (int)length);
            sequence = next; committed += RecordSize;
        }
        return result;
    }
    public void Append(IReadOnlyCollection<int> changed, bool[] completed)
    {
        if (changed.Count == 0) return;
        if (committed == 0) { Snapshot(completed); return; }
        using var buffer = new RentedArray<(int Index, int End)>(changed.Count);
        var runs = buffer.Buffer.AsSpan(0, changed.Count);
        int filled = 0;
        bool ordered = true;
        foreach (int index in changed)
        {
            if (filled > 0 && index < runs[filled - 1].Index) ordered = false;
            runs[filled++] = (index, 0);
        }
        if (!ordered) runs.Sort();
        // Collapse changes in place before opening the live journal.
        // For scattered changes a compact bitmap can be much smaller than the delta alone.
        long capacity = Math.Min(Limit - committed, Math.Max(4096, 2L * SnapshotSize(count, DataId != null))) / RecordSize;
        int runCount = 0;
        for (int i = 0; i < runs.Length;)
        {
            if (runCount == capacity) { Snapshot(completed); return; }
            int index = runs[i++].Index;
            while (i < runs.Length && runs[i].Index == runs[i - 1].Index + 1 &&
                completed[runs[i].Index] == completed[index]) i++;
            runs[runCount++] = (index, i);
        }
        using var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        CheckOriginal(output);
        if (observed!.Length != committed) output.SetLength(committed);
        output.Position = committed;
        Span<byte> record = stackalloc byte[RecordSize];
        chain.CopyTo(record[8..]);
        foreach (var (index, end) in runs[..runCount])
        {
            BinaryPrimitives.WriteInt32LittleEndian(record, completed[index] ? index : ~index);
            BinaryPrimitives.WriteUInt32LittleEndian(record[4..], sequence + (uint)end);
            AdvanceChain(record[8..], record[..8]);
            output.Write(record);
        }
        OperationMetrics.Flush(output, journal: true);
        committed = output.Position;
        output.Dispose();
        Refresh(observed.Id);
        sequence += (uint)runs.Length; record[8..].CopyTo(chain);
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
    static void WriteHeader(Span<byte> header, string identity, int chunks, bool bound)
    {
        (bound ? "HYRSM002"u8 : "HYRSM001"u8).CopyTo(header);
        Convert.FromHexString(identity).CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], chunks);
        BinaryPrimitives.WriteInt32LittleEndian(header[44..], BitmapBytes(chunks));
    }
    void Snapshot(bool[] completed)
    {
        if (File.Exists(fixedSnapshot)) DeleteSnapshot(fixedSnapshot, identity, count);
        string temporary = Path.ChangeExtension(path, $"{Guid.NewGuid():N}.next");
        string id;
        byte[] header = new byte[SnapshotSize(count, DataId != null) - DigestSize];
        WriteHeader(header, identity, count, DataId != null);
        if (DataId != null) DataTag(DataId).CopyTo(header.AsSpan(^DigestSize..));
        for (int i = 0; i < count; i++) if (completed[i]) header[FixedHeader + i / 8] |= (byte)(1 << (i % 8));
        byte[] digest = SHA256.HashData(header)[..DigestSize];
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            id = Native.ConfirmPrivateFile(output.SafeFileHandle, temporary);
            output.Write(header); output.Write(digest); OperationMetrics.Flush(output, journal: true);
        }
        if (observed != null)
        {
            using var prior = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            CheckOriginal(prior);
        }
        Native.MovePrivateFile(temporary, path, id, observed != null);
        committed = header.Length + digest.Length; sequence = 0; chain = digest;
        Refresh(id);
    }
    internal static long DeleteSnapshot(string path, string identity, int? count = null)
    {
        using var input = new FileStream(Native.OpenForDeletion(path), FileAccess.Read);
        string id = Native.ConfirmPrivateFile(input.SafeFileHandle, path);
        // A matching prefix can be left alone on retry, never used as evidence for deletion.
        long length = input.Length;
        if (count is int chunks && length < SnapshotSize(chunks, false))
        {
            Span<byte> header = stackalloc byte[FixedHeader];
            Span<byte> prefix = stackalloc byte[(int)Math.Min(length, FixedHeader)];
            input.ReadExactly(prefix);
            WriteHeader(header, identity, chunks, prefix.StartsWith("HYRSM002"u8));
            if (prefix.SequenceEqual(header[..prefix.Length])) return 0;
        }
        else if (ReadSnapshot(input, length, identity, count) != null && input.Position == length)
            return Native.DeleteName(path, id, input.SafeFileHandle, measure: true);
        throw new IOException("无法确认续做临时文件的归属，已保留：" + path);
    }
    internal static long? RetireData(string path, string identity, Native.FileStamp data, bool early)
    {
        string journal = Path.ChangeExtension(path, ".journal");
        using var input = Json.OpenExisting(journal);
        Native.FileStamp? record = null;
        if (input != null)
        {
            Native.ConfirmPath(input.SafeFileHandle, journal);
            record = Native.Stamp(input.SafeFileHandle);
            if (Native.PrivateAllocation(input.SafeFileHandle, record) == null ||
                ReadSnapshot(input, record.Length, identity, null, data.Id, early) == null) return null;
        }
        else if (early) return null;
        if (Native.TryDeletePrivate(path, data) is not long removed) return null;
        input?.Dispose();
        return record == null ? removed : removed + (Native.TryDeletePrivate(journal, record) ?? 0);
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
