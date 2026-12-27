using System.IO.Compression;

namespace HoYoShared.Core;

public sealed record SdkCacheMarker(string Tool, ChannelSdk Package, string GameId);

public sealed class SdkPackageCache(Official official, string cacheDirectory, GameDefinition game)
{
    internal const string MarkerFile = ".hoyo-sdk-cache.json", ToolName = "HoYoSharedSdk";
    internal Func<long> FreeSpace { get; init; } = () => Preflight.AvailableSpace(cacheDirectory);
    string Root => Paths.Safe(cacheDirectory, WorkspaceLayout.SdkFolder);
    public string FilePath(ChannelSdk sdk, Entry file) => Paths.Safe(cacheDirectory, $"{WorkspaceLayout.SdkFolder}/{sdk.Md5}/{file.Name}");

    public Task<Manifest> Resolve(Manifest manifest, Action<string> report, CancellationToken token) =>
        Resolve(manifest, report, token, null);

    internal async Task<Manifest> Resolve(Manifest manifest, Action<string> report, CancellationToken token, Hashes? hashes, Func<long, long>? reclaim = null)
    {
        if (manifest.Sdk is not { } sdk)
            return manifest;
        if (manifest.Plugins.Values.SelectMany(p => p.Files).Any(f => Allowed(sdk, f.Name)))
            throw new InvalidDataException("插件与渠道登录组件路径冲突。");
        return manifest with { Sdk = await ResolvePackage(sdk, report, token, hashes: hashes, reclaim: reclaim) };
    }

    internal async Task<ChannelSdk> ResolvePackage(ChannelSdk sdk, Action<string> report, CancellationToken token, bool plugin = false, Hashes? hashes = null, Func<long, long>? reclaim = null)
    {
        var expected = plugin ? sdk.Files.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase) : null;
        string label = plugin ? "官方插件" : " B服登录组件";
        var progress = new StageProgress(report);
        progress.ReportNow($"校验{label}缓存…");
        if (!sdk.HasValidArchiveInfo)
            throw new InvalidDataException("登录组件的下载信息无效。");
        string directory = Paths.Safe(Root, sdk.Md5);
        string? directoryId = Native.DirectoryId(directory);
        string marker = Paths.Safe(directory, MarkerFile);
        string archive = Paths.Safe(Root, sdk.Md5 + ".zip");
        Native.FileStamp? archiveStamp = null;
        bool ValidArchive() => (archiveStamp = Native.TryStamp(archive, confirmPath: true))?.Length == sdk.Size &&
            Hashes.Digest(archive, token, read => progress.Bytes($"校验{label}压缩包", read, sdk.Size)) == sdk.Md5;
        void RetireArchive()
        {
            try
            {
                if (archiveStamp != null || File.Exists(archive) && ValidArchive())
                    Native.TryDeletePrivate(archive, archiveStamp!);
            }
            catch (Exception e) when (Paths.IsFileError(e)) { /* Retry busy files on the next update. */ }
        }
        var markerStamp = Native.TryStamp(marker, confirmPath: true);
        var saved = Json.ReadCache<SdkCacheMarker>(marker);
        bool owned = saved is { Tool: ToolName } && saved.GameId == game.Id
            && (saved.Package == null || saved.Package.Md5 == sdk.Md5);
        if (owned && saved!.Package is { Files: { Count: > 0 and <= 5000 } } package
            && package.Version == sdk.Version && package.Size == sdk.Size
            && ValidPackage(directory, sdk, package.Files, progress, token, expected, hashes))
        {
            RetireArchive();
            return sdk with { Files = package.Files };
        }
        void ConfirmDestination()
        {
            if (Native.DirectoryId(directory) != directoryId || Native.TryStamp(marker, confirmPath: true) != markerStamp
                || !owned && directoryId != null && Directory.EnumerateFileSystemEntries(directory).Any())
                throw new IOException("登录组件缓存已变化或包含无法识别的文件，已停止操作。");
        }
        ConfirmDestination();
        report(plugin ? "准备官方插件…" : "准备 B服官方登录组件…");
        Directory.CreateDirectory(Root);
        bool download = !ValidArchive();
        long unit = Native.AllocationUnit(Root);
        long Allocated(long size) => Preflight.Allocated(size, unit);
        if (download) Preflight.CheckSpace(FreeSpace(),
            checked(Allocated(sdk.Size) + (expected?.Values.Sum(f => Allocated(f.Size)) ?? 0)), reclaim: reclaim);
        string stage = Paths.Safe(Root, Native.TemporaryName(sdk.Md5, ".part"));
        Directory.CreateDirectory(stage);
        string stageId = Native.DirectoryId(stage) ?? throw new IOException("登录组件暂存目录已丢失。");
        string ledger = Path.Combine(stage, StageMarker);
        try
        {
            ChannelSdk resolved;
            string ledgerId;
            using (Native.HoldDirectory(stage, stageId))
            using (var log = new FileStream(ledger, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(log) { AutoFlush = true })
            {
                ledgerId = Native.ConfirmPrivateFile(log.SafeFileHandle, ledger);
                writer.WriteLine($"{ToolName}|{game.Id}|{stageId}|{ledgerId}");
                string Track(FileStream output)
                {
                    string id = Native.ConfirmPrivateFile(output.SafeFileHandle, output.Name);
                    writer.WriteLine($"{id}|{Path.GetRelativePath(stage, output.Name)}");
                    return id;
                }
                if (download)
                {
                    string part = Path.Combine(stage, "download.zip");
                    string id;
                    await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                    {
                        id = Track(output);
                        await official.DownloadPackage(sdk, output, token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (Native.TryStamp(archive, confirmPath: true) != archiveStamp)
                        throw new IOException("登录组件压缩包已被替换。");
                    Native.MovePrivateFile(part, archive, id, archiveStamp != null);
                    archiveStamp = Native.TryStamp(archive, confirmPath: true);
                    if (archiveStamp?.Id != id) throw new IOException("登录组件压缩包已被替换。");
                }
                var files = new List<Entry>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var inputZip = File.OpenRead(archive);
                if (Native.Stamp(inputZip.SafeFileHandle) != archiveStamp) throw new IOException("登录组件压缩包已被替换。");
                using var zip = new ZipArchive(inputZip, ZipArchiveMode.Read);
                if (zip.Entries.Count > 5000 || zip.Entries.Any(e => e.Length is < 0 or > ChannelSdk.MaxArchiveBytes))
                    throw new InvalidDataException("登录组件压缩包的文件数量异常。");
                if (zip.Entries.Sum(e => e.Length) > 512L << 20) throw new InvalidDataException("登录组件压缩包内容异常。");
                Preflight.CheckSpace(FreeSpace(), zip.Entries.Sum(e => Allocated(e.Length)), reclaim: reclaim);
                byte[] buffer = new byte[64 * 1024];
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                foreach (var item in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string name = item.FullName.Replace('\\', '/');
                    progress.ReportNow($"解压{label} {files.Count + 1}/{zip.Entries.Count}：{name}");
                    if (((item.ExternalAttributes >> 16) & 0xf000) == 0xa000 || (item.ExternalAttributes & 0x400) != 0)
                        throw new InvalidDataException("登录组件压缩包含不支持的文件，已停止处理。");
                    if (name.EndsWith('/'))
                    { _ = Paths.Safe(stage, name.TrimEnd('/')); continue; }
                    string path = Paths.Safe(stage, name);
                    if (expected != null ? expected.GetValueOrDefault(name)?.Size != item.Length : !Allowed(sdk, name))
                        throw new InvalidDataException("登录组件压缩包内容异常，已停止处理。");
                    if (!names.Add(name))
                        throw new InvalidDataException("登录组件压缩包内容异常。");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using (var input = item.Open())
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        Track(output);
                        long written = 0;
                        int count;
                        while ((count = await input.ReadAsync(buffer, token)) > 0)
                        {
                            if ((written += count) > item.Length)
                                throw new InvalidDataException("登录组件文件大小异常。");
                            await output.WriteAsync(buffer.AsMemory(0, count), token);
                            digest.AppendData(buffer, 0, count);
                            progress.Bytes($"解压{label} {name}", written, item.Length);
                        }
                        if (written != item.Length || output.Length != item.Length)
                            throw new InvalidDataException("登录组件解压不完整。");
                    }
                    files.Add(new() { Name = name, Size = item.Length, Md5 = Hashes.Finish(digest), Category = plugin ? "launcher-plugin" : "channel-sdk" });
                }
                if (!ValidPackage(stage, sdk, files, null, token, expected))
                    throw new InvalidDataException("官方组件文件不完整或校验失败。");
                resolved = sdk with { Files = files };
                using (var output = new FileStream(Path.Combine(stage, MarkerFile), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Track(output);
                    JsonSerializer.Serialize(output, new SdkCacheMarker(ToolName, resolved, game.Id), Json.Options);
                }
                token.ThrowIfCancellationRequested();
                progress.ReportNow(plugin ? "正在保存已校验的官方插件…" : "正在保存已校验的登录组件，请稍候…");
                token.ThrowIfCancellationRequested();
                ConfirmDestination();
                if (directoryId != null)
                    Paths.DeleteTree(directory, Root, token, null, directoryId, ConfirmDestination);
            }
            Native.DeleteName(ledger, ledgerId);
            Native.MoveDirectory(stage, directory, stageId);
            RetireArchive();
            return resolved;
        }
        finally { if (Native.DirectoryId(stage) == stageId) ClearStage(Root, stage, game.Id, default, _ => { }); }
    }

    const string StageMarker = ".hoyo-stage";
    internal static long ClearInterrupted(Workspace settings, CancellationToken token, Action<string> report, Action? onRemoved = null)
    {
        string root = Paths.Safe(settings.CacheDir, WorkspaceLayout.SdkFolder);
        if (!Directory.Exists(root)) return 0;
        long removed = 0;
        foreach (string path in Directory.EnumerateDirectories(root, "*.part"))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length == 65 && name[32] == '.' && Hashes.IsDigest(name[..32]) && Guid.TryParseExact(name.AsSpan(33), "N", out _))
                removed += ClearStage(root, path, settings.GameId, token, report, onRemoved);
        }
        return removed;
    }

    static long ClearStage(string root, string path, string gameId, CancellationToken token, Action<string> report, Action? onRemoved = null)
    {
        try
        {
            string stage = Paths.Safe(root, Path.GetFileName(path));
            string ledger = Paths.Safe(stage, StageMarker);
            if (Native.DirectoryId(stage) is not { } id || Native.TryStamp(ledger, true) is not { Length: <= 8388608 } stamp) return 0;
            string[] lines = File.ReadLines(ledger).Take(5004).ToArray();
            if (lines.Length is 0 or > 5003 || lines[0] != $"{ToolName}|{gameId}|{id}|{stamp.Id}") return 0;
            lines[0] = $"{stamp.Id}|{StageMarker}";
            var files = lines.ToHashSet();
            long removed = Paths.DeleteTree(stage, root, token, report, id,
                () => { if (Native.TryStamp(ledger, true) != stamp) throw new IOException("暂存记录已变化。"); },
                (ledger, (file, fileId) => files.Contains($"{fileId}|{Path.GetRelativePath(stage, file)}")
                    && Native.TryStat(file, true)?.Links == 1 && !Native.HasStreams(file)));
            onRemoved?.Invoke();
            return removed;
        }
        catch (Exception error) when (Paths.IsFileError(error))
        {
            report("已保留无法确认归属或正在使用的组件暂存目录：" + path);
            return 0;
        }
    }

    bool Allowed(ChannelSdk sdk, string name) => name.Equals(sdk.PkgVersionFileName, StringComparison.OrdinalIgnoreCase)
        || game.Clients.Any(client => name.StartsWith(client.DataDirectory + "/Plugins/", StringComparison.OrdinalIgnoreCase));

    // Freshly extracted entries were just hashed. Cached files must be read again.
    bool ValidPackage(string directory, ChannelSdk sdk, List<Entry> files, StageProgress? verify, CancellationToken token,
        Dictionary<string, Entry>? expected, Hashes? hashes = null)
    {
        var remaining = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file == null || !Hashes.IsDigest(file.Md5) || !remaining.TryAdd(file.Name, file))
                return false;
            if (expected == null ? file.Category != "channel-sdk" || !Allowed(sdk, file.Name)
                : file.Category != "launcher-plugin" || !expected.TryGetValue(file.Name, out var target) || file.Key != target.Key)
                return false;
            if (verify == null) continue;
            string path = Paths.Safe(directory, file.Name, out _, out var info);
            if (info?.Length != file.Size) return false;
            void Report(long read) => verify.Bytes($"校验官方组件 {file.Name}", read, file.Size);
            if (hashes != null ? !hashes.Matches(path, file, true, token, info, Report)
                : Hashes.Digest(path, token, Report) != file.Md5) return false;
        }
        if (expected != null) return remaining.Count == expected.Count;
        if (!remaining.Remove(sdk.PkgVersionFileName) || remaining.Count == 0) return false;
        try
        {
            foreach (string line in File.ReadLines(Paths.Safe(directory, sdk.PkgVersionFileName)))
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                var item = JsonElement.Parse(line);
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("remoteName", out var name) || name.ValueKind != JsonValueKind.String ||
                    !remaining.Remove(name.GetString()!.Replace('\\', '/'), out var file) ||
                    !item.TryGetProperty("md5", out var digest) || !file.Md5.Equals(digest.ToString(), StringComparison.OrdinalIgnoreCase) ||
                    !item.TryGetProperty("fileSize", out var size) || !long.TryParse(size.ToString(), out long length) || file.Size != length)
                    return false;
            }
            return remaining.Count == 0;
        }
        catch (JsonException) { return false; }
    }
}
