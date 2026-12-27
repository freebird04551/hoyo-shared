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
    public static string FilePath => Path.Combine(DirectoryPath, "library-v4.json");
    public static GameLibrary Load() => Load(FilePath);
    public static bool Manages(string path) => Paths.Inside(path, DirectoryPath) ||
        Read(FilePath).Workspaces.Any(entry => OwnedPaths(entry).Any(root => Paths.Inside(path, root)));

    static IEnumerable<string> OwnedPaths(WorkspaceReference entry)
    {
        yield return entry.Root;
        if (WorkspaceLayout.HasSettings(entry.Root))
            foreach (var directory in Workspace.Load(entry.Root).ClientDirectories) yield return directory;
        else
        {
            Native.IsReparsePoint(new WorkspaceLayout(entry.Root).TransactionFile, out bool pending);
            if (pending) throw new IOException("已登记的工作区缺少配置且有待恢复记录，请先恢复设置：" + entry.Root);
        }
    }
    internal static GameLibrary Load(string file)
    {
        var library = Read(file);
        if (!library.Workspaces.Exists(x => MissingDirectory(x.Root))) return library;
        FileStream guard;
        try { guard = Lock(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return library; }
        using (guard)
        {
            // Another window may have saved a workspace since the initial read.
            library = Read(file);
            var cleaned = RemoveMissing(library);
            if (ReferenceEquals(library, cleaned)) return library;
            try { Json.Write(file, cleaned); return cleaned; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return library; }
        }
    }
    static GameLibrary Read(string file)
    {
        if (!File.Exists(file)) return new();
        GameLibrary library;
        try { library = Json.Read<GameLibrary>(file) ?? throw new IOException("保存的资源目录记录为空，请按使用说明恢复目录记录。"); }
        catch (JsonException error) { throw new IOException("保存的资源目录记录无法读取，请按使用说明恢复目录记录。", error); }
        static bool Known(string id) => GameCatalog.All.Any(game => game.Id == id);
        if (!Known(library.SelectedGame) || library.Workspaces == null
            || library.Workspaces.Any(x => x == null || !Known(x.GameId) || !Path.IsPathFullyQualified(x.Root.AsSpan())))
            throw new IOException("保存的资源目录记录不完整，请按使用说明恢复目录记录。");
        return library;
    }
    static GameLibrary RemoveMissing(GameLibrary library)
    {
        var remaining = library.Workspaces.FindAll(x => !MissingDirectory(x.Root));
        if (remaining.Count == library.Workspaces.Count) return library;
        Predicate<WorkspaceReference> selected = x => x.GameId == library.SelectedGame;
        bool selectedRemoved = library.Workspaces.Exists(selected) && !remaining.Exists(selected);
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
            if (drive is not [var letter, ':', '\\'] || !char.IsAsciiLetter(letter)) return false;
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

    internal static void EnsureCurrentOwner(Workspace settings)
    {
        settings.EnsureCurrent();
        ValidateOwnership(settings, Read(FilePath).Workspaces);
    }

    internal static void ValidateOwnership(Workspace settings, IEnumerable<WorkspaceReference> workspaces)
    {
        var requested = settings.OwnedDirectories.ToArray();
        foreach (var entry in workspaces)
            if (!Paths.Equal(entry.Root, settings.Root) && OwnedPaths(entry).Any(existing => requested.Any(path => Paths.Overlap(path, existing))))
                throw new IOException("目录已经由另一游戏工作区管理，请选择独立目录。");
    }

    internal static void Save(Workspace settings) => Save(settings, FilePath);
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
