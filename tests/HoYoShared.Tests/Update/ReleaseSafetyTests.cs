using System.Security.AccessControl;
using HoYoShared.Core;

internal static class ReleaseSafetyTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "ReleaseSafety");
        string tree = Path.Combine(root, "cleanup"), child = Path.Combine(tree, "sub"), outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(child);
        Directory.CreateDirectory(outside);
        string sentinel = Path.Combine(outside, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        bool linked = false;
        try
        {
            bool failed = TestRun.FailsWith<IOException>(() => Paths.DeleteTree(tree, root, progress: message =>
            {
                if (message != "检查清理目录：" + child) return;
                Directory.Move(child, child + ".saved");
                TestDirectory.CreateJunction(child, outside);
                linked = true;
            }));
            tests.Check("A junction substituted during cleanup cannot redirect deletion",
                failed && linked && File.ReadAllText(sentinel) == "keep");
        }
        finally { if (linked) Directory.Delete(child); }
        string replaced = Directory.CreateDirectory(Path.Combine(tree, "replaced")).FullName;
        string original = Path.Combine(tree, "untouched.txt");
        File.WriteAllText(original, "untouched");
        tests.Check("Cleanup validates all directory identities again before removing the first file",
            TestRun.FailsWith<IOException>(() => Paths.DeleteTree(tree, root, default, null, Native.DirectoryId(tree), () =>
            {
                Directory.Move(replaced, Path.Combine(outside, "prior"));
                Directory.CreateDirectory(replaced);
            })) && File.ReadAllText(original) == "untouched");
        string victim = Path.Combine(tree, "victim.txt");
        File.WriteAllText(victim, "owned");
        tests.Check("Cleanup rejects a new file at a previously checked name",
            TestRun.FailsWith<IOException>(() => Paths.DeleteTree(tree, root, progress: message =>
            {
                if (message != "检查清理目录：" + victim) return;
                File.Move(victim, Path.Combine(outside, "original.txt"));
                File.WriteAllText(victim, "replacement");
            })) && File.ReadAllText(victim) == "replacement");
        tests.Check("Cleanup normalizes parent traversal before checking the allowed directory",
            TestRun.FailsWith<IOException>(() => Paths.DeleteTree(Path.Combine(tree, ".."), tree))
            && File.ReadAllText(sentinel) == "keep");
        string backup = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
        string single = Path.Combine(backup, "single"), multiple = Path.Combine(backup, "multiple");
        File.WriteAllText(single, "runtime");
        Native.Link(sentinel, multiple);
        string linkSource = Path.Combine(backup, "original"), late = Path.Combine(outside, "late");
        File.WriteAllText(linkSource, "before");
        var retired = new List<string>();
        Paths.DeleteTree(backup, root, default, null, Native.DirectoryId(backup), () => Native.Link(linkSource, late),
            (file, id, shared, inventory) =>
            {
                if (inventory != null)
                {
                    if (file == single)
                        tests.Check("Backup inventory holds the identified file against writes",
                            Native.Stamp(inventory).Id == id && TestFixtures.WriterBlocked(file));
                    return;
                }
                if (shared) retired.Add(file);
                Native.DeleteName(file, id);
            });
        tests.Check("Only a multi-link backup requests digest transfer", retired.SequenceEqual([multiple])
            && !Directory.Exists(backup) && File.ReadAllText(sentinel) == "keep");
        tests.Check("A new hard link after inventory survives removal of the original backup name",
            !Directory.Exists(backup) && File.ReadAllText(late) == "before");

        var settings = TestFixtures.Workspace(root, "genshin", "cn", "global");
        foreach (var client in settings.Clients) Directory.CreateDirectory(client.Directory);
        foreach (string folder in new[] { settings.CacheDir, settings.DataDir, settings.SharedDir, settings.BackupDir }) Directory.CreateDirectory(folder);
        foreach (var invalid in new[] { settings.Config with { Languages = null! }, settings.Config with { Clients = null! },
            settings.Config with { GameId = null! }, settings.Config with { Languages = [] } })
            tests.Check("Incomplete settings fail with a readable configuration error", TestRun.FailsWith<IOException>(() => _ = new Workspace(root, invalid)));
        string index = Path.Combine(root, "BadLibrary", "library.json");
        foreach (string json in new[] { "null", "{\"workspaces\":null}", "{\"workspaces\":[null]}", "{\"workspaces\":[{\"root\":\"E:\\\\Game\"}]}", "{\"selected_game\":\"unknown\"}", "{broken" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(index)!);
            File.WriteAllText(index, json);
            tests.Check("Malformed library records are rejected without overwriting the source", TestRun.FailsWith<IOException>(() => Library.Load(index)) && File.ReadAllText(index) == json);
        }
        Preflight.Check(settings, default, _ => { });
        tests.Check("Permission probes leave no files in game or management folders", !Directory.EnumerateDirectories(root, ".hoyo-preflight-*", SearchOption.AllDirectories).Any());
        var clientDirectory = new DirectoryInfo(settings.Clients[0].Directory);
        var restore = TestDirectory.DenyAccess(clientDirectory.GetAccessControl(), clientDirectory.SetAccessControl,
            FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles);
        try
        {
            using var source = new CountingSource(settings.Game);
            using var engine = TestFixtures.CreateIdleEngine(settings, source);
            tests.Check("A real directory access denial stops an update before any network request",
                await TestRun.FailsWithAsync(engine.Update, error => error is IOException) && source.Calls == 0);
        }
        finally { restore(); }

        string old = Path.Combine(root, "readonly-old"), alias = Path.Combine(root, "readonly-alias"), replacement = Path.Combine(root, "replacement");
        File.WriteAllText(old, "old"); File.WriteAllText(replacement, "new"); Native.Link(old, alias);
        File.SetAttributes(old, FileAttributes.ReadOnly);
        try
        {
            Native.Link(replacement, alias);
            tests.Check("Sharing can replace a read-only destination without changing its surviving original links", File.ReadAllText(old) == "old"
                && File.GetAttributes(old).HasFlag(FileAttributes.ReadOnly) && Native.Stat(alias).Id == Native.Stat(replacement).Id);
            File.SetAttributes(replacement, FileAttributes.ReadOnly);
            string input = Path.Combine(root, "copy-input"); File.WriteAllText(input, "independent replacement");
            Native.Copy(input, alias);
            tests.Check("Copying over a read-only destination preserves other links", File.ReadAllText(alias) == "independent replacement"
                && File.ReadAllText(replacement) == "new" && File.GetAttributes(replacement).HasFlag(FileAttributes.ReadOnly) && Native.Stat(alias).Links == 1);
        }
        finally { File.SetAttributes(old, FileAttributes.Normal); File.SetAttributes(replacement, FileAttributes.Normal); }
        return tests.Passed;
    }
}
