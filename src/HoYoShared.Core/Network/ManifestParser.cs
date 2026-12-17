using System.Text;

namespace HoYoShared.Core;

internal static class ManifestParser
{
    readonly record struct Field(int Number, ulong Integer, ReadOnlyMemory<byte>? Bytes);
    static IEnumerable<Field> Fields(ReadOnlyMemory<byte> data)
    {
        int pos = 0;
        while (pos < data.Length)
        {
            ulong tag = BinaryData.Varint(data.Span, ref pos);
            int n = checked((int)(tag >> 3));
            if (n == 0)
                throw new InvalidDataException("无效 protobuf 字段。");
            int wire = (int)(tag & 7);
            if (wire == 0)
                yield return new(n, BinaryData.Varint(data.Span, ref pos), null);
            else if (wire == 2)
                yield return new(n, 0, BinaryData.Blob(data, ref pos, "清单字段截断。"));
            else if (wire is 1 or 5)
            {
                int size = wire == 1 ? 8 : 4;
                if (size > data.Length - pos)
                    throw new InvalidDataException("清单字段截断。");
                pos += size;
            }
            else
                throw new InvalidDataException("不支持的清单格式。");
        }
    }
    static Field Find(List<Field> fields, int n)
    {
        foreach (var field in fields)
            if (field.Number == n) return field;
        return default;
    }
    static string Text(List<Field> fields, int n) => Encoding.UTF8.GetString(Find(fields, n).Bytes.GetValueOrDefault().Span);
    static long Number(List<Field> fields, int n) => checked((long)Find(fields, n).Integer);

    public static List<Entry> Parse(byte[] bytes, string category, Download download, CancellationToken token)
    {
        List<Entry> entries = [];
        foreach (var item in Fields(bytes))
        {
            token.ThrowIfCancellationRequested();
            if (item.Number != 1) continue;
            var file = Fields(item.Bytes ?? throw new InvalidDataException()).ToList();
            if (file.Any(x => x.Number == 3 && x.Integer != 0)) continue;
            var e = new Entry
            {
                Name = Text(file, 1), Size = Number(file, 4), Md5 = Text(file, 5).ToLowerInvariant(),
                Category = category, Download = download
            };
            foreach (var field in file)
            {
                if (field.Number != 2) continue;
                var chunk = Fields(field.Bytes ?? throw new InvalidDataException()).ToList();
                e.Chunks.Add(new()
                {
                    Id = Text(chunk, 1), Md5 = Text(chunk, 2).ToLowerInvariant(),
                    Offset = Number(chunk, 3), CompressedSize = Number(chunk, 4),
                    Size = checked((int)Number(chunk, 5)), CompressedMd5 = Text(chunk, 7).ToLowerInvariant()
                });
            }
            Validate(e);
            entries.Add(e);
        }
        if (entries.Count == 0)
            throw new InvalidDataException("官方清单为空。");
        return entries;
    }
    public static Chunk[] Validate(Entry e)
    {
        _ = Paths.RelativeParts(e.Name);
        if (!Hashes.IsDigest(e.Md5) || e.Size < 0)
            throw new InvalidDataException("无效文件校验字段。");
        var chunks = e.Chunks.Count < 2 ? e.Chunks.ToArray() : e.Chunks.OrderBy(x => x.Offset).ToArray();
        long next = 0;
        foreach (var c in chunks)
        {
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
