using System.Text.Json;
using ZstdSharp;

namespace HoYoShared.Core;

public sealed record TransferProgress(long Bytes, long? Total, int Attempt, bool Retry = false);

public class Official : IDisposable
{
    const int MaxApiBytes = 8 * 1024 * 1024;
    const int MaxManifestBytes = 128 * 1024 * 1024;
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
        if (length is >= 0) return await ReadExact(input, checked((int)length.Value), token);
        using var output = new MemoryStream();
        await input.CopyToAsync(output, 64 * 1024, token);
        return output.ToArray();
    }, ct);
    private protected static (string Url, int Limit, string? Checksum) ChunkRequest(Download download, Chunk chunk)
    {
        if (!download.Supported || chunk.Size is < 0 or > Chunk.MaxSize)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        return (download.UrlPrefix.TrimEnd('/') + "/" + chunk.Id + download.UrlSuffix,
            checked((int)Math.Max(chunk.CompressedSize + 1024, 16 * 1024 * 1024)),
            chunk.CompressedMd5.Length == 0 ? null : chunk.CompressedMd5);
    }

    internal static async Task<byte[]> ReadExact(Stream input, int size, CancellationToken token, bool compressed = false)
    {
        try
        {
            using var decoder = compressed ? new DecompressionStream(input, bufferSize: Chunk.DecoderBuffer) : null;
            decoder?.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 26);
            Stream source = decoder ?? input;
            byte[] result = new byte[size];
            if (await source.ReadAtLeastAsync(result, size, false, token) != size || await source.ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("响应大小不一致。");
            return result;
        }
        catch (Exception error) when (compressed && error is (ZstdException or EndOfStreamException))
        { throw new InvalidDataException("资源解压失败。", error); }
    }

    internal virtual async Task<byte[]> DownloadChunk(Entry file, Chunk chunk, CancellationToken token)
    {
        var (url, limit, checksum) = ChunkRequest(file.Download, chunk);
        byte[] compressed = await Get(url, limit, token);
        if (checksum != null && Hashes.Digest(compressed) != checksum)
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
    static JsonElement ApiData(JsonDocument response)
    {
        var root = response.RootElement;
        if (root.GetProperty("retcode").GetInt32() != 0)
            throw new IOException("官方接口返回错误。");
        return root.GetProperty("data");
    }
    public static byte[] Decode(byte[] compressed, Download d, int expected)
    {
        if (!d.Supported || expected is < 0 or > MaxManifestBytes)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        if (d.Compression == 1)
            return DecodeCompressed(compressed, expected);
        if (compressed.Length != expected)
            throw new InvalidDataException("资源解压大小不一致。");
        return compressed;
    }
    internal static byte[] DecodeCompressed(ReadOnlySpan<byte> compressed, int expected)
    {
        if (expected is < 0 or > MaxManifestBytes)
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
        using var branches = JsonDocument.Parse(await Get($"https://{host}/hyp/hyp-connect/api/getGameBranches?launcher_id={launcher}", MaxApiBytes, ct));
        var branch = ApiData(branches).GetProperty("game_branches").EnumerateArray().Single(x => x.GetProperty("game").GetProperty("id").GetString() == client.GameId).GetProperty("main");
        string query = string.Join("&", new[] { "branch", "package_id", "password" }.Select(k => k + "=" + Uri.EscapeDataString(branch.GetProperty(k).GetString()!)));
        using var buildDoc = JsonDocument.Parse(await Get($"https://{dl}/downloader/sophon_chunk/api/getBuild?{query}", MaxApiBytes, ct));
        var build = ApiData(buildDoc);
        string version = build.GetProperty("tag").GetString()!;
        if (string.IsNullOrWhiteSpace(version) || version != branch.GetProperty("tag").GetString())
            throw new IOException("官方版本正在切换，请稍后重试。");
        var (wanted, fullOnly) = SophonCategories.Select(branch, languages, game.HasAudioPackages);
        var manifests = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in build.GetProperty("manifests").EnumerateArray())
        {
            string? field = item.GetProperty("matching_field").GetString();
            if (field != null && wanted.Contains(field) && !manifests.TryAdd(field, item))
                throw new InvalidDataException("官方资源分类重复。");
        }
        if (manifests.Count != wanted.Count)
            throw new InvalidDataException("官方清单分类缺失或路径重复。");
        var result = new Manifest { Version = version, FullOnlyCategories = fullOnly };
        async Task<(string CacheName, List<Entry> Entries)> ReadCategory(KeyValuePair<string, JsonElement> manifest)
        {
            var (category, item) = manifest;
            var m = item.GetProperty("manifest");
            string checksum = m.GetProperty("checksum").GetString()!.ToLowerInvariant();
            if (!Hashes.IsDigest(checksum))
                throw new InvalidDataException("清单校验字段无效。");
            string file = Paths.Safe(cache, $"manifest-{region}-{category}-{checksum}.json");
            int size = int.Parse(m.GetProperty("uncompressed_size").ToString());
            if (size is <= 0 or > MaxManifestBytes)
                throw new InvalidDataException("官方清单大小无效。");
            // Keep the original protobuf bytes so a cache hit can prove the official checksum.
            long encodedSize = 2L + (size + 2L) / 3 * 4; // Quoted Base64
            var raw = Json.ReadCache<byte[]>(file, encodedSize);
            bool refresh = raw == null || raw.Length != size || Hashes.Digest(raw) != checksum;
            if (refresh)
            {
                var down = item.GetProperty("manifest_download").Deserialize<Download>(Json.Options)!;
                string id = m.GetProperty("id").GetString()!;
                if (id.Contains('/') || id.Contains('\\'))
                    throw new InvalidDataException();
                byte[] compressed = await Get(down.UrlPrefix.TrimEnd('/') + "/" + id + down.UrlSuffix, MaxManifestBytes, ct);
                raw = Decode(compressed, down, size);
                if (Hashes.Digest(raw) != checksum)
                    throw new InvalidDataException("官方清单校验失败。");
            }
            var download = item.GetProperty("chunk_download").Deserialize<Download>(Json.Options);
            if (download?.Supported != true)
                throw new InvalidDataException("官方资源格式变化。");
            var parsed = ManifestParser.Parse(raw!, category, download, ct);
            if (refresh) Json.Write(file, raw);
            return (Path.GetFileName(file), parsed);
        }
        foreach (var batch in manifests.Chunk(6))
            foreach (var (cacheName, files) in await Task.WhenAll(batch.Select(ReadCategory)))
            {
                result.CachedManifests.Add(cacheName);
                result.Entries.AddRange(files);
            }
        var targets = new Dictionary<string, int>(result.Entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (index, entry) in result.Entries.Index())
            if (!targets.TryAdd(entry.Name, index))
                throw new InvalidDataException("官方清单分类缺失或路径重复。");
        if (client.NeedsChannelSdk)
        {
            using var sdkDoc = JsonDocument.Parse(await Get($"https://{host}/hyp/hyp-connect/api/getGameChannelSDKs?launcher_id={launcher}&game_ids%5B%5D={client.GameId}&channel=14&sub_channel=0", MaxApiBytes, ct));
            var candidates = ApiData(sdkDoc).GetProperty("game_channel_sdks").EnumerateArray().Where(x => x.GetProperty("game").GetProperty("id").GetString() == client.GameId).ToList();
            if (candidates is not [var info])
                throw new IOException("B服官方渠道 SDK 信息缺失，已停止更新。");
            var sdk = ReadPackage(info, info.GetProperty("channel_sdk_pkg")) with
            { PkgVersionFileName = info.GetProperty("pkg_version_file_name").GetString()! };
            result = result with { Sdk = sdk };
        }
        await ApplyPlugins(result, client, targets, ct);
        return result;
    }

    static ChannelSdk ReadPackage(JsonElement info, JsonElement pkg)
    {
        var package = new ChannelSdk
        {
            Version = info.GetProperty("version").GetString() ?? "",
            Url = pkg.GetProperty("url").GetString() ?? "",
            Md5 = pkg.GetProperty("md5").ToString().ToLowerInvariant(),
            Size = long.TryParse(pkg.GetProperty("size").ToString(), out long size) ? size : 0
        };
        if (!package.HasValidArchiveInfo || !Uri.TryCreate(package.Url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("官方组件下载信息无效。");
        ValidateUrl(uri);
        return package;
    }

    async Task ApplyPlugins(Manifest manifest, ClientInfo client, Dictionary<string, int> targets, CancellationToken ct)
    {
        string url = $"https://{client.ApiHost}/hyp/hyp-connect/api/getGamePlugins?launcher_id={client.LauncherId}&game_ids%5B%5D={client.GameId}";
        using var plugins = JsonDocument.Parse(await Get(url, MaxApiBytes, ct));
        const string error = "官方插件信息无效或文件冲突，已停止更新。";
        var releases = ApiData(plugins).GetProperty("plugin_releases");
        bool matched = false;
        foreach (var release in releases.EnumerateArray())
        {
            var game = release.GetProperty("game");
            if (game.GetProperty("id").GetString() != client.GameId) continue;
            if (game.GetProperty("biz").GetString() != client.Biz) throw new InvalidDataException(error);
            matched = true;
            foreach (var plugin in release.GetProperty("plugins").EnumerateArray())
            {
                var pkg = plugin.GetProperty("plugin_pkg");
                // Installers such as DirectX are owned by the launcher. Never run package commands.
                if (!pkg.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException(error);
                if (!command.ValueEquals("")) continue;
                string id = plugin.GetProperty("plugin_id").GetString() ?? "";
                var package = ReadPackage(plugin, pkg);
                if (id.Length is 0 or > 64 || !id.All(char.IsAsciiLetterOrDigit)
                    || !Version.TryParse(package.Version, out var version) || version.ToString() != package.Version
                    || !manifest.Plugins.TryAdd(id, package))
                    throw new InvalidDataException(error);
                using var validation = JsonDocument.Parse(pkg.GetProperty("validation").GetString()!);
                if (validation.RootElement.GetArrayLength() is 0 or > 5000) throw new InvalidDataException(error);
                foreach (var item in validation.RootElement.EnumerateArray())
                {
                    string name = item.GetProperty("path").ToString().Replace('\\', '/');
                    string md5 = item.GetProperty("md5").ToString().ToLowerInvariant();
                    if (!targets.Remove(name, out int index) || name.Equals("config.ini", StringComparison.OrdinalIgnoreCase)
                        || !Hashes.IsDigest(md5) || !long.TryParse(item.GetProperty("size").ToString(), out long size)
                        || size is <= 0 or > ChannelSdk.MaxArchiveBytes)
                        throw new InvalidDataException(error);
                    var entry = new Entry { Name = manifest.Entries[index].Name, Size = size, Md5 = md5, Category = "launcher-plugin" };
                    manifest.Entries[index] = entry;
                    package.Files.Add(entry);
                }
            }
        }
        if (!matched && releases.GetArrayLength() != 0) throw new InvalidDataException(error);
    }
    public void Dispose() => http.Dispose();
}
