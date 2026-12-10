using System.Text.Json;
using ZstdSharp;

namespace GenshinShared.Core;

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
            if (!Hashes.IsDigest(checksum))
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
                parsed = ManifestParser.Parse(raw);
                Json.Write(file, parsed);
            }
            var chunkDownload = item.GetProperty("chunk_download").Deserialize<Download>(Json.Options)!;
            if (chunkDownload.Encryption != 0 || chunkDownload.Compression is not 0 and not 1)
                throw new InvalidDataException("官方资源格式变化。");
            foreach (var e in parsed)
            {
                ManifestParser.Validate(e);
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
