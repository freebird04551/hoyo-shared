using System.Text.Json.Serialization;

namespace HoYoShared.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorkspaceReference([property: JsonRequired] string GameId, [property: JsonRequired] string Root);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GameLibrary
{
    public int Schema { get; init; } = 1;
    public string SelectedGame { get; init; } = "genshin";
    public List<WorkspaceReference> Workspaces { get; init; } = [];
}

public static class Library
{
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HoYoShared");
    public static string FilePath => Path.Combine(DirectoryPath, "library.json");
    public static GameLibrary Load() => Load(FilePath);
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
        if (library.Schema != 1)
            throw new IOException("此配置需要更新版本，请升级 HoYo Shared 后重试。");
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

    public static void ValidateOwnership(Settings settings) => ValidateOwnership(settings, Load().Workspaces);
    internal static void ValidateOwnership(Settings settings, IEnumerable<WorkspaceReference> workspaces)
    {
        var requested = settings.ClientsInOrder.Select(x => x.Directory).Concat([settings.SharedDir, settings.DataDir, settings.CacheDir, settings.BackupDir]).ToArray();
        foreach (var entry in workspaces.Where(x => !Paths.Equal(x.Root, settings.Root)))
        {
            if (!File.Exists(Path.Combine(entry.Root, "Data", "settings.json")))
                continue;
            var other = Settings.Load(entry.Root);
            var owned = other.ClientsInOrder.Select(x => x.Directory).Concat([other.SharedDir, other.DataDir, other.CacheDir, other.BackupDir]);
            if (requested.Any(path => owned.Any(existing => Paths.Inside(path, existing) || Paths.Inside(existing, path))))
                throw new IOException("目录已经由另一游戏工作区管理，请选择独立目录。");
        }
    }

    public static void Save(Settings settings) => Save(settings, FilePath);
    internal static void Save(Settings settings, string file)
    {
        using var guard = Lock(file);
        var library = RemoveMissing(Read(file));
        ValidateOwnership(settings, library.Workspaces);
        var entries = library.Workspaces.Where(x => !Paths.Equal(x.Root, settings.Root)).Append(new WorkspaceReference(settings.GameId, settings.Root)).ToList();
        Json.Write(file, library with { SelectedGame = settings.GameId, Workspaces = entries }, durable: true);
        try { Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings, durable: true); }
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
