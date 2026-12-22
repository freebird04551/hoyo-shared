using HoYoShared.Core;

internal static class LibraryTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "Library");
        string file = Path.Combine(root, "Index", "library.json");
        string existing = Path.Combine(root, "Existing"), missing = Path.Combine(root, "Deleted");
        Directory.CreateDirectory(existing);
        var live = new WorkspaceReference("starrail", existing);
        var deleted = new WorkspaceReference("genshin", missing);
        var original = new GameLibrary { SelectedGame = "genshin", Workspaces = [deleted, live] };
        tests.Check("Loading an absent library does not create files", Library.Load(file).Workspaces.Count == 0 && !Directory.Exists(Path.GetDirectoryName(file)));
        Json.Write(file, original);
        var loaded = Library.Load(file);
        tests.Check("Loading removes deleted workspace roots and persists the index", loaded.Workspaces.SequenceEqual([live]) && Json.Read<GameLibrary>(file)!.Workspaces.SequenceEqual([live]));
        tests.Check("Removing the selected game's last workspace selects a remaining game", loaded.SelectedGame == "starrail");
        tests.Check("Existing directories are retained even without configuration files", loaded.Workspaces.Contains(live) && Directory.Exists(existing));
        string unchanged = File.ReadAllText(file);
        DateTime stamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);
        _ = Library.Load(file);
        tests.Check("A valid index is not rewritten during discovery", File.ReadAllText(file) == unchanged && File.GetLastWriteTimeUtc(file) == stamp);

        string disconnected = Enumerable.Range('D', 23).Select(x => (char)x + @":\").First(x => !DriveInfo.GetDrives().Any(d => d.Name.Equals(x, StringComparison.OrdinalIgnoreCase)));
        var offline = new WorkspaceReference("genshin", Path.Combine(disconnected, "HoYoShared", "Games", "Genshin"));
        Json.Write(file, original with { Workspaces = [offline, deleted, live] });
        loaded = Library.Load(file);
        tests.Check("Unavailable drives retain their workspace and selected-game records", loaded.Workspaces.SequenceEqual([offline, live]) && loaded.SelectedGame == "genshin");

        Json.Write(file, original);
        using (var guard = new FileStream(Path.ChangeExtension(file, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            loaded = Library.Load(file);
            tests.Check("Automatic cleanup defers while another window owns the index lock", loaded.Workspaces.SequenceEqual(original.Workspaces) && Json.Read<GameLibrary>(file)!.Workspaces.SequenceEqual(original.Workspaces));
            Json.Write(file, original with { Workspaces = [deleted, live, offline] });
        }
        loaded = Library.Load(file);
        tests.Check("Deferred cleanup reads the writer's latest entries without losing additions", loaded.Workspaces.SequenceEqual([live, offline]));

        Json.Write(file, original);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            loaded = Library.Load(file);
            tests.Check("An unwritable index remains readable and is not partially replaced", loaded.Workspaces.SequenceEqual(original.Workspaces)
                && Json.Read<GameLibrary>(file)!.Workspaces.SequenceEqual(original.Workspaces)
                && !Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.tmp").Any());
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
        tests.Check("Cleanup resumes after index write access is restored", Library.Load(file).Workspaces.SequenceEqual([live]));

        Json.Write(file, original with { Workspaces = [deleted] });
        loaded = Library.Load(file);
        tests.Check("Deleting the final workspace leaves an empty index with the default game", loaded.Workspaces.Count == 0 && loaded.SelectedGame == GameCatalog.All[0].Id && Json.Read<GameLibrary>(file)!.Workspaces.Count == 0);

        Json.Write(file, original with { Workspaces = [deleted] });
        var settings = Workspace.Create(existing, "starrail", [new("cn", Path.Combine(root, "Client"))]);
        Library.Save(settings, file);
        loaded = Json.Read<GameLibrary>(file)!;
        tests.Check("Saving directories also prunes deleted records without recursively taking the lock", loaded.Workspaces.SequenceEqual([live]) && loaded.SelectedGame == "starrail");
        var second = Workspace.Create(Path.Combine(root, "Second"), "starrail", [new("cn", Path.Combine(root, "OtherClient"))]);
        Library.Save(second, file);
        tests.Check("Existing indexes prefer the most recently saved workspace of the requested game",
            Library.Load(file).RecentRoots("starrail").SequenceEqual([second.Root, settings.Root]));
        Library.Save(settings, file);
        tests.Check("Saving the first workspace again makes it preferred without duplicating it",
            Library.Load(file).RecentRoots("starrail").SequenceEqual([settings.Root, second.Root]));
        string target = Directory.CreateDirectory(Path.Combine(root, "Moved")).FullName, old = settings.ClientDirectory("cn");
        var moved = Workspace.Create(existing, settings.GameId, [new("cn", target)]);
        bool Blocked(bool displayed = true) => TestRun.FailsWith<IOException>(() => Discovery.ValidateChanges(settings, moved, displayed));
        tests.Check("An empty replacement cannot claim a missing client", Blocked());
        TestFixtures.InitializeClients(moved, "1.0");
        string exe = Path.Combine(target, moved.Game.Client("cn").Executable), alias = Path.Combine(root, "retained-link");
        File.WriteAllText(exe, "client");
        string id = Native.Stat(exe).Id;
        Native.LinkVerified(exe, alias, id);
        tests.Check("Ambiguous regional identifiers cannot claim a moved client", Blocked());
        File.WriteAllText(Path.Combine(target, "config.ini"), "[General]\ngame_version=1.0\nchannel=14");
        tests.Check("A replacement from another channel is rejected", Blocked());
        TestFixtures.InitializeClients(moved, "1.0", includeCps: true);
        Directory.CreateDirectory(old);
        tests.Check("An existing original directory prevents reassignment", Blocked());
        Directory.Delete(old);
        foreach (string marker in new[] { settings.Layout.TransactionFile, settings.Layout.PatchJournal })
        {
            FixtureBytes.Write(marker, "keep");
            tests.Check("Recovery evidence blocks relocation of " + Path.GetFileName(marker),
                Blocked() && File.ReadAllText(marker) == "keep" && Workspace.Load(existing).ClientDirectory("cn") == old);
            File.Delete(marker);
        }
        tests.Check("Relocation requires the displayed workspace", Blocked(displayed: false));
        Discovery.ValidateChanges(settings, moved, true);
        Library.Save(moved, file);
        tests.Check("A sole relocated client keeps its physical files", Workspace.Load(existing).ClientDirectory("cn") == target
            && Native.Stat(exe).Id == id && Native.Stat(alias).Id == id && !Directory.Exists(old));
        return tests.Passed;
    }
}
