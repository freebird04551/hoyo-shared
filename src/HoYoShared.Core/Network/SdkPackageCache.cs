using System.IO.Compression;
using System.Text.Json;

namespace HoYoShared.Core;

public sealed record SdkCacheMarker(string Tool, ChannelSdk Package, string GameId);

public sealed class SdkPackageCache(Official official, string cacheDirectory, GameDefinition game)
{
    internal const string MarkerFile = ".hoyo-sdk-cache.json", ToolName = "HoYoSharedSdk";
    string Root => Paths.Safe(cacheDirectory, WorkspaceLayout.SdkFolder);
    public string FilePath(ChannelSdk sdk, Entry file) => Paths.Safe(Paths.Safe(Root, sdk.Md5), file.Name);

    public async Task<Manifest> Resolve(Manifest manifest, Action<string> report, CancellationToken token)
    {
        if (manifest.Sdk is not { } sdk)
            return manifest;
        var progress = new StageProgress(report);
        progress.Report("校验 B服登录组件缓存…", true);
        if (!sdk.HasValidArchiveInfo)
            throw new InvalidDataException("登录组件的下载信息无效。");
        string directory = Paths.Safe(Root, sdk.Md5);
        string? directoryId = Native.DirectoryId(directory);
        string marker = Paths.Safe(directory, MarkerFile);
        var markerStamp = Native.TryStamp(marker, confirmPath: true);
        var saved = Json.ReadCache<SdkCacheMarker>(marker);
        bool owned = saved is { Tool: ToolName } && saved.GameId == game.Id
            && (saved.Package == null || saved.Package.Md5 == sdk.Md5);
        if (owned && saved!.Package is { Files: { Count: > 1 and <= 5000 } } package
            && package.Md5 == sdk.Md5 && package.Version == sdk.Version && package.Size == sdk.Size
            && ValidPackage(directory, sdk, package.Files, progress, token))
            return manifest with { Sdk = sdk with { Files = package.Files } };
        void ConfirmDestination()
        {
            if (Native.DirectoryId(directory) != directoryId || Native.TryStamp(marker, confirmPath: true) != markerStamp
                || !owned && directoryId != null && Directory.EnumerateFileSystemEntries(directory).Any())
                throw new IOException("登录组件缓存已变化或包含无法识别的文件，已停止操作。");
        }
        ConfirmDestination();
        report("准备 B服官方登录组件…");
        Directory.CreateDirectory(Root);
        string archive = Paths.Safe(Root, sdk.Md5 + ".zip");
        var archiveStamp = Native.TryStamp(archive, confirmPath: true);
        if (!File.Exists(archive) || new FileInfo(archive).Length != sdk.Size || Hashes.Digest(archive, token, read => progress.Bytes("校验登录组件压缩包", read, sdk.Size)) != sdk.Md5)
        {
            byte[] data = await official.Get(sdk.Url, checked((int)sdk.Size + 1), token);
            if (data.LongLength != sdk.Size || Hashes.Digest(data) != sdk.Md5)
                throw new InvalidDataException("B服登录组件下载不完整，请重试。");
            string part = archive + "." + Guid.NewGuid().ToString("N") + ".part";
            var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            try
            {
                await using (output)
                    await output.WriteAsync(data, token);
                token.ThrowIfCancellationRequested();
                if (Native.TryStamp(archive, confirmPath: true) != archiveStamp)
                    throw new IOException("登录组件压缩包已被替换。");
                File.Move(part, archive, archiveStamp != null);
            }
            catch { File.Delete(part); throw; }
        }
        string stage = Paths.Safe(Root, sdk.Md5 + "." + Guid.NewGuid().ToString("N") + ".part");
        Directory.CreateDirectory(stage);
        string stageId = Native.DirectoryId(stage) ?? throw new IOException("登录组件暂存目录已丢失。");
        try
        {
            using var guard = Native.HoldDirectory(stage, stageId);
            var files = new List<Entry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long expanded = 0;
            using (var zip = ZipFile.OpenRead(archive))
            {
                if (zip.Entries.Count > 5000)
                    throw new InvalidDataException("登录组件压缩包的文件数量异常。");
                foreach (var item in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string name = item.FullName.Replace('\\', '/');
                    progress.Report($"解压 B服登录组件 {files.Count + 1}/{zip.Entries.Count}：{name}", true);
                    if (((item.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                        throw new InvalidDataException("登录组件压缩包含不支持的文件，已停止处理。");
                    if (name.EndsWith('/'))
                    { _ = Paths.Safe(stage, name.TrimEnd('/')); continue; }
                    string path = Paths.Safe(stage, name);
                    if (!Allowed(sdk, name))
                        throw new InvalidDataException("登录组件压缩包内容异常，已停止处理。");
                    if (!names.Add(name) || item.Length < 0 || item.Length > 256 * 1024 * 1024 || (expanded += item.Length) > 512 * 1024 * 1024)
                        throw new InvalidDataException("登录组件压缩包内容异常。");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using (var input = item.Open())
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[64 * 1024];
                        long written = 0;
                        int count;
                        while ((count = await input.ReadAsync(buffer, token)) > 0)
                        {
                            if ((written += count) > item.Length)
                                throw new InvalidDataException("登录组件文件大小异常。");
                            await output.WriteAsync(buffer.AsMemory(0, count), token);
                            progress.Bytes($"解压登录组件 {name}", written, item.Length);
                        }
                    }
                    if (new FileInfo(path).Length != item.Length)
                        throw new InvalidDataException("登录组件解压不完整。");
                    files.Add(new() { Name = name, Size = item.Length, Md5 = Hashes.Digest(path, token, read => progress.Bytes($"校验解压组件 {name}", read, item.Length)), Category = "channel-sdk" });
                }
            }
            if (!ValidPackage(stage, sdk, files, null, token))
                throw new InvalidDataException("登录组件文件不完整或校验失败。");
            var resolved = sdk with { Files = files };
            Json.Write(Path.Combine(stage, MarkerFile), new SdkCacheMarker(ToolName, resolved, game.Id));
            token.ThrowIfCancellationRequested();
            progress.Report("正在保存已校验的登录组件，请稍候…", true);
            token.ThrowIfCancellationRequested();
            ConfirmDestination();
            if (directoryId != null)
                Paths.DeleteTree(directory, Root, token, null, directoryId, ConfirmDestination);
            guard.Dispose();
            Native.MoveDirectory(stage, directory, stageId);
            return manifest with { Sdk = resolved };
        }
        finally { if (Native.DirectoryId(stage) == stageId) Paths.DeleteTree(stage, Root, default, null, stageId); }
    }

    bool Allowed(ChannelSdk sdk, string name) => name.Equals(sdk.PkgVersionFileName, StringComparison.OrdinalIgnoreCase)
        || game.Clients.Any(client => name.StartsWith(client.DataDirectory + "/Plugins/", StringComparison.OrdinalIgnoreCase));

    // Freshly extracted entries were just hashed. Cached files must be read again.
    bool ValidPackage(string directory, ChannelSdk sdk, List<Entry> files, StageProgress? verify, CancellationToken token)
    {
        var remaining = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file == null || file.Category != "channel-sdk" || !Allowed(sdk, file.Name)
                || !Hashes.IsDigest(file.Md5) || !remaining.TryAdd(file.Name, file))
                return false;
            if (verify == null) continue;
            string path = Paths.Safe(directory, file.Name);
            if (!File.Exists(path) || new FileInfo(path).Length != file.Size ||
                Hashes.Digest(path, token, read => verify.Bytes($"校验登录组件 {file.Name}", read, file.Size)) != file.Md5)
                return false;
        }
        if (!remaining.Remove(sdk.PkgVersionFileName) || remaining.Count == 0) return false;
        try
        {
            foreach (string line in File.ReadLines(Paths.Safe(directory, sdk.PkgVersionFileName)))
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var item = doc.RootElement;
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
