namespace HoYoShared.Core;

internal static class ManifestParser
{
    readonly record struct Field(int Number, ulong Integer, ReadOnlyMemory<byte>? Bytes)
    {
        public string Text => Encoding.UTF8.GetString(Bytes.GetValueOrDefault().Span);
        public string Digest(string existing) => Ascii.EqualsIgnoreCase(Bytes.GetValueOrDefault().Span, existing)
            ? existing : Text.ToLowerInvariant();
        public long Value => checked((long)Integer);
    }

    static Field Next(ReadOnlyMemory<byte> data, ref int pos, CancellationToken token)
    {
        while (pos < data.Length)
        {
            token.ThrowIfCancellationRequested();
            ulong tag = BinaryData.Varint(data.Span, ref pos);
            int n = checked((int)(tag >> 3)), wire = (int)(tag & 7);
            if (n == 0) throw new InvalidDataException("无效 protobuf 字段。");
            if (wire == 0) return new(n, BinaryData.Varint(data.Span, ref pos), null);
            if (wire == 2) return new(n, 0, BinaryData.Blob(data, ref pos, "清单字段截断。"));
            if (wire is not (1 or 5)) throw new InvalidDataException("不支持的清单格式。");
            int size = wire == 1 ? 8 : 4;
            if (size > data.Length - pos) throw new InvalidDataException("清单字段截断。");
            pos += size;
        }
        return default;
    }

    // Keep the first scalar value and all repeated chunk records, in wire order.
    static bool ReadFields(Field record, Field[] values, CancellationToken token, List<Field>? chunks = null)
    {
        Array.Clear(values);
        var data = record.Bytes ?? throw new InvalidDataException();
        bool directory = false;
        for (int pos = 0; Next(data, ref pos, token) is { Number: > 0 } field;)
        {
            if (field.Number == 2) chunks?.Add(field);
            if (chunks != null && field.Number == 3 && field.Integer != 0) directory = true;
            if (field.Number < values.Length && values[field.Number].Number == 0) values[field.Number] = field;
        }
        return directory;
    }

    public static List<Entry> Parse(byte[] bytes, string category, Download download, CancellationToken token)
    {
        List<Entry> entries = [];
        ReadOnlyMemory<byte> data = bytes;
        var values = new Field[8];
        List<Field> chunks = [];
        for (int pos = 0; Next(data, ref pos, token) is { Number: > 0 } item;)
        {
            if (item.Number != 1) continue;
            chunks.Clear();
            if (ReadFields(item, values, token, chunks)) continue;
            var e = new Entry
            {
                Name = values[1].Text, Size = values[4].Value, Md5 = values[5].Text.ToLowerInvariant(),
                Category = category, Download = download
            };
            e.Chunks.Capacity = chunks.Count;
            foreach (var field in chunks)
            {
                token.ThrowIfCancellationRequested();
                ReadFields(field, values, token);
                string digest = values[2].Digest(e.Md5);
                e.Chunks.Add(new()
                {
                    Id = values[1].Text, Md5 = digest,
                    Offset = values[3].Value, CompressedSize = values[4].Value,
                    Size = checked((int)values[5].Value), CompressedMd5 = values[7].Digest(digest)
                });
            }
            Validate(e, token);
            entries.Add(e);
        }
        if (entries.Count == 0)
            throw new InvalidDataException("官方清单为空。");
        return entries;
    }
    public static IReadOnlyList<Chunk> Ordered(Entry entry, CancellationToken token = default) =>
        StableOrder.By(entry.Chunks, chunk => chunk.Offset, token);
    public static IReadOnlyList<Chunk> Validate(Entry e, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Paths.ValidateRelative(e.Name);
        if (!Hashes.IsDigest(e.Md5) || e.Size < 0)
            throw new InvalidDataException("无效文件校验字段。");
        var chunks = Ordered(e, token);
        long next = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var c = chunks[i];
            if (c.Offset != next || c.Size is < 0 or > Chunk.MaxSize || c.CompressedSize is < 0 or > Chunk.MaxCompressedSize
                || !Hashes.IsDigest(c.Md5) || c.CompressedMd5.Length > 0 && !Hashes.IsDigest(c.CompressedMd5)
                || c.Id.Length == 0 || c.Id.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '-' and not '_' and not '.'))
                throw new InvalidDataException("无效资源块范围或校验字段。");
            next = checked(next + c.Size);
        }
        if (next != e.Size)
            throw new InvalidDataException("资源块未完整覆盖文件。");
        return chunks;
    }
}
