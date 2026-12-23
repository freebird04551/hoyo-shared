using System.Text.Json;
using Microsoft.Win32;

namespace HoYoShared.Core;

public sealed record DiscoveryResult(string GameId, string WorkRoot, [property: System.Text.Json.Serialization.JsonIgnore] Workspace? Workspace,
    Dictionary<string, string> ClientDirectories, List<string> Notes)
{
    public bool ExistingProfile => Workspace != null;
}

public static class Discovery
{
    public static bool IsChannel(string path, ClientInfo client, bool partial = false) =>
        Directory.Exists(path) && HasClientFiles(path, client, partial) && MatchesChannel(Paths.ReadConfig(path), client, partial);

    static bool HasClientFiles(string path, ClientInfo client, bool partial)
    {
        bool executable = File.Exists(Path.Combine(path, client.Executable));
        if (partial && executable) return true;
        if (!partial && !executable) return false;
        return Directory.Exists(Path.Combine(path, client.DataDirectory));
    }
    internal static bool MatchesChannel(Dictionary<string, string> config, ClientInfo client, bool partial = false)
    {
        if (!partial && config.GetValueOrDefault("game_version", "").Length == 0) return false;
        string channel = config.GetValueOrDefault("channel", "");
        string cps = config.GetValueOrDefault("cps", "");
        string biz = config.GetValueOrDefault("game_biz", "");
        if (channel.Length > 0 && channel != client.Channel || biz.Length > 0 && biz != client.RecordBiz)
            return false;
        if (client.NeedsChannelSdk)
            return channel == client.Channel;
        if (cps.Equals("bilibili", StringComparison.OrdinalIgnoreCase))
            return false;
        bool hoyoverse = cps.Equals("hoyoverse", StringComparison.OrdinalIgnoreCase);
        return cps.Length == 0 || client.Overseas == hoyoverse;
    }

    public static DiscoveryResult Find(string? explicitRoot = null, string? gameId = null, CancellationToken token = default, bool suggestMoves = false)
    {
        token.ThrowIfCancellationRequested();
        return FindFrom(Workspace.OpenIfConfigured(explicitRoot), gameId, token, suggestMoves);
    }
    public static DiscoveryResult FindFrom(Workspace? specified, string? gameId, CancellationToken token = default, bool suggestMoves = false)
    {
        List<ClientPath> candidates = [];
        List<string> notes = [];
        List<Workspace> profiles = [];
        GameLibrary library;
        try { library = Library.Load(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        { library = new(); notes.Add("暂时无法读取保存的目录，将重新查找游戏。"); }
        var game = GameCatalog.Get(gameId ?? specified?.GameId ?? library.SelectedGame);
        if (specified?.GameId == game.Id) profiles.Add(specified);
        var firstPerFolder = game.Clients.DistinctBy(x => x.InstallationDirectory, StringComparer.OrdinalIgnoreCase).ToArray();
        void Root(string? path)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path) || !WorkspaceLayout.HasSettings(path) && !WorkspaceLayout.HasPreviousSettings(path))
                return;
            try
            {
                if (profiles.Any(x => Paths.Equal(x.Root, path))) return;
                var settings = Workspace.OpenIfConfigured(path);
                if (settings?.GameId == game.Id)
                    profiles.Add(settings);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.ComponentModel.Win32Exception)
            { notes.Add($"已跳过候选资源目录「{path}」：{e.Message}"); }
        }
        void Add(string? path, string source, ClientInfo? hint = null, bool launcher = false)
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(path)) return;
            try
            {
                string directory = Paths.Canonical(path);
                bool requireBiz = hint == null || launcher && !hint.InstallationDirectory.Equals(
                    Path.GetFileName(path.TrimEnd('\\', '/')), StringComparison.OrdinalIgnoreCase);
                Dictionary<string, string>? config = null;
                foreach (var client in game.Clients)
                {
                    if (hint != null && client.Id != hint.Id) continue;
                    if (candidates.Any(x => x.Id == client.Id && Paths.Equal(x.Directory, directory))) continue;
                    if (!HasClientFiles(directory, client, true)) continue;
                    config ??= Paths.ReadConfig(directory);
                    // Regional BH3 clients need a local biz unless the channel or launcher folder identifies them.
                    if (requireBiz && client.LocalBiz is { } biz && config.GetValueOrDefault("game_biz") != biz) continue;
                    if (MatchesChannel(config, client, true)) candidates.Add(new(client.Id, directory));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
            { notes.Add(source + "：无法检查目录。"); }
        }
        foreach (string root in library.RecentRoots(game.Id)) Root(root);
        string executableDirectory = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)!;
        Root(executableDirectory);
        Root(Path.GetDirectoryName(executableDirectory));
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var group in game.Clients.GroupBy(client => client.LauncherRecord))
        {
            string file = Path.Combine(appData, group.Key);
            if (!File.Exists(file)) continue;
            var records = new LauncherRecords(file);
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
                    if (uninstall == null)
                        continue;
                    foreach (string key in uninstall.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        using var item = uninstall.OpenSubKey(key);
                        string name = item?.GetValue("DisplayName") as string ?? "";
                        if (!registryNames.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (item?.GetValue("InstallLocation") is not string location || !Directory.Exists(location))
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
        var paths = game.Clients.ToDictionary(x => x.Id, x => config?.Clients.FirstOrDefault(c => c.Id == x.Id)?.Directory
            ?? candidates.FirstOrDefault(c => c.Id == x.Id)?.Directory ?? "");
        if (suggestMoves && config != null && config.Layout.HasRecoveryFiles() == false)
            foreach (var (info, directory) in config.ClientsInOrder)
            {
                if (Directory.Exists(directory)) continue;
                var found = candidates.Where(x => x.Id == info.Id && HasClientFiles(x.Directory, info, false)).ToArray();
                if (found.Length == 1) paths[info.Id] = found[0].Directory;
                notes.Add($"{info.Name}原目录未找到：{directory}。" + (found.Length == 1
                    ? $"候选目录：{paths[info.Id]}。请核对后保存。" : "如已迁移，请手动选择新目录后保存。"));
            }
        if (candidates.Count == 0)
            notes.Add("未找到此游戏的安装目录，可手动选择；至少需要一个完整客户端。");
        return new(game.Id, work, config, paths, notes.Distinct().ToList());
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
        Workspace settings;
        var original = Workspace.OpenIfConfigured(work);
        if (detected is { } page && page.Root.Length > 0 && Paths.Equal(work, page.Root))
        {
            if ((page.Config == null) != (original == null))
                throw new IOException("工作区配置已变化，请重新识别后重试。");
            original = page.Config; // EnsureCurrent below checks the displayed snapshot under the lease.
        }
        if (original != null)
        {
            if (original.GameId != game.Id || !Paths.Equal(original.Root, work))
                throw new IOException("此资源目录属于另一款游戏。");
            settings = new Workspace(work, original.Config with { Clients = clients });
        }
        else
        {
            if (clients.Count == 0)
                throw new IOException("请至少选择一个客户端。");
            if (!clients.Any(x => IsChannel(x.Directory, game.Client(x.Id))))
                throw new IOException("至少需要一份已完整安装的游戏。");
            settings = Workspace.Create(work, game.Id, clients);
        }
        token.ThrowIfCancellationRequested();
        foreach (var (info, directory) in settings.ClientsInOrder)
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any()
                && !IsChannel(directory, info, true))
                throw new IOException("所选目录与游戏或渠道不匹配：" + info.Id);
        using var guard = WorkspaceLease.Acquire(settings);
        token.ThrowIfCancellationRequested();
        if (original != null) ValidateChanges(original, settings, original == detected?.Config);
        else if (WorkspaceLayout.HasSettings(work) || Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any())
            throw new IOException("新工作区需要空资源目录，请保留原文件并选择其他位置。");
        Library.Save(settings);
        return Workspace.Load(work);
    }
    internal static void ValidateChanges(Workspace original, Workspace settings, bool canRelocate)
    {
        original.EnsureCurrent();
        var pending = Transaction.Read(original.Layout);
        using var patches = new SharedPatches(original);
        patches.ValidateJournal(pending?.Id);
        if (original.Clients.SequenceEqual(settings.Clients)) return;
        if (pending != null || original.Layout.HasRecoveryFiles() != false)
            throw new IOException("请先完成已有更新，再修改客户端配置。");
        foreach (var (info, directory) in settings.ClientsInOrder)
        {
            var old = original.Clients.FirstOrDefault(x => x.Id == info.Id);
            if (old == null || Paths.Equal(old.Directory, directory)) continue;
            if (!canRelocate) throw new IOException("请先重新识别此资源目录，再确认迁移后的游戏位置。");
            if (Native.DirectoryId(old.Directory) != null)
                throw new IOException($"{info.Name}原目录仍存在，不能直接更换：{old.Directory}");
            var config = Paths.ReadConfig(directory);
            if (!HasClientFiles(directory, info, false) || !MatchesChannel(config, info)
                || settings.Game.Clients.Any(other => other != info && other.Executable == info.Executable && MatchesChannel(config, other)))
                throw new IOException($"无法确认{info.Name}的新位置，请用官方启动器核对渠道后选择包含游戏主程序的完整目录。");
        }
    }
}
