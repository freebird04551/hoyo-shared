using HoYoShared.Core;
using static TestRun;

internal static class LocalResourceTests
{
    public static async Task<int> RunAsync(string root)
    {
        var tests = new TestRun();
        var (bytes, entry) = TestFixtures.LocalResource();
        string md5 = entry.Md5;
        var settings = TestFixtures.Workspace(root, "genshin", "global", "cn");
        foreach (var p in new[] { settings.ClientDirectory("global"), settings.ClientDirectory("cn"), settings.DataDir, settings.CacheDir, settings.SharedDir, settings.BackupDir })
            Directory.CreateDirectory(p);
        tests.Run("Same NTFS volume configuration", settings.Validate);
        tests.Check("Reject overlapping configuration", FailsWith(() => new Workspace(settings.Root, settings.Config with { Clients = [new("cn", settings.ClientDirectory("global")), new("global", settings.ClientDirectory("global"))] }).Validate()));
        string source = Path.Combine(root, "source.dat"), linked = Path.Combine(root, "linked.dat");
        File.WriteAllBytes(source, bytes);
        tests.Run("Native hardlink identity", () => { Native.Link(source, linked); Assert(Native.Stat(source).Id == Native.Stat(linked).Id && Native.Stat(source).Links == 2); });
        tests.Run("Atomic copy never mutates linked inode", () => { string other = Path.Combine(root, "other.dat"); File.WriteAllText(other, "replacement"); Native.Copy(other, linked); Assert(File.ReadAllBytes(source).SequenceEqual(bytes) && Native.Stat(source).Id != Native.Stat(linked).Id); });
        tests.Run("Owned backup cleanup preserves read-only surviving links", () =>
        {
            string backup = Path.Combine(root, "ReadonlyBackup");
            Directory.CreateDirectory(backup);
            string retained = Path.Combine(root, "retained-readonly.dat");
            File.WriteAllBytes(retained, bytes);
            Native.Link(retained, Path.Combine(backup, "old.dat"));
            File.SetAttributes(retained, FileAttributes.ReadOnly);
            try
            { Paths.DeleteTree(backup, root); Assert(File.ReadAllBytes(retained).SequenceEqual(bytes) && (File.GetAttributes(retained) & FileAttributes.ReadOnly) != 0 && Native.Stat(retained).Links == 1); }
            finally { File.SetAttributes(retained, FileAttributes.Normal); }
        });
        using (var first = WorkspaceLease.Acquire(settings))
            tests.Check("Lock excludes second manager", FailsWith(() => { using var second = WorkspaceLease.Acquire(settings); }));
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        TestFixtures.IndexAll(index, new()
        {
            Entries = [entry with { Name = "source.dat" }]
        }, root);
        tests.Check("Local verified chunk index", index[(md5, bytes.Length)].Single().Path == source);
        using (var engine = TestFixtures.CreateIdleEngine(settings))
        {
            string dest = Path.Combine(root, "rebuilt.dat");
            await engine.RebuildStandalone(entry, dest, index);
            tests.Check("Reconstruct from local chunks without network", File.ReadAllBytes(dest).SequenceEqual(bytes));
            Directory.CreateDirectory(Path.Combine(settings.CacheDir, "chunks"));
            File.WriteAllBytes(Path.Combine(settings.CacheDir, "chunks", md5 + ".chunk"), bytes);
            string cached = Path.Combine(root, "cached.dat");
            await engine.RebuildStandalone(entry, cached, []);
            tests.Check("Verified cached chunks without network", File.ReadAllBytes(cached).SequenceEqual(bytes));
            tests.Check("Final file checksum rejects corrupt reconstruction", await FailsWithAsync(() => engine.RebuildStandalone(entry with { Md5 = new string('0', 32) }, Path.Combine(root, "bad.dat"), index)));
            tests.Check("Failed reconstruction removes temporary file", !File.Exists(Path.Combine(root, "bad.dat.hoyo-part")));
            tests.Run("Cache cleaner removes owned partial data and preserves unrelated files", () =>
            {
                string unknown = Path.Combine(settings.CacheDir, "chunks", "keep.txt");
                File.WriteAllText(unknown, "keep");
                Assert(engine.ClearCache().RemovedBytes >= bytes.Length && File.Exists(unknown)
                && !Paths.Files(Path.Combine(settings.CacheDir, "rebuild")).Any(path => path.EndsWith(".data")));
            });
            foreach (var client in settings.Clients)
                File.WriteAllText(Path.Combine(client.Directory, "old.txt"), client.Id);
            var tx = TestFixtures.InterruptSwitch(settings);
            engine.Transactions.Recover();
            tests.Check("Crash between directory renames rolls both clients back", tx.Items.All(item =>
                File.ReadAllText(Path.Combine(item.Root, "old.txt")) == item.Region && Directory.Exists(item.Stage)));
            Json.Write(settings.Layout.TransactionFile, tx with { Items = [tx.Items[0] with { Backup = Path.GetTempPath() }, tx.Items[1]] });
            tests.Check("Recovery refuses forged external backup path", FailsWith(engine.Transactions.Recover));
        }
        return tests.Passed;
    }
}
