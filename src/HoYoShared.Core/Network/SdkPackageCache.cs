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
        if (!Hashes.IsDigest(sdk.Md5) || sdk.Size <= 0 || sdk.Size > ChannelSdk.MaxArchiveBytes)
            throw new InvalidDataException("登录组件的下载信息无效。");
        string directory = Paths.Safe(Root, sdk.Md5);
        var saved = Json.ReadCache<SdkCacheMarker>(Paths.Safe(directory, MarkerFile));
        bool owned = saved != null && saved.Tool == ToolName && saved.GameId == game.Id;
        if (owned && saved!.Package is { Files: { Count: > 0 } } package && package.Md5 == sdk.Md5 && package.Version == sdk.Version)
        {
            bool valid = true;
            foreach (var file in package.Files)
            {
                token.ThrowIfCancellationRequested();
                if (file == null || string.IsNullOrWhiteSpace(file.Name) || file.Md5 == null || !Hashes.IsDigest(file.Md5))
                { valid = false; break; }
                string path = FilePath(sdk, file);
                if (!File.Exists(path) || new FileInfo(path).Length != file.Size || Hashes.Digest(path, token, read => progress.Bytes($"校验登录组件 {file.Name}", read, file.Size)) != file.Md5)
                { valid = false; break; }
            }
            if (valid)
                return manifest with { Sdk = sdk with { Files = package.Files } };
        }
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any() && !owned)
            throw new IOException("登录组件缓存中有无法识别的文件，已停止操作以保护现有文件。");
        report("准备 B服官方登录组件…");
        Directory.CreateDirectory(Root);
        string archive = Paths.Safe(Root, sdk.Md5 + ".zip");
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
                File.Move(part, archive, true);
            }
            catch { File.Delete(part); throw; }
        }
        string stage = Paths.Safe(Root, sdk.Md5 + "." + Guid.NewGuid().ToString("N") + ".part");
        Directory.CreateDirectory(stage);
        try
        {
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
                    if (!name.Equals(sdk.PkgVersionFileName, StringComparison.OrdinalIgnoreCase) && !game.Clients.Any(client => name.StartsWith(client.DataDirectory + "/Plugins/", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("登录组件压缩包内容异常，已停止处理。");
                    if (!names.Add(name) || item.Length < 0 || item.Length > 256 * 1024 * 1024 || (expanded += item.Length) > 512 * 1024 * 1024)
                        throw new InvalidDataException("登录组件压缩包内容异常。");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using (var input = item.Open())
                    await using (var output = File.Create(path))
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
            string versionFile = Paths.Safe(stage, sdk.PkgVersionFileName);
            if (!File.Exists(versionFile))
                throw new InvalidDataException("登录组件缺少文件信息。");
            var byName = files.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadLines(versionFile))
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                using var doc = JsonDocument.Parse(line);
                var item = doc.RootElement;
                string name = item.GetProperty("remoteName").GetString()!;
                _ = Paths.Safe(stage, name);
                if (!listed.Add(name) || !byName.TryGetValue(name, out var file) || file.Md5 != item.GetProperty("md5").GetString()!.ToLowerInvariant() || file.Size != long.Parse(item.GetProperty("fileSize").ToString()))
                    throw new InvalidDataException("登录组件文件校验失败。");
            }
            if (!listed.SetEquals(files.Where(e => !e.Name.Equals(sdk.PkgVersionFileName, StringComparison.OrdinalIgnoreCase)).Select(e => e.Name)))
                throw new InvalidDataException("登录组件文件不完整。");
            var resolved = sdk with { Files = files };
            Json.Write(Path.Combine(stage, MarkerFile), new SdkCacheMarker(ToolName, resolved, game.Id));
            token.ThrowIfCancellationRequested();
            progress.Report("正在保存已校验的登录组件，请稍候…", true);
            if (Directory.Exists(directory))
                Paths.DeleteTree(directory, Root);
            Directory.Move(stage, directory);
            return manifest with { Sdk = resolved };
        }
        finally { if (Directory.Exists(stage)) Paths.DeleteTree(stage, Root); }
    }
}
