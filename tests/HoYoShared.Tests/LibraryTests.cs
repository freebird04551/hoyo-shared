using HoYoShared.Core;

internal static class LibraryTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
        string root = Path.Combine(temporaryRoot, "Library");
        string file = Path.Combine(root, "Index", "library.json");
        string existing = Path.Combine(root, "Existing"), missing = Path.Combine(root, "Deleted");
        Directory.CreateDirectory(existing);
        var live = new WorkspaceReference("starrail", existing);
        var deleted = new WorkspaceReference("genshin", missing);
        var original = new GameLibrary { SelectedGame = "genshin", Workspaces = [deleted, live] };
        Test("Loading an absent library does not create files", () => Library.Load(file).Workspaces.Count == 0 && !Directory.Exists(Path.GetDirectoryName(file)));
        Json.Write(file, original);
        var loaded = Library.Load(file);
        Test("Loading removes deleted workspace roots and persists the index", () => loaded.Workspaces.SequenceEqual([live]) && Json.Read<GameLibrary>(file)!.Workspaces.SequenceEqual([live]));
        Test("Removing the selected game's last workspace selects a remaining game", () => loaded.SelectedGame == "starrail");
        Test("Existing directories are retained even without configuration files", () => loaded.Workspaces.Contains(live) && Directory.Exists(existing));
        string unchanged = File.ReadAllText(file);
        DateTime stamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);
        _ = Library.Load(file);
        Test("A valid index is not rewritten during discovery", () => File.ReadAllText(file) == unchanged && File.GetLastWriteTimeUtc(file) == stamp);

        string disconnected = Enumerable.Range('D', 23).Select(x => (char)x + @":\").First(x => !DriveInfo.GetDrives().Any(d => d.Name.Equals(x, StringComparison.OrdinalIgnoreCase)));
        var offline = new WorkspaceReference("genshin", Path.Combine(disconnected, "HoYoShared", "Games", "Genshin"));
        Json.Write(file, original with { Workspaces = [offline, deleted, live] });
        loaded = Library.Load(file);
        Test("Unavailable drives retain their workspace and selected-game records", () => loaded.Workspaces.SequenceEqual([offline, live]) && loaded.SelectedGame == "genshin");

        Json.Write(file, original);
        using (var guard = new FileStream(Path.ChangeExtension(file, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            loaded = Library.Load(file);
            Test("Automatic cleanup defers while another window owns the index lock", () => loaded.Workspaces.SequenceEqual(original.Workspaces) && Json.Read<GameLibrary>(file)!.Workspaces.SequenceEqual(original.Workspaces));
            Json.Write(file, original with { Workspaces = [deleted, live, offline] });
        }
        loaded = Library.Load(file);
        Test("Deferred cleanup reads the writer's latest entries without losing additions", () => loaded.Workspaces.SequenceEqual([live, offline]));

        Json.Write(file, original);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            loaded = Library.Load(file);
            Test("An unwritable index remains readable and is not partially replaced", () => loaded.Workspaces.SequenceEqual(original.Workspaces)
                && Json.Read<GameLibrary>(file)!.Workspaces.SequenceEqual(original.Workspaces)
                && !Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.tmp").Any());
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
        Test("Cleanup resumes after index write access is restored", () => Library.Load(file).Workspaces.SequenceEqual([live]));

        Json.Write(file, original with { Workspaces = [deleted] });
        loaded = Library.Load(file);
        Test("Deleting the final workspace leaves an empty index with the default game", () => loaded.Workspaces.Count == 0 && loaded.SelectedGame == GameCatalog.All[0].Id && Json.Read<GameLibrary>(file)!.Workspaces.Count == 0);

        Json.Write(file, original with { Workspaces = [deleted] });
        var settings = Settings.Create(existing, "starrail", [new("cn", Path.Combine(root, "Client"))]);
        Library.Remember(settings, file);
        loaded = Json.Read<GameLibrary>(file)!;
        Test("Saving directories also prunes deleted records without recursively taking the lock", () => loaded.Workspaces.SequenceEqual([live]) && loaded.SelectedGame == "starrail");
        return passed;
    }
}
