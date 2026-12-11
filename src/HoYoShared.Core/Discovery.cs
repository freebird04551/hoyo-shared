using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace HoYoShared.Core;

public sealed record DiscoveryResult(string GameId, string WorkRoot, bool ExistingProfile, Dictionary<string, string> ClientDirectories, List<string> Notes);

public static class Discovery
{
    static ReadOnlySpan<byte> Blob(ReadOnlySpan<byte> bytes, ref int pos)
    {
        int n = checked((int)BinaryData.Varint(bytes, ref pos));
        if (n > bytes.Length - pos)
            throw new InvalidDataException("记录长度无效。");
        var b = bytes.Slice(pos, n);
        pos += n;
        return b;
    }
    // HYP's local MMKV map: four-byte payload length, placeholder varint,
    // key/value pairs. Last write wins; empty values are tombstones.
    public static JsonDocument? ReadLauncher(byte[] bytes, string biz)
    {
        if (bytes.Length < 5)
            throw new InvalidDataException("启动器记录过短。");
        int end = checked(4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        if (end > bytes.Length)
            throw new InvalidDataException("启动器记录截断。");
        var data = bytes.AsSpan(0, end);
        int pos = 4;
        BinaryData.Varint(data, ref pos);
        byte[]? found = null;
        while (pos < end)
        {
            string key = Encoding.UTF8.GetString(Blob(data, ref pos));
            var value = Blob(data, ref pos);
            if (key == biz)
                found = value.Length == 0 ? null : value.ToArray();
        }
        if (found is null)
            return null;
        pos = 0;
        var json = Blob(found, ref pos);
        if (pos != found.Length)
            throw new InvalidDataException("启动器记录格式变化。");
        var record = JsonDocument.Parse(json.ToArray());
        if (record.RootElement.ValueKind != JsonValueKind.Object)
        {
            record.Dispose();
            throw new InvalidDataException("启动器记录格式无效。");
        }
        return record;
    }
    internal static JsonDocument? ReadLauncherFile(string file, string biz, CancellationToken token = default) => ReadLauncherSnapshots(() =>
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > 16 * 1024 * 1024 || length > stream.Length - 4)
            throw new InvalidDataException("启动器记录长度无效。");
        byte[] bytes = new byte[4 + (int)length];
        header.CopyTo(bytes);
        stream.ReadExactly(bytes.AsSpan(4));
        return bytes;
    }, biz, token);

    internal static JsonDocument? ReadLauncherSnapshots(Func<byte[]> read, string biz, CancellationToken token)
    {
        // The launcher may write or replace its MMKV file while discovery runs.
        // Accept a matching pair of bounded snapshots, without locking writers.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var before = read();
                token.ThrowIfCancellationRequested();
                var after = read();
                token.ThrowIfCancellationRequested();
                if (!before.AsSpan().SequenceEqual(after))
                    throw new IOException("启动器安装记录正在更新。");
                return ReadLauncher(after, biz);
            }
            catch (Exception error) when (attempt < 3 && error is IOException or InvalidDataException or JsonException or OverflowException)
            {
                if (token.WaitHandle.WaitOne(50 * (attempt + 1)))
                    token.ThrowIfCancellationRequested();
            }
        }
    }
    public static bool IsChannel(string path, ClientInfo client, bool partial = false)
    {
        if (!Directory.Exists(path))
            return false;
        bool executable = File.Exists(Path.Combine(path, client.Executable));
        bool data = Directory.Exists(Path.Combine(path, client.DataDirectory));
        if (!(partial ? executable || data : executable && data && Paths.Version(path).Length > 0))
            return false;
        string channel = Paths.ConfigValue(path, "channel"), cps = Paths.ConfigValue(path, "cps"), biz = Paths.ConfigValue(path, "game_biz");
        if (channel.Length > 0 && channel != client.Channel)
            return false;
        if (client.Channel == "14")
            return channel == "14";
        if (cps.Equals("bilibili", StringComparison.OrdinalIgnoreCase))
            return false;
        if (client.Overseas && cps.Length > 0 && !cps.Equals("hoyoverse", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!client.Overseas && cps.Equals("hoyoverse", StringComparison.OrdinalIgnoreCase))
            return false;
        return biz.Length == 0 || biz == client.RecordBiz;
    }

    public static DiscoveryResult Find(string? explicitRoot = null, string? gameId = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (explicitRoot != null) explicitRoot = Paths.UserDirectory(explicitRoot);
        List<ClientPath> candidates = [];
        List<string> notes = [];
        List<Settings> profiles = [];
        GameLibrary library;
        try { library = Library.Load(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        { library = new(); notes.Add("暂时无法读取保存的目录，将重新查找游戏。"); }
        if (gameId == null && explicitRoot != null && File.Exists(Path.Combine(explicitRoot, "Data", "settings.json")))
            gameId = Json.Read<Settings>(Path.Combine(explicitRoot, "Data", "settings.json"))?.GameId;
        var game = GameCatalog.Get(gameId ?? library.SelectedGame);
        var installationFolders = game.Clients.Select(x => x.InstallationDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // An explicitly opened workspace must not be replaced with a fresh
        // discovery suggestion when its saved configuration is unreadable.
        if (explicitRoot != null && Json.Read<Settings>(Path.Combine(explicitRoot, "Data", "settings.json"))?.GameId == game.Id)
            _ = Settings.Load(explicitRoot);
        void Root(string? path)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(Path.Combine(path, "Data", "settings.json")))
                return;
            try
            {
                var settings = Settings.Load(path);
                if (settings.GameId == game.Id && !profiles.Any(x => Paths.Equal(x.Root, settings.Root)))
                    profiles.Add(settings);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.ComponentModel.Win32Exception)
            { notes.Add("资源目录不可用：" + e.Message); }
        }
        void Add(ClientInfo client, string? path, string source)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                path = Paths.Canonical(path);
                if (!candidates.Any(x => x.Id == client.Id && Paths.Equal(x.Directory, path)) && IsChannel(path, client, true))
                    candidates.Add(new(client.Id, path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
            { notes.Add(source + "：无法检查目录。"); }
        }
        void AddAll(string path, string source)
        {
            string localBiz = game.Clients.Any(x => x.LocalBiz != null) ? Paths.ConfigValue(path, "game_biz") : "";
            foreach (var client in game.Clients)
            {
                // Regional BH3 editions share executable names. A directory hint
                // cannot identify them without the corresponding local biz.
                if (client.LocalBiz != null && localBiz != client.RecordBiz)
                    continue;
                if (game.Id == "honkai3" && client.Id == "global" && localBiz.Length > 0 && localBiz != client.RecordBiz)
                    continue;
                Add(client, path, source);
            }
        }
        Root(explicitRoot);
        foreach (var entry in library.Workspaces.Where(x => x.GameId == game.Id))
            Root(entry.Root);
        string executableDirectory = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)!;
        Root(executableDirectory);
        Root(Path.GetDirectoryName(executableDirectory));
        foreach (var client in game.Clients)
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), client.LauncherRecord);
            if (!File.Exists(file))
                continue;
            try
            {
                using var record = ReadLauncherFile(file, client.RecordBiz, token);
                if (record is null)
                    continue;
                foreach (string key in new[] { "installPath", "persistentInstallPath" })
                    if (record.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        string? path = value.GetString();
                        // The global launcher stores several BH3 editions under
                        // one API biz; do not classify a different edition by path alone.
                        if (client.LocalBiz != null && path != null && Paths.ConfigValue(path, "game_biz") != client.RecordBiz
                            && !Path.GetFileName(path.TrimEnd('\\', '/')).Equals(client.InstallationDirectory, StringComparison.OrdinalIgnoreCase))
                            continue;
                        Add(client, path, "官方启动器安装记录");
                    }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or OverflowException or UnauthorizedAccessException)
            { notes.Add(client.Name + "的安装记录无法读取，请手动选择游戏目录。"); }
        }
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var registry = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = registry.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstall == null)
                        continue;
                    foreach (string key in uninstall.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        using var item = uninstall.OpenSubKey(key);
                        string name = item?.GetValue("DisplayName") as string ?? "";
                        if (!new[] { "HoYoPlay", "米哈游", "bilibili", game.Name, game.DirectoryName }.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (item?.GetValue("InstallLocation") is not string location || !Directory.Exists(location))
                            continue;
                        AddAll(location, "启动器注册表");
                        foreach (string folder in installationFolders)
                            AddAll(Path.Combine(location, "games", folder), "启动器注册表");
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                { notes.Add("部分安装记录不可读，已跳过。"); }
            }
        foreach (var drive in DriveInfo.GetDrives().Where(x => x.IsReady && x.DriveType == DriveType.Fixed))
        {
            token.ThrowIfCancellationRequested();
            string disk = drive.RootDirectory.FullName;
            var locations = new[]
            {
                Path.Combine(disk, "HoYoShared", "Games", game.DirectoryName),
                Path.Combine(disk, "Games", game.DirectoryName),
                Path.Combine(disk, "Program Files", "HoYoPlay"),
                Path.Combine(disk, "Program Files", "miHoYo Launcher")
            };
            foreach (string location in locations)
            {
                Root(location);
                AddAll(location, "常用安装目录");
                var scannedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var client in game.Clients)
                {
                    Add(client, Path.Combine(location, client.Id switch { "cn" => "CN", "global" => "Global", "bili" => "Bili", _ => client.Id }), "常用安装目录");
                    if (scannedFolders.Add(client.InstallationDirectory))
                        AddAll(Path.Combine(location, "games", client.InstallationDirectory), "常用安装目录");
                }
            }
        }
        foreach (var candidate in candidates.ToArray())
            Root(Path.GetDirectoryName(candidate.Directory));
        foreach (var profile in profiles)
            foreach (var client in profile.ClientsInOrder)
                Add(client.Info, client.Directory, "现有资源目录");
        var config = profiles.FirstOrDefault();
        string work = config?.Root ?? "";
        if (work.Length == 0 && candidates.FirstOrDefault() is { } anchor)
        {
            work = WorkspaceLayout.SuggestRoot(game.Id, anchor.Directory, token);
        }
        var paths = game.Clients.ToDictionary(x => x.Id, x => config?.Clients.FirstOrDefault(c => c.Id == x.Id)?.Directory
            ?? candidates.FirstOrDefault(c => c.Id == x.Id)?.Directory ?? "");
        if (candidates.Count == 0)
            notes.Add("未找到此游戏的安装目录，可手动选择；至少需要一个完整客户端。");
        return new(game.Id, work, config != null, paths, notes.Distinct().ToList());
    }
    public static Settings Use(string gameId, string work, IEnumerable<ClientPath> selected, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var game = GameCatalog.Get(gameId);
        work = Paths.UserDirectory(work);
        var clients = selected.Where(x => !string.IsNullOrWhiteSpace(x.Directory)).Select(x =>
        {
            token.ThrowIfCancellationRequested();
            _ = game.Client(x.Id);
            string path = Paths.UserDirectory(x.Directory);
            return x with { Directory = path };
        }).ToList();
        Settings settings;
        string file = Path.Combine(work, "Data", "settings.json");
        var original = File.Exists(file) ? Settings.Load(work) : null;
        if (original != null)
        {
            if (original.GameId != game.Id)
                throw new IOException("此资源目录属于另一款游戏。");
            bool changed = !original.Clients.Select(x => (x.Id, x.Directory)).OrderBy(x => x.Id)
                .SequenceEqual(clients.Select(x => (x.Id, x.Directory)).OrderBy(x => x.Id));
            if (changed && File.Exists(new WorkspaceLayout(original).TransactionFile))
                throw new IOException("请先完成已有更新，再修改客户端配置。");
            foreach (var old in original.Clients)
                if (clients.FirstOrDefault(x => x.Id == old.Id) is { } next && !Paths.Equal(old.Directory, next.Directory))
                    throw new IOException("游戏目录与已保存的设置不同，请确认是否选择了正确的资源目录。");
            settings = original with { Clients = clients };
        }
        else
        {
            if (clients.Count == 0)
                throw new IOException("请至少选择一个客户端。");
            if (!clients.Any(x => IsChannel(x.Directory, game.Client(x.Id))))
                throw new IOException("至少需要一份已完整安装的游戏。");
            settings = Settings.Create(work, game.Id, clients);
        }
        settings.Validate();
        token.ThrowIfCancellationRequested();
        Library.ValidateOwnership(settings);
        foreach (var client in clients)
            if (Directory.Exists(client.Directory) && Directory.EnumerateFileSystemEntries(client.Directory).Any()
                && !IsChannel(client.Directory, game.Client(client.Id), true))
                throw new IOException("所选目录与游戏或渠道不匹配：" + client.Id);
        string[] management = [settings.SharedDir, settings.DataDir, settings.CacheDir, settings.BackupDir];
        token.ThrowIfCancellationRequested();
        if (!File.Exists(file))
            foreach (string directory in management)
                if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                    throw new IOException("所选资源目录已包含其他文件，请选择空文件夹或此前使用的资源目录。");
        using var guard = Engine.Lock(settings);
        if (original == null ? File.Exists(file) : !File.Exists(file))
            throw new IOException("目录配置已变化，请重新识别后重试。");
        if (original != null) Settings.EnsureCurrent(original);
        Library.Save(settings);
        return settings;
    }
}
