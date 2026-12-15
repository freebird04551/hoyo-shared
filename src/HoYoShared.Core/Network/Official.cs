using System.Text.Json;
using ZstdSharp;

namespace HoYoShared.Core;

public sealed record TransferProgress(long Bytes, long? Total, int Attempt, bool Retry = false);

public class Official : IDisposable
{
    static readonly string[] DownloadDomains = ["mihoyo.com", "hoyoverse.com", "yuanshen.com", "bhsr.com", "starrails.com", "juequling.com", "zenlesszonezero.com", "bh3.com", "honkaiimpact3.com", "hygxbgd.com"];
    readonly HttpClient http;
    readonly GameDefinition game;
    public Action<TransferProgress>? Progress { get; set; }
    internal TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(60);
    internal Func<int, TimeSpan> RetryDelay { get; init; } = attempt => TimeSpan.FromSeconds(attempt + 1);
    public Official(GameDefinition game) : this(game, new HttpClientHandler { AllowAutoRedirect = false }) { }
    internal Official(GameDefinition game, HttpMessageHandler handler)
    {
        http = new(handler) { Timeout = TimeSpan.FromSeconds(60) };
        this.game = game;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"HoYoShared/{typeof(Official).Assembly.GetName().Version!.ToString(3)}");
    }
    public static void ValidateUrl(Uri uri)
    {
        if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || !DownloadDomains.Any(x => uri.Host.Equals(x, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + x, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("拒绝非官方 HTTPS 下载地址：" + uri.Host);
    }
    public virtual Task<byte[]> Get(string url, int limit, CancellationToken ct) => Transfer(url, limit, async (input, length, token) =>
    {
        if (length is >= 0)
        {
            byte[] result = new byte[checked((int)length.Value)];
            if (await input.ReadAtLeastAsync(result, result.Length, throwOnEndOfStream: false, cancellationToken: token) != result.Length)
                throw new InvalidDataException("下载响应不完整。");
            byte[] tail = new byte[1];
            if (await input.ReadAsync(tail, token) != 0)
                throw new InvalidDataException("下载响应大小不一致。");
            return result;
        }
        using var output = new MemoryStream();
        await input.CopyToAsync(output, 64 * 1024, token);
        return output.ToArray();
    }, ct);
    private protected static (string Url, int Limit) ChunkRequest(Download download, Chunk chunk) =>
        (download.UrlPrefix.TrimEnd('/') + "/" + chunk.Id + download.UrlSuffix,
            checked((int)Math.Max(chunk.CompressedSize + 1024, 16 * 1024 * 1024)));

    internal virtual async Task<byte[]> DownloadChunk(Entry file, Chunk chunk, CancellationToken token)
    {
        var (url, limit) = ChunkRequest(file.Download, chunk);
        byte[] compressed = await Get(url, limit, token);
        if (chunk.CompressedMd5.Length > 0 && Hashes.Digest(compressed) != chunk.CompressedMd5)
            throw new InvalidDataException("下载资源块校验失败。");
        return Decode(compressed, file.Download, chunk.Size);
    }
    internal virtual async Task StreamChunk(Entry file, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
    {
        byte[] data = await DownloadChunk(file, chunk, token);
        if (data.Length != chunk.Size || Hashes.Digest(data) != chunk.Md5)
            throw new InvalidDataException("资源块校验失败。");
        await write(0, data, token);
    }
    protected async Task<T> Transfer<T>(string url, int limit, Func<Stream, long?, CancellationToken, Task<T>> consume, CancellationToken ct, string? checksum = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var uri = new Uri(url);
                for (int redirect = 0; redirect < 6; redirect++)
                {
                    ValidateUrl(uri);
                    Progress?.Invoke(new(0, null, attempt + 1));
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
                    using var input = new DownloadStream(stream, limit, ReadTimeout,
                        read => Progress?.Invoke(new(read, response.Content.Headers.ContentLength, attempt + 1)), checksum != null, ct);
                    T result = await consume(input, response.Content.Headers.ContentLength, ct);
                    await input.Drain(ct);
                    ct.ThrowIfCancellationRequested();
                    if (checksum != null && input.Digest() != checksum)
                        throw new InvalidDataException("下载资源块校验失败。");
                    return result;
                }
                throw new IOException("重定向次数过多。");
            }
            catch (Exception e) when (attempt < 3 && !ct.IsCancellationRequested && (e is HttpRequestException or TaskCanceledException or TimeoutException))
            {
                Progress?.Invoke(new(0, null, attempt + 2, true));
                await Task.Delay(RetryDelay(attempt), ct);
            }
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
        if (d.Compression == 1)
            return DecodeCompressed(compressed, expected);
        if (compressed.Length != expected)
            throw new InvalidDataException("资源解压大小不一致。");
        return compressed;
    }
    internal static byte[] DecodeCompressed(ReadOnlySpan<byte> compressed, int expected)
    {
        if (expected < 0 || expected > 128 * 1024 * 1024)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        using var z = new Decompressor();
        byte[] data = new byte[expected];
        try
        {
            if (z.Unwrap(compressed, data) != expected)
                throw new InvalidDataException("资源解压大小不一致。");
        }
        catch (ZstdException error) { throw new InvalidDataException("资源解压失败或超出官方声明大小。", error); }
        return data;
    }
    public virtual async Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken ct)
    {
        var client = game.Client(region);
        string host = client.ApiHost, launcher = client.LauncherId, dl = client.DownloaderHost;
        using var branches = await Api($"https://{host}/hyp/hyp-connect/api/getGameBranches?launcher_id={launcher}", ct);
        var branch = branches.RootElement.GetProperty("data").GetProperty("game_branches").EnumerateArray().Single(x => x.GetProperty("game").GetProperty("id").GetString() == client.GameId).GetProperty("main");
        string query = string.Join("&", new[] { "branch", "package_id", "password" }.Select(k => k + "=" + Uri.EscapeDataString(branch.GetProperty(k).GetString()!)));
        using var buildDoc = await Api($"https://{dl}/downloader/sophon_chunk/api/getBuild?{query}", ct);
        var build = buildDoc.RootElement.GetProperty("data");
        string version = build.GetProperty("tag").GetString()!;
        if (string.IsNullOrWhiteSpace(version) || version != branch.GetProperty("tag").GetString())
            throw new IOException("官方版本正在切换，请稍后重试。");
        List<Entry> entries = [];
        var wanted = SophonCategories.Select(branch, languages, game.HasAudioPackages);
        var manifests = build.GetProperty("manifests").EnumerateArray().Where(item => wanted.Contains(item.GetProperty("matching_field").GetString()!)).ToArray();
        if (manifests.Select(x => x.GetProperty("matching_field").GetString()).Distinct().Count() != manifests.Length)
            throw new InvalidDataException("官方资源分类重复。");
        var cachedManifests = new List<string>(manifests.Length);
        async Task<(string CacheName, List<Entry> Entries)> ReadCategory(JsonElement item)
        {
            string category = item.GetProperty("matching_field").GetString()!;
            var m = item.GetProperty("manifest");
            string checksum = m.GetProperty("checksum").GetString()!.ToLowerInvariant();
            if (!Hashes.IsDigest(checksum))
                throw new InvalidDataException("清单校验字段无效。");
            string file = Paths.Safe(cache, $"manifest-{region}-{category}-{checksum}.json");
            int size = int.Parse(m.GetProperty("uncompressed_size").ToString());
            if (size <= 0 || size > 128 * 1024 * 1024)
                throw new InvalidDataException("官方清单大小无效。");
            // Keep the original protobuf bytes so a cache hit can prove the official checksum.
            byte[]? raw = null;
            if (File.Exists(file) && new FileInfo(file).Length == 2L + (size + 2L) / 3 * 4)
            {
                try
                {
                    using var input = File.OpenRead(file);
                    raw = JsonSerializer.Deserialize<byte[]>(input, Json.Options);
                }
                catch (JsonException) { /* Re-fetch a damaged cache. */ }
            }
            bool refresh = raw == null || raw.Length != size || Hashes.Digest(raw) != checksum;
            if (refresh)
            {
                var down = item.GetProperty("manifest_download").Deserialize<Download>(Json.Options)!;
                string id = m.GetProperty("id").GetString()!;
                if (id.Contains('/') || id.Contains('\\'))
                    throw new InvalidDataException();
                byte[] compressed = await Get(down.UrlPrefix.TrimEnd('/') + "/" + id + down.UrlSuffix, 128 * 1024 * 1024, ct);
                raw = Decode(compressed, down, size);
                if (Hashes.Digest(raw) != checksum)
                    throw new InvalidDataException("官方清单校验失败。");
            }
            var parsed = ManifestParser.Parse(raw!);
            if (refresh) Json.Write(file, raw);
            var chunkDownload = item.GetProperty("chunk_download").Deserialize<Download>(Json.Options)!;
            if (chunkDownload.Encryption != 0 || chunkDownload.Compression is not 0 and not 1)
                throw new InvalidDataException("官方资源格式变化。");
            return (Path.GetFileName(file), parsed.ConvertAll(entry =>
            {
                ct.ThrowIfCancellationRequested();
                return entry with { Category = category, Download = chunkDownload };
            }));
        }
        foreach (var batch in manifests.Chunk(6))
            foreach (var (cacheName, files) in await Task.WhenAll(batch.Select(ReadCategory)))
            {
                cachedManifests.Add(cacheName);
                entries.AddRange(files);
            }
        if (!wanted.SetEquals(manifests.Select(item => item.GetProperty("matching_field").GetString()!)) ||
            entries.Select(x => x.Name.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new InvalidDataException("官方清单分类缺失或路径重复。");
        ChannelSdk? sdk = null;
        if (client.NeedsChannelSdk)
        {
            using var sdkDoc = await Api($"https://{host}/hyp/hyp-connect/api/getGameChannelSDKs?launcher_id={launcher}&game_ids%5B%5D={client.GameId}&channel=14&sub_channel=0", ct);
            var candidates = sdkDoc.RootElement.GetProperty("data").GetProperty("game_channel_sdks").EnumerateArray().Where(x => x.GetProperty("game").GetProperty("id").GetString() == client.GameId).ToList();
            if (candidates.Count != 1)
                throw new IOException("B服官方渠道 SDK 信息缺失，已停止更新。");
            var info = candidates[0];
            var pkg = info.GetProperty("channel_sdk_pkg");
            sdk = new() { Version = info.GetProperty("version").GetString()!, Url = pkg.GetProperty("url").GetString()!, Md5 = pkg.GetProperty("md5").GetString()!.ToLowerInvariant(), Size = long.Parse(pkg.GetProperty("size").ToString()), PkgVersionFileName = info.GetProperty("pkg_version_file_name").GetString()! };
            ValidateUrl(new Uri(sdk.Url));
            if (!Hashes.IsDigest(sdk.Md5) || sdk.Size <= 0 || sdk.Size > ChannelSdk.MaxArchiveBytes)
                throw new InvalidDataException("B服 SDK 校验信息无效。");
        }
        return new()
        {
            Version = version,
            Entries = entries,
            CachedManifests = cachedManifests,
            FullOnlyCategories = branch.GetProperty("categories").EnumerateArray().Where(x => !x.GetProperty("scenarios").EnumerateArray().Any(s => s.GetString() == "CATEGORY_SCENARIO_BASE")).Select(x => x.GetProperty("matching_field").GetString()!).ToList(),
            Sdk = sdk
        };
    }
    public void Dispose() => http.Dispose();
}
