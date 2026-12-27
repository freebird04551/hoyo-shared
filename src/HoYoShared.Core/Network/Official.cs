using ZstdSharp;

namespace HoYoShared.Core;

public sealed record TransferProgress(long Bytes, long? Total, int Attempt, bool Retry = false)
{
    internal long Received { get; init; }
    internal Chunk? Block { get; init; }
}

public class Official : IDisposable
{
    const int MaxApiBytes = 8 * 1024 * 1024;
    const int MaxManifestBytes = 128 * 1024 * 1024;
    static readonly string[] DownloadDomains = ["mihoyo.com", "hoyoverse.com", "yuanshen.com", "bhsr.com", "starrails.com", "juequling.com", "zenlesszonezero.com", "bh3.com", "honkaiimpact3.com", "hygxbgd.com"];
    readonly HttpClient http;
    readonly object manifestWrite = new();
    internal sealed class MetadataBatch
    {
        public readonly ConcurrentDictionary<string, Lazy<Task<JsonElement>>> Branches = new();
        public readonly ConcurrentDictionary<(string File, int Size), List<Entry>> Parsed = new();
    }
    internal MetadataBatch? ManifestBatch { get; set; }
    internal Func<string, long> CacheFreeSpace { get; init; } = Preflight.AvailableSpace;
    const int CategoryLimit = 6;
    readonly IoBudget categories = new(CategoryLimit);
    readonly ChunkRequests<(string File, int Size), List<Entry>> manifestReads = new();
    readonly GameDefinition game;
    public Action<TransferProgress>? Progress { get; set; }
    internal TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(60);
    internal Func<int, TimeSpan> RetryDelay { get; init; } = attempt => TimeSpan.FromSeconds(attempt + 1);
    public Official(GameDefinition game) : this(game, null) { }
    internal Official(GameDefinition game, HttpMessageHandler? handler)
    {
        http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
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
        return (download.Url(chunk.Id),
            checked((int)Math.Max(chunk.CompressedSize + 1024, 16 * 1024 * 1024)),
            chunk.CompressedMd5.Length == 0 ? null : chunk.CompressedMd5);
    }

    internal static DecompressionStream Decoder(Stream input)
    {
        var decoder = new DecompressionStream(input, bufferSize: Chunk.DecoderBuffer, checkEndOfStream: true);
        decoder.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 26);
        return decoder;
    }

    internal static async Task<byte[]> ReadExact(Stream input, int size, CancellationToken token, bool compressed = false)
    {
        try
        {
            using var decoder = compressed ? Decoder(input) : null;
            Stream source = decoder ?? input;
            byte[] result = new byte[size];
            if (await source.ReadAtLeastAsync(result, size, false, token) != size || await source.ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("响应大小不一致。");
            return result;
        }
        catch (Exception error) when (compressed && error is (ZstdException or EndOfStreamException))
        { throw new InvalidDataException("资源解压失败。", error); }
    }

    internal virtual Task DownloadPackage(ChannelSdk package, FileStream output, CancellationToken token) =>
        Transfer(package.Url, checked((int)package.Size), async (input, _, ct) =>
        {
            output.SetLength(0);
            await input.CopyToAsync(output, 64 * 1024, ct);
            if (output.Position != package.Size) throw new InvalidDataException("官方组件下载不完整，请重试。");
            return true;
        }, token, package.Md5);

    internal virtual async Task<byte[]> DownloadChunk(Entry file, Chunk chunk, CancellationToken token, TaskReadPlan? fallback = null)
    {
        var (url, limit, checksum) = ChunkRequest(file.Download, chunk);
        byte[] compressed = await Get(url, limit, token);
        if (checksum != null && Hashes.Digest(compressed) != checksum)
            throw new InvalidDataException("下载资源块校验失败。");
        return Decode(compressed, file.Download, chunk.Size);
    }
    internal virtual async Task StreamChunk(Entry file, Chunk chunk, ChunkWriter write, IoScheduler io, CancellationToken token, TaskReadPlan? fallback = null)
    {
        byte[] data = await DownloadChunk(file, chunk, token);
        await write(0, chunk.Verify(data, "资源块校验失败。"), token);
    }
    internal static bool CanRetry(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is HttpRequestException or TaskCanceledException or TimeoutException;
    internal static bool NodeFailure(Exception error) =>
        error is not HttpRequestException { StatusCode: { } status } || (int)status is 408 or 429 or >= 500;

    protected Task<T> Transfer<T>(string url, int limit, Func<Stream, long?, CancellationToken, Task<T>> consume,
        CancellationToken ct, string? checksum = null) => Transfer(url, limit, consume, ct, 0, checksum);

    private protected async Task<T> Transfer<T>(string url, int limit, Func<Stream, long?, CancellationToken, Task<T>> consume,
        CancellationToken ct, int start, string? checksum = null, Chunk? block = null, Func<int>? retryStart = null, TaskReadPlan? fallback = null, Action? rejectRange = null)
    {
        InvalidDataException InvalidRange(string message) { rejectRange?.Invoke(); return new(message); }
        for (int attempt = 0; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            try
            {
                var uri = new Uri(url);
                for (int redirect = 0; redirect < 6; redirect++)
                {
                    ValidateUrl(uri);
                    Progress?.Invoke(new(0, null, attempt + 1));
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    if (start > 0) request.Headers.Range = new(start, limit - 1);
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    if ((int)response.StatusCode is >= 300 and < 400)
                    {
                        uri = new Uri(uri, response.Headers.Location ?? throw new IOException("重定向缺少地址。"));
                        continue;
                    }
                    if (start > 0 && (int)response.StatusCode == 416)
                        throw InvalidRange("资源节点不支持指定的续传范围。");
                    if ((int)response.StatusCode is 429 or 503 && response.Headers.RetryAfter is { } wait)
                        retryAfter = wait.Delta ?? (wait.Date - DateTimeOffset.UtcNow);
                    response.EnsureSuccessStatusCode();
                    bool partial = start > 0 && response.StatusCode != System.Net.HttpStatusCode.OK;
                    if (start > 0 && !partial) rejectRange?.Invoke();
                    if (partial)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent || range?.Unit != "bytes"
                            || range.From != start || range.To != limit - 1 || range.Length != limit)
                            throw InvalidRange("资源节点未返回指定的续传范围。");
                    }
                    long? length = response.Content.Headers.ContentLength;
                    int maximum = partial ? limit - start : limit;
                    if (length > maximum)
                        throw new InvalidDataException("响应超出大小限制。");
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var input = new DownloadStream(stream, maximum, ReadTimeout, (read, count) =>
                        Progress?.Invoke(new(partial ? start + read : read, start > 0 ? limit : length, attempt + 1)
                            { Received = count, Block = block }), checksum != null, ct);
                    T result = await consume(input, start > 0 && !partial ? limit : length, ct);
                    await input.Drain(ct);
                    ct.ThrowIfCancellationRequested();
                    if (checksum != null && input.Digest() != checksum)
                        throw new InvalidDataException("下载资源块校验失败。");
                    return result;
                }
                throw new IOException("重定向次数过多。");
            }
            // Permanent errors can still fall back to another official source.
            catch (Exception e) when (attempt < 3 && CanRetry(e, ct) && NodeFailure(e))
            {
                // Back off this node on explicit throttling or repeated transient failures.
                if ((attempt > 0 || retryAfter > TimeSpan.Zero) && block != null && fallback?.Alternate(block) != null)
                {
                    if (retryAfter.HasValue) e.Data["RetryAfter"] = retryAfter.Value;
                    throw;
                }
                if (retryAfter > TimeSpan.FromMinutes(1)) throw;
                if (retryStart != null) start = retryStart();
                Progress?.Invoke(new(start, start > 0 ? limit : null, attempt + 2, true) { Block = block });
                var delay = RetryDelay(attempt);
                await Task.Delay(retryAfter > delay ? retryAfter.Value : delay, ct);
            }
        }
    }
    async Task<JsonElement> ApiData(string url, CancellationToken ct)
    {
        var root = JsonElement.Parse(await Get(url, MaxApiBytes, ct));
        if (root.GetProperty("retcode").GetInt32() != 0)
            throw new IOException("官方接口返回错误。");
        return root.GetProperty("data");
    }
    public static byte[] Decode(byte[] compressed, Download d, int expected)
    {
        if (!d.Supported || expected is < 0 or > MaxManifestBytes)
            throw new InvalidDataException("官方资源格式变化，已停止。");
        if (d.Compression == 1) return DecodeCompressed(compressed, expected);
        return compressed.Length == expected ? compressed : throw new InvalidDataException("资源解压大小不一致。");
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
    // Preserve source order, cancel sibling reads on failure and drain them before releasing the batch.
    internal static async Task<TResult[]> ReadBatch<T, TResult>(T[] items, int limit,
        Func<T, CancellationToken, Task<TResult>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (items.Length == 1) return [await read(items[0], token)];
        var results = new TResult[items.Length];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        int next = -1;
        async Task Worker(int _)
        {
            try
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < items.Length)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    results[i] = await read(items[i], stop.Token);
                }
            }
            catch { stop.Cancel(); throw; }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(limit, items.Length)).Select(Worker));
        return results;
    }

    public virtual async Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var client = game.Client(region);
        string api = $"https://{client.ApiHost}/hyp/hyp-connect/api";
        bool ForClient(JsonElement item) => item.GetProperty("game").GetProperty("id").ValueEquals(client.GameId);
        var batch = ManifestBatch;
        string url = $"{api}/getGameBranches?launcher_id={client.LauncherId}";
        var branches = await (batch == null ? ApiData(url, ct)
            : batch.Branches.GetOrAdd(url, key => new(() => ApiData(key, ct))).Value);
        ct.ThrowIfCancellationRequested();
        var branch = branches.GetProperty("game_branches").EnumerateArray().Single(ForClient).GetProperty("main");
        string query = string.Join("&", new[] { "branch", "package_id", "password" }.Select(k => k + "=" + Uri.EscapeDataString(branch.GetProperty(k).GetString()!)));
        var build = await ApiData($"https://{client.DownloaderHost}/downloader/sophon_chunk/api/getBuild?{query}", ct);
        string version = build.GetProperty("tag").GetString()!;
        if (string.IsNullOrWhiteSpace(version) || version != branch.GetProperty("tag").GetString())
            throw new IOException("官方版本正在切换，请稍后重试。");
        var (wanted, fullOnly) = SophonCategories.Select(branch, languages, game.HasAudioPackages);
        Dictionary<string, JsonElement> manifests = [];
        foreach (var item in build.GetProperty("manifests").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            string? field = item.GetProperty("matching_field").GetString();
            if (field != null && wanted.Contains(field) && !manifests.TryAdd(field, item))
                throw new InvalidDataException("官方资源分类重复。");
        }
        if (manifests.Count != wanted.Count)
            throw new InvalidDataException("官方清单分类缺失或路径重复。");
        async Task<(string CacheName, List<Entry> Entries, string Category, Download? Override)> ReadCategory(
            KeyValuePair<string, JsonElement> manifest, CancellationToken ct)
        {
            using var slot = await categories.Acquire(1, ct);
            var (category, item) = manifest;
            var m = item.GetProperty("manifest");
            string checksum = m.GetProperty("checksum").GetString()!.ToLowerInvariant();
            if (!Hashes.IsDigest(checksum))
                throw new InvalidDataException("清单校验字段无效。");
            string file = Paths.Safe(cache, $"manifest-{checksum}.bin");
            int size = int.Parse(m.GetProperty("uncompressed_size").ToString());
            if (size is <= 0 or > MaxManifestBytes)
                throw new InvalidDataException("官方清单大小无效。");
            var download = item.GetProperty("chunk_download").Deserialize<Download>(Json.Options);
            if (download?.Supported != true)
                throw new InvalidDataException("官方资源格式变化。");

            // Parse a shared response once. Each channel owns its list and download rules.
            bool producer = false;
            async Task<List<Entry>> Parse(CancellationToken token)
            {
                if (batch != null && batch.Parsed.TryGetValue((file, size), out var parsed)) return parsed;
                producer = true;
                byte[]? raw;
                using (var input = Json.OpenExisting(file))
                    raw = input?.Length == size ? await ReadExact(input, size, token) : null;
                if (raw == null || Hashes.Digest(raw) != checksum)
                {
                    var down = item.GetProperty("manifest_download").Deserialize<Download>(Json.Options)!;
                    string id = m.GetProperty("id").GetString()!;
                    if (id.AsSpan().ContainsAny('/', '\\')) throw new InvalidDataException();
                    var bytes = await Get(down.Url(id), MaxManifestBytes, token);
                    raw = Decode(bytes, down, size);
                    if (Hashes.Digest(raw) != checksum) throw new InvalidDataException("官方清单校验失败。");
                    // Only the verified download cache is optional. Serialize the space check with its write.
                    try
                    {
                        lock (manifestWrite)
                            if (CacheFreeSpace(cache) - Preflight.Allocated(size, Native.AllocationUnit(cache)) >= Preflight.ManifestPlanningThreshold)
                                Json.WriteAtomic(file, open => open().Write(raw), false, token);
                    }
                    catch (IOException e) when ((uint)e.HResult is 0x80070070 or 0x80070027) { token.ThrowIfCancellationRequested(); }
                }
                var entries = ManifestParser.Parse(raw, category, download, token);
                batch?.Parsed.TryAdd((file, size), entries);
                return entries;
            }
            List<Entry> entries;
            try { entries = await manifestReads.Get((file, size), Parse, ct); }
            catch (Exception e) when (!producer && CanRetry(e, ct)) { entries = await Parse(ct); }
            return (Path.GetFileName(file), entries, category, producer ? null : download);
        }
        var parts = await ReadBatch(manifests.ToArray(), CategoryLimit, ReadCategory, ct);
        int count = parts.Sum(part => part.Entries.Count);
        var result = new Manifest { Version = version, FullOnlyCategories = fullOnly, Entries = new(count) };
        var targets = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);
        foreach (var (cacheName, files, category, rules) in parts)
        {
            result.CachedManifests.Add(cacheName);
            foreach (var entry in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!targets.TryAdd(entry.Name, result.Entries.Count))
                    throw new InvalidDataException("官方清单分类缺失或路径重复。");
                // Copy directly into the final list. Only immutable chunks are shared across channels.
                result.Entries.Add(rules == null ? entry :
                    entry with { Category = category, Download = rules, Chunks = [.. entry.Chunks] });
            }
        }
        string gameQuery = $"launcher_id={client.LauncherId}&game_ids%5B%5D={client.GameId}";
        if (client.NeedsChannelSdk)
        {
            var sdkData = await ApiData($"{api}/getGameChannelSDKs?{gameQuery}&channel=14&sub_channel=0", ct);
            if (sdkData.GetProperty("game_channel_sdks").EnumerateArray().Where(ForClient).ToArray() is not [var info])
                throw new IOException("B服官方渠道 SDK 信息缺失，已停止更新。");
            var sdk = ReadPackage(info, info.GetProperty("channel_sdk_pkg")) with
            { PkgVersionFileName = info.GetProperty("pkg_version_file_name").GetString()! };
            result = result with { Sdk = sdk };
        }
        var plugins = await ApiData($"{api}/getGamePlugins?{gameQuery}", ct);
        ApplyPlugins(result, client, targets, plugins.GetProperty("plugin_releases"), ct);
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

    static void ApplyPlugins(Manifest manifest, ClientInfo client, Dictionary<string, int> targets, JsonElement releases, CancellationToken ct)
    {
        const string error = "官方插件信息无效或文件冲突，已停止更新。";
        bool matched = false;
        foreach (var release in releases.EnumerateArray())
        {
            var game = release.GetProperty("game");
            if (!game.GetProperty("id").ValueEquals(client.GameId)) continue;
            if (!game.GetProperty("biz").ValueEquals(client.Biz)) throw new InvalidDataException(error);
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
                var validation = JsonElement.Parse(pkg.GetProperty("validation").GetString()!);
                if (validation.GetArrayLength() is 0 or > 5000) throw new InvalidDataException(error);
                foreach (var item in validation.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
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
