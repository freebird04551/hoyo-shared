using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ZstdSharp;

namespace GenshinShared.Core;

public sealed record Download
{
    public string UrlPrefix { get; init; } = ""; public string UrlSuffix { get; init; } = ""; public int Compression
    {
        get; init;
    }
    public int Encryption
    {
        get; init;
    }
}
public sealed record Chunk
{
    [JsonPropertyName("1")] public string Id { get; init; } = "";
    [JsonPropertyName("2")] public string Md5 { get; init; } = "";
    [JsonPropertyName("3")]
    public long Offset
    {
        get; init;
    }
    [JsonPropertyName("4")]
    public long CompressedSize
    {
        get; init;
    }
    [JsonPropertyName("5")]
    public int Size
    {
        get; init;
    }
    [JsonPropertyName("7")] public string CompressedMd5 { get; init; } = "";
}
public sealed record Entry
{
    public string Name { get; init; } = ""; public long Size
    {
        get; init;
    }
    public string Md5 { get; init; } = "";
    public List<Chunk> Chunks { get; init; } = []; public Download Download { get; init; } = new(); public string Category { get; init; } = "game";
}
public sealed record Manifest
{
    public string Version { get; init; } = ""; public string Build { get; init; } = ""; public List<Entry> Entries { get; init; } = [];
}

public static class Proto
{
    public sealed record Field(int Number, ulong Integer, byte[]? Bytes);
    public static List<Field> Fields(byte[] data)
    {
        List<Field> fields = [];
        int pos = 0;
        while (pos < data.Length)
        {
            ulong tag = Discovery.Varint(data, ref pos);
            int n = checked((int)(tag >> 3));
            if (n == 0)
                throw new InvalidDataException("无效 protobuf 字段。");
            switch (tag & 7)
            {
                case 0:
                    fields.Add(new(n, Discovery.Varint(data, ref pos), null));
                    break;
                case 2:
                    int len = checked((int)Discovery.Varint(data, ref pos));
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
    public static bool Md5(string s) => s.Length == 32 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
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
        if (!Md5(e.Md5) || e.Size < 0)
            throw new InvalidDataException("无效文件校验字段。");
        long next = 0;
        foreach (var c in e.Chunks.OrderBy(x => x.Offset))
        {
            if (c.Offset != next || c.Size < 0 || c.Size > 64 * 1024 * 1024 || c.CompressedSize < 0 || c.CompressedSize > 80 * 1024 * 1024 || !Md5(c.Md5) || (c.CompressedMd5.Length > 0 && !Md5(c.CompressedMd5)) || c.Id.Length == 0 || c.Id.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '-' and not '_' and not '.'))
                throw new InvalidDataException("无效资源块范围或校验字段。");
            next = checked(next + c.Size);
        }
        if (next != e.Size)
            throw new InvalidDataException("资源块未完整覆盖文件。");
    }
}

public class Official : IDisposable
{
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
    public Official()
    {
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GenshinShared/0.2.0");
    }
    public static void ValidateUrl(Uri uri)
    {
        if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || !new[] { "mihoyo.com", "hoyoverse.com", "yuanshen.com" }.Any(x => uri.Host.Equals(x, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + x, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("拒绝非官方 HTTPS 下载地址。");
    }
    public virtual async Task<byte[]> Get(string url, int limit, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var uri = new Uri(url);
                for (int redirect = 0; redirect < 6; redirect++)
                {
                    ValidateUrl(uri);
                    using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                    if ((int)response.StatusCode is >= 300 and < 400)
                    {
                        uri = new Uri(uri, response.Headers.Location ?? throw new IOException("重定向缺少地址。"));
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > limit)
                        throw new InvalidDataException("响应超出大小限制。");
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var output = new MemoryStream();
                    byte[] buffer = new byte[64 * 1024];
                    int n;
                    while ((n = await stream.ReadAsync(buffer, ct)) > 0)
                    {
                        if (output.Length + n > limit)
                            throw new InvalidDataException("响应超出大小限制。");
                        await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                    return output.ToArray();
                }
                throw new IOException("重定向次数过多。");
            }
            catch (Exception e) when (attempt < 3 && !ct.IsCancellationRequested && (e is HttpRequestException or TaskCanceledException)) { await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct); }
        }
    }
    async Task<JsonDocument> Api(string url, CancellationToken ct)
    {
        var d = JsonDocument.Parse(await Get(url, 8 * 1024 * 1024, ct));
        if (d.RootElement.GetProperty("retcode").GetInt32() != 0)
        {
            d.Dispose();
            throw new IOException("官方接口返回错误。");
        }
        return d;
    }
    public static byte[] Decode(byte[] compressed, Download d, int expected)
    {
        if (d.Encryption != 0 || d.Compression is not 0 and not 1 || expected < 0 || expected > 128 * 1024 * 1024)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        byte[] data;
        if (d.Compression == 1)
        {
            using var z = new Decompressor();
            data = z.Unwrap(compressed, expected).ToArray();
        }
        else
            data = compressed;
        if (data.Length != expected)
            throw new InvalidDataException("资源解压大小不一致。");
        return data;
    }
    public virtual async Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken ct)
    {
        bool cn = region == "cn";
        string host = cn ? "hyp-api.mihoyo.com" : "sg-hyp-api.hoyoverse.com", launcher = cn ? "jGHBHlcOq1" : "VYTpXlbWo8", biz = cn ? "hk4e_cn" : "hk4e_global", dl = cn ? "downloader-api.mihoyo.com" : "sg-downloader-api.hoyoverse.com";
        using var branches = await Api($"https://{host}/hyp/hyp-connect/api/getGameBranches?launcher_id={launcher}", ct);
        var branch = branches.RootElement.GetProperty("data").GetProperty("game_branches").EnumerateArray().First(x => x.GetProperty("game").GetProperty("biz").GetString() == biz).GetProperty("main");
        string query = string.Join("&", new[] { "branch", "package_id", "password" }.Select(k => k + "=" + Uri.EscapeDataString(branch.GetProperty(k).GetString()!)));
        using var buildDoc = await Api($"https://{dl}/downloader/sophon_chunk/api/getBuild?{query}", ct);
        var build = buildDoc.RootElement.GetProperty("data");
        string version = build.GetProperty("tag").GetString()!;
        if (version != branch.GetProperty("tag").GetString())
            throw new IOException("官方版本正在切换，请稍后重试。");
        List<Entry> entries = [];
        var wanted = languages.Append("game").ToHashSet();
        var found = new HashSet<string>();
        foreach (var item in build.GetProperty("manifests").EnumerateArray())
        {
            string category = item.GetProperty("matching_field").GetString()!;
            if (!wanted.Contains(category))
                continue;
            found.Add(category);
            var m = item.GetProperty("manifest");
            string checksum = m.GetProperty("checksum").GetString()!.ToLowerInvariant();
            if (!Proto.Md5(checksum))
                throw new InvalidDataException("清单校验字段无效。");
            string file = Path.Combine(cache, $"csharp-{region}-{category}-{checksum}.json");
            var parsed = Json.Read<List<Entry>>(file);
            if (parsed is null)
            {
                var down = item.GetProperty("manifest_download").Deserialize<Download>(Json.Options)!;
                string id = m.GetProperty("id").GetString()!;
                if (id.Contains('/') || id.Contains('\\'))
                    throw new InvalidDataException();
                byte[] compressed = await Get(down.UrlPrefix.TrimEnd('/') + "/" + id + down.UrlSuffix, 128 * 1024 * 1024, ct);
                int size = int.Parse(m.GetProperty("uncompressed_size").ToString());
                byte[] raw = Decode(compressed, down, size);
                if (Hashes.Digest(raw) != checksum)
                    throw new InvalidDataException("官方清单校验失败。");
                parsed = Proto.Parse(raw);
                Json.Write(file, parsed);
            }
            var chunkDownload = item.GetProperty("chunk_download").Deserialize<Download>(Json.Options)!;
            if (chunkDownload.Encryption != 0 || chunkDownload.Compression is not 0 and not 1)
                throw new InvalidDataException("官方资源格式变化。");
            foreach (var e in parsed)
            {
                Proto.Validate(e);
                entries.Add(e with
                {
                    Category = category,
                    Download = chunkDownload
                });
            }
        }
        if (!found.SetEquals(wanted) || entries.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new InvalidDataException("官方清单分类缺失或路径重复。");
        return new()
        {
            Version = version,
            Build = build.GetProperty("build_id").ToString(),
            Entries = entries
        };
    }
    public void Dispose() => http.Dispose();
}
