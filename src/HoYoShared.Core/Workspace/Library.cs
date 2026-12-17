using System.Text.Json.Serialization;

namespace HoYoShared.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorkspaceReference([property: JsonRequired] string GameId, [property: JsonRequired] string Root);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GameLibrary
{
    [JsonRequired] public string SelectedGame { get; init; } = "genshin";
    [JsonRequired] public List<WorkspaceReference> Workspaces { get; init; } = [];

    // Save appends each workspace, including when an existing one is saved again.
    internal IEnumerable<string> RecentRoots(string gameId) =>
        Workspaces.Where(x => x.GameId == gameId).Select(x => x.Root).Reverse();
}

public static class Library
{
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HoYoShared");
    static string PreviousIndex => Path.Combine(DirectoryPath, "library.json");
    public static string FilePath => Path.Combine(DirectoryPath, "library-v4.json");
    public static GameLibrary Load() => Load(FilePath);
    public static bool Manages(string path) => Paths.Inside(path, DirectoryPath) ||
        Read(FilePath).Workspaces.Any(entry => OwnedPaths(entry).Any(root => Paths.Inside(path, root)));

    static IEnumerable<string> OwnedPaths(WorkspaceReference entry)
    {
        yield return entry.Root;
        if (WorkspaceLayout.HasSettings(entry.Root))
        {
            foreach (var client in Workspace.Load(entry.Root).Clients) yield return client.Directory;
            yield break;
        }
        // Without settings even external clients cannot safely be ruled out.
        var layout = new WorkspaceLayout(entry.Root, GameCatalog.Get(entry.GameId));
        Native.IsReparsePoint(layout.TransactionFile, out bool pending);
        if (pending || Native.DirectoryId(layout.Patches) != null && Directory.EnumerateFileSystemEntries(layout.Patches).Any())
            throw new IOException("已登记的工作区缺少配置且有待恢复记录，请先恢复设置：" + entry.Root);
    }
    internal static GameLibrary Load(string file)
    {
        var library = Read(file);
        if (!library.Workspaces.Any(x => MissingDirectory(x.Root)))
            return library;
        FileStream guard;
        try { guard = Lock(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return library; }
        using (guard)
        {
            // Another window may have saved a workspace since the initial read.
            library = Read(file);
            var cleaned = RemoveMissing(library);
            if (!ReferenceEquals(library, cleaned))
            {
                try { Json.Write(file, cleaned); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return library; }
            }
            return cleaned;
        }
    }
    static GameLibrary Read(string file)
    {
        if (!File.Exists(file)) return new();
        GameLibrary library;
        try { library = Json.Read<GameLibrary>(file) ?? throw new IOException("保存的资源目录记录为空，请按使用说明恢复目录记录。"); }
        catch (System.Text.Json.JsonException error) { throw new IOException("保存的资源目录记录无法读取，请按使用说明恢复目录记录。", error); }
        if (!GameCatalog.All.Any(x => x.Id == library.SelectedGame) || library.Workspaces == null
            || library.Workspaces.Any(x => x == null || !GameCatalog.All.Any(game => game.Id == x.GameId)
                || string.IsNullOrWhiteSpace(x.Root) || !Path.IsPathFullyQualified(x.Root)))
            throw new IOException("保存的资源目录记录不完整，请按使用说明恢复目录记录。");
        return library;
    }
    static GameLibrary RemoveMissing(GameLibrary library)
    {
        var remaining = library.Workspaces.Where(x => !MissingDirectory(x.Root)).ToList();
        if (remaining.Count == library.Workspaces.Count)
            return library;
        bool selectedRemoved = library.Workspaces.Any(x => x.GameId == library.SelectedGame)
            && !remaining.Any(x => x.GameId == library.SelectedGame);
        return library with
        {
            Workspaces = remaining,
            SelectedGame = selectedRemoved ? remaining.FirstOrDefault()?.GameId ?? GameCatalog.All[0].Id : library.SelectedGame
        };
    }
    static bool MissingDirectory(string root)
    {
        try
        {
            string? drive = Path.GetPathRoot(root);
            if (drive is not { Length: 3 } || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || drive[2] != '\\')
                return false;
            try { _ = File.GetAttributes(root); return false; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // A disconnected disk is not evidence that its workspace was deleted.
                return Directory.Exists(drive) && new DriveInfo(drive).IsReady;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }
    static FileStream Lock(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return new FileStream(Path.ChangeExtension(file, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static void ValidateOwnership(Workspace settings)
    {
        RejectPendingPreviousUpdate(settings, PreviousIndex);
        ValidateOwnership(settings, Read(FilePath).Workspaces);
    }

    // Only inspect root references for pending writes. Never load, prune or register an old profile.
    internal static void RejectPendingPreviousUpdate(Workspace workspace, string oldIndex)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in workspace.Clients)
        {
            roots.Add(Path.GetDirectoryName(client.Directory)!);
            roots.Add(Path.Combine(Path.GetPathRoot(client.Directory)!, "HoYoShared", "Games", workspace.Game.DirectoryName));
        }
        if (File.Exists(oldIndex))
        {
            try
            {
                var index = Json.Read<System.Text.Json.JsonElement>(oldIndex);
                if (index.TryGetProperty("workspaces", out var entries))
                    foreach (var entry in entries.EnumerateArray())
                        if (entry.GetProperty("game_id").GetString() == workspace.GameId &&
                            entry.GetProperty("root").GetString() is { } root && Path.IsPathFullyQualified(root))
                            roots.Add(root);
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
            { throw new IOException("旧游戏库索引无法检查，请确认旧更新已完成并备份旧索引。", e); }
        }
        foreach (string root in roots)
        {
            if (!WorkspaceLayout.HasPreviousSettings(root)) continue;
            var layout = new WorkspaceLayout(root, workspace.Game);
            if (File.Exists(layout.TransactionFile) || File.Exists(layout.PatchJournal))
                throw new IOException("发现未完成的旧版更新，请先使用原版本恢复，再配置新版工作区。");
        }
    }

    internal static void ValidateOwnership(Workspace settings, IEnumerable<WorkspaceReference> workspaces)
    {
        var requested = settings.Clients.Select(x => x.Directory).Append(settings.Root).ToArray();
        foreach (var entry in workspaces.Where(x => !Paths.Equal(x.Root, settings.Root)))
        {
            if (OwnedPaths(entry).Any(existing => requested.Any(path => Paths.Inside(path, existing) || Paths.Inside(existing, path))))
                throw new IOException("目录已经由另一游戏工作区管理，请选择独立目录。");
        }
    }

    internal static void Save(Workspace settings)
    {
        RejectPendingPreviousUpdate(settings, PreviousIndex);
        Save(settings, FilePath);
    }
    internal static void Save(Workspace settings, string file)
    {
        using var guard = Lock(file);
        var library = RemoveMissing(Read(file));
        ValidateOwnership(settings, library.Workspaces);
        var entries = library.Workspaces.Where(x => !Paths.Equal(x.Root, settings.Root)).Append(new WorkspaceReference(settings.GameId, settings.Root)).ToList();
        Json.Write(file, library with { SelectedGame = settings.GameId, Workspaces = entries }, durable: true);
        try { Json.Write(settings.Layout.ConfigFile, settings.Config, durable: true); }
        catch (Exception saveError)
        {
            // Index first: a crash can leave a missing configuration, never an
            // unregistered valid configuration that bypasses ownership checks.
            try { Json.Write(file, library, durable: true); }
            catch (Exception rollbackError) { throw new IOException("目录配置未能保存，目录记录回写失败。请重新识别后重试。", new AggregateException(saveError, rollbackError)); }
            throw;
        }
    }
}
