using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace HoYoShared.Core;

public sealed record Candidate(string Region, string Path, string Version, string Source, string Launcher);
public sealed record DiscoveryResult(string WorkRoot, string GlobalDir, string CnDir, bool ExistingProfile, List<Candidate> Candidates, List<string> Notes)
{
    public string BiliDir { get; init; } = "";
    public string GameId { get; init; } = "genshin";
    public Dictionary<string, string> ClientDirectories { get; init; } = [];
}

public static class Discovery
{
    public static string ProfilePath => Library.LegacyProfilePath;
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
        return JsonDocument.Parse(json.ToArray());
    }
    public static bool IsBili(string path) => IsChannel(path, GameCatalog.Get("genshin").Client("bili"), true);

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

    public static bool ValidClient(string path, string region) => IsChannel(path, Clients.Get(region));

    public static DiscoveryResult Find(string? explicitRoot = null, string? gameId = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        List<Candidate> candidates = [];
        List<string> notes = [];
        List<Settings> profiles = [];
        GameLibrary library;
        try { library = Library.Load(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        { library = new(); notes.Add("游戏库记录不可读，将继续识别安装位置。"); }
        if (gameId == null && explicitRoot != null && File.Exists(Path.Combine(explicitRoot, "Data", "settings.json")))
            gameId = Json.Read<Settings>(Path.Combine(explicitRoot, "Data", "settings.json"))?.GameId;
        var game = GameCatalog.Get(gameId ?? library.SelectedGame);
        // An explicitly opened workspace must not be replaced with a fresh
        // discovery suggestion when its durable repair pause is unreadable.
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
            { notes.Add("工作目录不可用：" + e.Message); }
        }
        void Add(ClientInfo client, string? path, string source, string launcher = "")
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                path = Paths.Canonical(path);
                if (IsChannel(path, client, true))
                {
                    int index = candidates.FindIndex(x => x.Region == client.Id && Paths.Equal(x.Path, path));
                    if (index < 0)
                        candidates.Add(new(client.Id, path, Paths.Version(path), source, launcher));
                    else if (!File.Exists(candidates[index].Launcher) && File.Exists(launcher))
                        candidates[index] = candidates[index] with { Launcher = launcher };
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
            { notes.Add(source + "：无法检查目录。"); }
        }
        void AddAll(string path, string source, string launcher = "")
        {
            foreach (var client in game.Clients)
            {
                // Regional BH3 editions share executable names. A directory hint
                // cannot identify them without the corresponding local biz.
                if (client.LocalBiz != null && Paths.ConfigValue(path, "game_biz") != client.RecordBiz)
                    continue;
                if (game.Id == "honkai3" && client.Id == "global" && Paths.ConfigValue(path, "game_biz") is { Length: > 0 } local && local != client.RecordBiz)
                    continue;
                Add(client, path, source, launcher);
            }
        }
        Root(explicitRoot);
        Root(Environment.GetEnvironmentVariable("HOYO_SHARED_ROOT") ?? Environment.GetEnvironmentVariable("GENSHIN_SHARED_ROOT"));
        foreach (var entry in library.Workspaces.Where(x => x.GameId == game.Id))
            Root(entry.Root);
        if (game.Id == "genshin")
        {
            try
            {
                var old = Json.Read<Dictionary<string, string>>(Library.LegacyProfilePath);
                if (old?.TryGetValue("root", out var path) == true)
                    Root(path);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            { notes.Add("已忽略不可读的旧版目录记录。"); }
        }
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
                using var record = ReadLauncher(File.ReadAllBytes(file), client.RecordBiz);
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
            { notes.Add(client.Name + "启动器安装记录无法解析。"); }
        }
        List<string> launchers = [];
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
                        string launcher = Path.Combine(location, "launcher.exe");
                        if (File.Exists(launcher))
                            launchers.Add(launcher);
                        AddAll(location, "启动器注册表", launcher);
                        foreach (string folder in game.Clients.Select(x => x.InstallationDirectory).Distinct(StringComparer.OrdinalIgnoreCase))
                            AddAll(Path.Combine(location, "games", folder), "启动器注册表", launcher);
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
                Path.Combine(disk, "Games", "HoYoShared", "Games", game.DirectoryName),
                Path.Combine(disk, "Games", game.DirectoryName),
                Path.Combine(disk, "Program Files", "HoYoPlay"),
                Path.Combine(disk, "Program Files", "miHoYo Launcher")
            };
            foreach (string location in locations)
            {
                Root(location);
                AddAll(location, "常用安装目录");
                foreach (var client in game.Clients)
                {
                    Add(client, Path.Combine(location, client.Id switch { "cn" => "CN", "global" => "Global", "bili" => "Bili", _ => client.Id }), "常用安装目录");
                    AddAll(Path.Combine(location, "games", client.InstallationDirectory), "常用安装目录");
                }
                if (File.Exists(Path.Combine(location, "launcher.exe")))
                    launchers.Add(Path.Combine(location, "launcher.exe"));
            }
        }
        foreach (var candidate in candidates.ToArray())
            Root(Path.GetDirectoryName(candidate.Path));
        foreach (var profile in profiles)
            foreach (var client in profile.ConfiguredClients)
                Add(client.Info, client.Directory, "现有工作目录", client.Launcher);
        var config = profiles.FirstOrDefault();
        string work = config?.Root ?? "";
        if (work.Length == 0 && candidates.FirstOrDefault() is { } anchor)
        {
            string proposed = Path.Combine(Path.GetPathRoot(anchor.Path)!, "Games", "HoYoShared", "Games", game.DirectoryName);
            work = proposed;
            int number = 2;
            while (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any())
                work = proposed + "-" + number++;
        }
        var paths = game.Clients.ToDictionary(x => x.Id, x => config?.ConfiguredClients.FirstOrDefault(c => c.Info.Id == x.Id)?.Directory
            ?? candidates.FirstOrDefault(c => c.Region == x.Id)?.Path ?? "");
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (File.Exists(candidate.Launcher))
                continue;
            var client = game.Client(candidate.Region);
            string launcher = launchers.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(path =>
                client.NeedsChannelSdk
                    ? Paths.ConfigValue(Path.GetDirectoryName(path)!, "primary_game", "hyp") == client.Biz
                        && Paths.ConfigValue(Path.GetDirectoryName(path)!, "channel", "hyp") == client.Channel
                    : path.Contains(client.Overseas ? "HoYoPlay" : "miHoYo", StringComparison.OrdinalIgnoreCase)) ?? "";
            candidates[i] = candidate with { Launcher = launcher };
        }
        if (candidates.Count == 0)
            notes.Add("未找到此游戏的安装目录，可手动选择；至少需要一个完整客户端。");
        return new(work, paths.GetValueOrDefault("global", ""), paths.GetValueOrDefault("cn", ""), config != null, candidates, notes.Distinct().ToList())
        {
            BiliDir = paths.GetValueOrDefault("bili", ""), GameId = game.Id, ClientDirectories = paths
        };
    }

    public static Settings Use(DiscoveryResult result, string work, string global, string cn, string? bili = null)
    {
        var clients = new List<ClientPath> { new("global", global), new("cn", cn) };
        if (!string.IsNullOrEmpty(bili))
            clients.Add(new("bili", bili));
        else if (bili == null && File.Exists(Path.Combine(work, "Data", "settings.json")))
            clients.AddRange(Settings.Load(work).ClientsInOrder.Where(x => x.Info.Id == "bili").Select(x => new ClientPath("bili", x.Directory, x.Launcher)));
        return Use(result, work, clients);
    }

    public static Settings Use(DiscoveryResult result, string work, IEnumerable<ClientPath> selected, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var game = GameCatalog.Get(result.GameId);
        work = Paths.Canonical(work);
        var clients = selected.Where(x => !string.IsNullOrWhiteSpace(x.Directory)).Select(x =>
        {
            token.ThrowIfCancellationRequested();
            _ = game.Client(x.Id);
            string path = Paths.Canonical(x.Directory);
            string launcher = File.Exists(x.Launcher) ? x.Launcher : result.Candidates.FirstOrDefault(c => c.Region == x.Id && Paths.Equal(c.Path, path))?.Launcher ?? "";
            return x with { Directory = path, Launcher = launcher };
        }).ToList();
        Settings settings;
        string file = Path.Combine(work, "Data", "settings.json");
        using var guard = File.Exists(file) ? Engine.Lock(Settings.Load(work)) : null;
        if (File.Exists(file))
        {
            var existing = Settings.Load(work);
            if (existing.GameId != game.Id)
                throw new IOException("此工作目录属于另一款游戏。");
            clients = PreserveManagement(existing, clients);
            clients = clients.Select(x => !File.Exists(x.Launcher) && existing.ConfiguredClients.FirstOrDefault(old => old.Info.Id == x.Id && Paths.Equal(old.Directory, x.Directory)) is { } previous
                ? x with { Launcher = previous.Launcher } : x).ToList();
            bool changed = !existing.ConfiguredClients.Select(x => (x.Info.Id, x.Directory)).OrderBy(x => x.Id)
                .SequenceEqual(clients.Select(x => (x.Id, x.Directory)).OrderBy(x => x.Id));
            if (changed && (File.Exists(new WorkspaceLayout(existing).TransactionFile) || File.Exists(Path.Combine(existing.DataDir, "auto-transaction.json"))))
                throw new IOException("请先完成已有更新，再修改客户端配置。");
            foreach (var old in existing.ConfiguredClients)
                if (clients.FirstOrDefault(x => x.Id == old.Info.Id) is { } next && !Paths.Equal(old.Directory, next.Directory))
                    throw new IOException("已有客户端路径与配置不一致，请先完成目录迁移。");
            settings = existing with { Clients = clients };
            // Keep the original fields usable by the installed Genshin edition.
            if (existing.LayoutVersion < 3)
                settings = settings with
                {
                    CnDir = clients.FirstOrDefault(x => x.Id == "cn")?.Directory ?? "",
                    GlobalDir = clients.FirstOrDefault(x => x.Id == "global")?.Directory ?? "",
                    BiliDir = clients.FirstOrDefault(x => x.Id == "bili")?.Directory ?? "",
                    CnLauncher = clients.FirstOrDefault(x => x.Id == "cn")?.Launcher ?? "",
                    GlobalLauncher = clients.FirstOrDefault(x => x.Id == "global")?.Launcher ?? "",
                    BiliLauncher = clients.FirstOrDefault(x => x.Id == "bili")?.Launcher ?? ""
                };
        }
        else
        {
            if (clients.Count == 0)
                throw new IOException("请至少选择一个客户端。");
            if (!clients.Any(x => IsChannel(x.Directory, game.Client(x.Id))))
                throw new IOException("至少需要一服完整安装的游戏。");
            settings = Settings.Create(work, game.Id, clients);
        }
        settings.Validate();
        token.ThrowIfCancellationRequested();
        Library.ValidateOwnership(settings);
        foreach (var client in clients.Where(x => !settings.Management.IsDisabled(x.Id)))
            if (Directory.Exists(client.Directory) && Directory.EnumerateFileSystemEntries(client.Directory).Any()
                && !IsChannel(client.Directory, game.Client(client.Id), true))
                throw new IOException("所选目录与游戏或渠道不匹配：" + client.Id);
        string[] management = [settings.SharedDir, settings.DataDir, settings.CacheDir, settings.BackupDir];
        token.ThrowIfCancellationRequested();
        if (!File.Exists(file))
            foreach (string directory in management)
                if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                    throw new IOException("管理目录含未知文件，请选择空目录或导入已有配置。");
        foreach (string directory in management)
            Directory.CreateDirectory(directory);
        Json.Write(file, settings);
        Library.Remember(settings);
        return settings;
    }

    internal static List<ClientPath> PreserveManagement(Settings existing, List<ClientPath> selected)
    {
        var clients = selected.ToList();
        foreach (var old in existing.ConfiguredClients.Where(x => existing.Management.IsDisabled(x.Info.Id)))
        {
            if (clients.FirstOrDefault(x => x.Id == old.Info.Id) is { } next)
            {
                if (!Paths.Equal(next.Directory, old.Directory))
                    throw new IOException("此客户端已暂停或停止管理，请先在“官方卸载”中恢复管理再修改路径。");
            }
            else
                clients.Add(new(old.Info.Id, old.Directory, old.Launcher));
        }
        return clients;
    }
}
