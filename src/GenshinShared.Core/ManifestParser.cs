using System.Text;

namespace GenshinShared.Core;

internal static class ManifestParser
{
    public sealed record Field(int Number, ulong Integer, byte[]? Bytes);
    public static List<Field> Fields(byte[] data)
    {
        List<Field> fields = [];
        int pos = 0;
        while (pos < data.Length)
        {
            ulong tag = BinaryData.Varint(data, ref pos);
            int n = checked((int)(tag >> 3));
            if (n == 0)
                throw new InvalidDataException("无效 protobuf 字段。");
            switch (tag & 7)
            {
                case 0:
                    fields.Add(new(n, BinaryData.Varint(data, ref pos), null));
                    break;
                case 2:
                    int len = checked((int)BinaryData.Varint(data, ref pos));
                    if (len > data.Length - pos)
                        throw new InvalidDataException("清单字段截断。");
                    fields.Add(new(n, 0, data.AsSpan(pos, len).ToArray()));
                    pos += len;
                    break;
                case 1:
                case 5:
                    int size = (tag & 7) == 1 ? 8 : 4;
                    if (size > data.Length - pos)
                        throw new InvalidDataException("清单字段截断。");
                    pos += size;
                    break;
                default:
                    throw new InvalidDataException("不支持的清单格式。");
            }
        }
        return fields;
    }
    public static List<Entry> Parse(byte[] bytes)
    {
        List<Entry> entries = [];
        foreach (var item in Fields(bytes).Where(x => x.Number == 1))
        {
            var fs = Fields(item.Bytes ?? throw new InvalidDataException());
            if (fs.Any(x => x.Number == 3 && x.Integer != 0))
                continue;
            string Text(int n) => Encoding.UTF8.GetString(fs.FirstOrDefault(x => x.Number == n)?.Bytes ?? []);
            var chunks = new List<Chunk>();
            foreach (var cf in fs.Where(x => x.Number == 2))
            {
                var cs = Fields(cf.Bytes ?? throw new InvalidDataException());
                string S(int n) => Encoding.UTF8.GetString(cs.FirstOrDefault(x => x.Number == n)?.Bytes ?? []);
                long N(int n) => checked((long)(cs.FirstOrDefault(x => x.Number == n)?.Integer ?? 0));
                chunks.Add(new()
                {
                    Id = S(1),
                    Md5 = S(2).ToLowerInvariant(),
                    Offset = N(3),
                    CompressedSize = N(4),
                    Size = checked((int)N(5)),
                    CompressedMd5 = S(7).ToLowerInvariant()
                });
            }
            var e = new Entry { Name = Text(1), Md5 = Text(5).ToLowerInvariant(), Size = checked((long)(fs.FirstOrDefault(x => x.Number == 4)?.Integer ?? 0)), Chunks = chunks };
            Validate(e);
            entries.Add(e);
        }
        if (entries.Count == 0)
            throw new InvalidDataException("官方清单为空。");
        return entries;
    }
    public static void Validate(Entry e)
    {
        _ = Paths.Safe(Path.GetTempPath(), e.Name);
        if (!Hashes.IsDigest(e.Md5) || e.Size < 0)
            throw new InvalidDataException("无效文件校验字段。");
        long next = 0;
        foreach (var c in e.Chunks.OrderBy(x => x.Offset))
        {
            if (c.Offset != next || c.Size < 0 || c.Size > 64 * 1024 * 1024 || c.CompressedSize < 0 || c.CompressedSize > 80 * 1024 * 1024 || !Hashes.IsDigest(c.Md5) || (c.CompressedMd5.Length > 0 && !Hashes.IsDigest(c.CompressedMd5)) || c.Id.Length == 0 || c.Id.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '-' and not '_' and not '.'))
                throw new InvalidDataException("无效资源块范围或校验字段。");
            next = checked(next + c.Size);
        }
        if (next != e.Size)
            throw new InvalidDataException("资源块未完整覆盖文件。");
    }
}
