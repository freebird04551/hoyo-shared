namespace HoYoShared.Core;

public sealed record WorkspaceReference(string GameId, string Root);
public sealed record GameLibrary
{
    public int Schema { get; init; } = 1;
    public string SelectedGame { get; init; } = "genshin";
    public string ManagerExecutable { get; init; } = "";
    public List<WorkspaceReference> Workspaces { get; init; } = [];
}

public static class Library
{
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HoYoShared");
    public static string FilePath => Path.Combine(DirectoryPath, "library.json");
    public static string LegacyProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GenshinShared", "profile.json");
    public static GameLibrary Load()
    {
        var library = Json.Read<GameLibrary>(FilePath) ?? new();
        if (library.Schema != 1)
            throw new IOException("游戏库版本暂不支持，请更新管理器。");
        return library;
    }

    public static void ValidateOwnership(Settings settings) => ValidateOwnership(settings, Load().Workspaces);
    internal static void ValidateOwnership(Settings settings, IEnumerable<WorkspaceReference> workspaces)
    {
        foreach (var entry in workspaces.Where(x => !Paths.Equal(x.Root, settings.Root)))
        {
            if (!File.Exists(Path.Combine(entry.Root, "Data", "settings.json")))
                continue;
            var other = Settings.Load(entry.Root);
            var owned = other.ConfiguredClients.Select(x => x.Directory).Concat([other.SharedDir, other.DataDir, other.CacheDir, other.BackupDir]);
            var requested = settings.ConfiguredClients.Select(x => x.Directory).Concat([settings.SharedDir, settings.DataDir, settings.CacheDir, settings.BackupDir]);
            if (requested.Any(path => owned.Any(existing => Paths.Inside(path, existing) || Paths.Inside(existing, path))))
                throw new IOException("目录已经由另一游戏工作区管理，请选择独立目录。");
        }
    }

    public static void Remember(Settings settings)
    {
        Directory.CreateDirectory(DirectoryPath);
        using var guard = new FileStream(Path.Combine(DirectoryPath, "library.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var library = Load();
        ValidateOwnership(settings, library.Workspaces);
        var entries = library.Workspaces.Where(x => !Paths.Equal(x.Root, settings.Root)).Append(new WorkspaceReference(settings.GameId, settings.Root)).ToList();
        Json.Write(FilePath, library with { SelectedGame = settings.GameId, Workspaces = entries });
    }

    public static string ManagerExecutable
    {
        get
        {
            string path = Load().ManagerExecutable;
            if (path.Length == 0)
                return Path.Combine(DirectoryPath, "Manager", "HoYoShared.exe");
            if (!Path.IsPathFullyQualified(path) || !Path.GetFileName(path).Equals("HoYoShared.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("管理器安装路径无效。");
            return path;
        }
    }
}
