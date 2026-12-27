using Microsoft.Win32;

namespace HoYoShared.Core;

public sealed record DiscoveryResult(string GameId, string WorkRoot, [property: JsonIgnore] Workspace? Workspace,
    Dictionary<string, string> ClientDirectories, List<string> Notes)
{
    public bool ExistingProfile => Workspace != null;
    [JsonIgnore] public IReadOnlyDictionary<string, string>? Versions { get; init; }
}

public static class Discovery
{
    public static bool IsChannel(string path, ClientInfo client, bool partial = false) =>
        ChannelVersion(path, client, partial) != null;

    internal static string? ChannelVersion(string path, ClientInfo client, bool partial, Func<string, Dictionary<string, string>>? read = null)
    {
        if (!Directory.Exists(path) || !HasClientFiles(path, client, partial)) return null;
        var config = read?.Invoke(path) ?? Paths.ReadConfig(path);
        string version = VersionOf(config);
        return (partial || version.Length > 0) && MatchesChannel(config, client) ? version : null;
    }

    static bool HasClientFiles(string path, ClientInfo client, bool partial)
    {
        bool executable = File.Exists(Path.Combine(path, client.Executable));
        bool HasData() => Directory.Exists(Path.Combine(path, client.DataDirectory));
        return partial ? executable || HasData() : executable && HasData();
    }
    static string VersionOf(Dictionary<string, string> config) => config.GetValueOrDefault("game_version", "");
    static bool MatchesChannel(Dictionary<string, string> config, ClientInfo client)
    {
        string channel = config.GetValueOrDefault("channel", "");
        if (config.GetValueOrDefault("game_biz") is { Length: > 0 } biz && biz != client.RecordBiz) return false;
        if (client.NeedsChannelSdk) return channel == client.Channel;
        if (channel.Length > 0 && channel != client.Channel) return false;
        string cps = config.GetValueOrDefault("cps", "");
        return cps.Length == 0 || !cps.Equals("bilibili", StringComparison.OrdinalIgnoreCase)
            && client.Overseas == cps.Equals("hoyoverse", StringComparison.OrdinalIgnoreCase);
    }

    public static DiscoveryResult Find(string? explicitRoot = null, string? gameId = null, CancellationToken token = default, bool suggestMoves = false)
    {
        token.ThrowIfCancellationRequested();
        return FindFrom(Workspace.OpenIfConfigured(explicitRoot), gameId, token, suggestMoves);
    }
    public static DiscoveryResult FindForPage(Workspace? specified, string? gameId, CancellationToken token, bool suggestMoves) =>
        FindFrom(specified, gameId, token, suggestMoves, preferSaved: true);

    public static DiscoveryResult FindFrom(Workspace? specified, string? gameId, CancellationToken token = default,
        bool suggestMoves = false, bool preferSaved = false)
    {
        token.ThrowIfCancellationRequested();
        List<string> notes = [];
        List<Workspace> profiles = [];
        GameLibrary library;
        try { library = Library.Load(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        { library = new(); notes.Add("暂时无法读取保存的目录，将重新查找游戏。"); }
        var game = GameCatalog.Get(gameId ?? specified?.GameId ?? library.SelectedGame);
        if (specified?.GameId == game.Id) profiles.Add(specified);
        var roots = profiles.Select(x => Paths.ComparisonPath(x.Root)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Root(string? path)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (!roots.Add(Paths.ComparisonPath(path)) || !WorkspaceLayout.HasSettings(path)) return;
                if (Workspace.OpenIfConfigured(path) is { } settings && settings.GameId == game.Id) profiles.Add(settings);
            }
            catch (Exception e) when (Paths.IsFileError(e) || e is JsonException or ArgumentException)
            { notes.Add($"已跳过候选资源目录「{path}」：{e.Message}"); }
        }
        foreach (string root in library.RecentRoots(game.Id)) Root(root);
        List<ClientPath> candidates = [];
        Dictionary<string, string> ClientPaths(Workspace? profile) =>
            game.Clients.ToDictionary(x => x.Id, x => profile?.FindClientDirectory(x.Id)
                ?? candidates.FirstOrDefault(c => c.Id == x.Id)?.Directory ?? "");
        var configs = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> Config(string path) =>
            configs.TryGetValue(path, out var found) ? found : configs[path] = Paths.ReadConfig(path);
        Dictionary<string, string>? KnownVersions(Workspace? profile) => preferSaved ? profile?.Clients
            .Where(x => configs.ContainsKey(x.Directory))
            .ToDictionary(x => x.Id, x => VersionOf(configs[x.Directory])) : null;
        // Manual detection and the CLI still need every candidate.
        if (preferSaved && !suggestMoves && profiles.FirstOrDefault() is { } saved)
        {
            try
            {
                if (saved.ClientsInOrder.All(x => ChannelVersion(x.Directory, x.Info, false, Config) != null))
                    return new(game.Id, saved.Root, saved, ClientPaths(saved), notes) { Versions = KnownVersions(saved) };
            }
            catch (Exception error) when (Paths.IsFileError(error)) { /* Continue with full discovery. */ }
        }

        var directories = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, string source, ClientInfo? hint = null, bool launcher = false)
        {
            token.ThrowIfCancellationRequested();
            if (path == null) return;
            try
            {
                if (!directories.TryGetValue(path, out string? directory))
                    directories[path] = directory = Directory.Exists(path) ? Paths.Canonical(path) : null;
                if (directory == null) return;
                bool requireBiz = hint == null || launcher && !hint.InstallationDirectory.Equals(
                    Path.GetFileName(path.TrimEnd('\\', '/')), StringComparison.OrdinalIgnoreCase);
                void Inspect(ClientInfo client)
                {
                    if (candidates.Any(x => x.Id == client.Id && Paths.Equal(x.Directory, directory))) return;
                    if (!HasClientFiles(directory, client, true)) return;
                    var config = Config(directory);
                    // Regional BH3 clients need a local biz unless the channel or launcher folder identifies them.
                    if (requireBiz && client.LocalBiz is { } biz && config.GetValueOrDefault("game_biz") != biz) return;
                    if (MatchesChannel(config, client)) candidates.Add(new(client.Id, directory));
                }
                if (hint != null) Inspect(hint);
                else foreach (var client in game.Clients) Inspect(client);
            }
            catch (Exception e) when (Paths.IsFileError(e) || e is ArgumentException)
            { notes.Add(source + "：无法检查目录。"); }
        }
        var firstPerFolder = game.Clients.DistinctBy(x => x.InstallationDirectory, StringComparer.OrdinalIgnoreCase).ToArray();
        string executableDirectory = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)!;
        Root(executableDirectory);
        Root(Path.GetDirectoryName(executableDirectory));
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var group in game.Clients.GroupBy(client => client.LauncherRecord))
        {
            string file = Path.Combine(appData, group.Key);
            if (!File.Exists(file)) continue;
            var records = new LauncherRecords(file, group.Select(client => client.RecordBiz).ToArray());
            foreach (var client in group)
            {
                try
                {
                    if (records.Read(client.RecordBiz, token) is not { } record) continue;
                    foreach (string key in new[] { "installPath", "persistentInstallPath" })
                        if (record.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                            Add(value.GetString(), "官方启动器安装记录", client, launcher: true);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or OverflowException or UnauthorizedAccessException)
                { notes.Add(client.Name + "的安装记录无法读取，请手动选择游戏目录。"); }
            }
        }
        string[] registryNames = ["HoYoPlay", "米哈游", "bilibili", game.Name, game.DirectoryName];
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var registry = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = registry.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstall == null) continue;
                    foreach (string key in uninstall.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        using var item = uninstall.OpenSubKey(key);
                        string name = item?.GetValue("DisplayName") as string ?? "";
                        if (!registryNames.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase))
                            || item?.GetValue("InstallLocation") is not string location || !Directory.Exists(location))
                            continue;
                        Add(location, "启动器注册表");
                        foreach (var client in firstPerFolder)
                            Add(Path.Combine(location, "games", client.InstallationDirectory), "启动器注册表");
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
                if (!Directory.Exists(location)) continue;
                Root(location);
                Add(location, "常用安装目录");
                foreach (var client in game.Clients)
                {
                    Add(Path.Combine(location, client.Id switch { "cn" => "CN", "global" => "Global", "bili" => "Bili", _ => client.Id }), "常用安装目录", client);
                    if (firstPerFolder.Contains(client))
                        Add(Path.Combine(location, "games", client.InstallationDirectory), "常用安装目录");
                }
            }
        }
        foreach (var candidate in candidates)
            Root(Path.GetDirectoryName(candidate.Directory));
        foreach (var profile in profiles)
            foreach (var client in profile.ClientsInOrder)
                Add(client.Directory, "现有资源目录", client.Info);
        var config = profiles.FirstOrDefault();
        string work = config?.Root ?? (candidates.Count == 0 ? "" : WorkspaceLayout.SuggestRoot(game.Id, candidates[0].Directory, token));
        var paths = ClientPaths(config);
        if (suggestMoves && config != null && config.Layout.HasRecoveryFiles() == false)
            foreach (var (info, directory) in config.ClientsInOrder)
            {
                if (Directory.Exists(directory)) continue;
                var matches = candidates.Where(x => x.Id == info.Id && HasClientFiles(x.Directory, info, false));
                var found = matches.Take(2).ToArray() is [var only] ? only.Directory : null;
                if (found != null) paths[info.Id] = found;
                notes.Add($"{info.Name}原目录未找到：{directory}。" + (found == null
                    ? "如已迁移，请手动选择新目录后保存。" : $"候选目录：{found}。请核对后保存。"));
            }
        if (candidates.Count == 0)
            notes.Add("未找到此游戏的安装目录，可手动选择；至少需要一个完整客户端。");
        return new(game.Id, work, config, paths, notes.Distinct().ToList()) { Versions = KnownVersions(config) };
    }
    public static Workspace Use(string gameId, string work, IEnumerable<ClientPath> selected, CancellationToken token = default,
        (string Root, Workspace? Config)? detected = null)
    {
        token.ThrowIfCancellationRequested();
        var game = GameCatalog.Get(gameId);
        work = Paths.UserDirectory(work);
        var clients = selected.Where(x => !string.IsNullOrWhiteSpace(x.Directory)).Select(x =>
        {
            token.ThrowIfCancellationRequested();
            _ = game.Client(x.Id);
            return x with { Directory = Paths.UserDirectory(x.Directory) };
        }).ToList();
        var original = Workspace.OpenIfConfigured(work);
        if (detected is { } page && page.Root.Length > 0 && Paths.Equal(work, page.Root))
        {
            if ((page.Config == null) != (original == null))
                throw new IOException("工作区配置已变化，请重新识别后重试。");
            original = page.Config; // EnsureCurrent below checks the displayed snapshot under the lease.
        }
        if (original == null)
        {
            if (clients.Count == 0) throw new IOException("请至少选择一个客户端。");
            if (!clients.Any(x => IsChannel(x.Directory, game.Client(x.Id))))
                throw new IOException("至少需要一份已完整安装的游戏。");
        }
        else if (original.GameId != game.Id || !Paths.Equal(original.Root, work))
            throw new IOException("此资源目录属于另一款游戏。");
        var config = original?.Config ?? new WorkspaceSettings { GameId = game.Id };
        var settings = new Workspace(work, config with { Clients = clients });
        token.ThrowIfCancellationRequested();
        foreach (var (info, directory) in settings.ClientsInOrder)
            if (Paths.HasEntries(directory) && !IsChannel(directory, info, true))
                throw new IOException("所选目录与游戏或渠道不匹配：" + info.Id);
        using var guard = WorkspaceLease.Acquire(settings);
        token.ThrowIfCancellationRequested();
        if (original != null) ValidateChanges(original, settings, original == detected?.Config);
        else if (WorkspaceLayout.HasSettings(work) || Paths.HasEntries(work))
            throw new IOException("新工作区需要空资源目录，请保留原文件并选择其他位置。");
        Library.Save(settings);
        return Workspace.Load(work);
    }
    internal static void ValidateChanges(Workspace original, Workspace settings, bool canRelocate)
    {
        original.EnsureCurrent();
        var pending = Transaction.Read(original.Layout);
        if (original.Clients.SequenceEqual(settings.Clients)) return;
        if (pending != null || original.Layout.HasRecoveryFiles() != false)
            throw new IOException("请先完成已有更新，再修改客户端配置。");
        foreach (var (info, directory) in settings.ClientsInOrder)
        {
            var old = original.FindClientDirectory(info.Id);
            if (old == null || Paths.Equal(old, directory)) continue;
            if (!canRelocate) throw new IOException("请先重新识别此资源目录，再确认迁移后的游戏位置。");
            if (Native.DirectoryId(old) != null)
                throw new IOException($"{info.Name}原目录仍存在，不能直接更换：{old}");
            var config = Paths.ReadConfig(directory);
            if (!HasClientFiles(directory, info, false) || VersionOf(config).Length == 0 || !MatchesChannel(config, info)
                || settings.Game.Clients.Any(other => other != info && other.Executable == info.Executable && MatchesChannel(config, other)))
                throw new IOException($"无法确认{info.Name}的新位置，请用官方启动器核对渠道后选择包含游戏主程序的完整目录。");
        }
    }
}
