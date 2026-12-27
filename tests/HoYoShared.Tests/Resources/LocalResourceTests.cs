using static TestRun;

internal static class LocalResourceTests
{
    public static async Task RunAsync(TestRun tests)
    {
        var (bytes, entry) = TestFixtures.LocalResource();
        string md5 = entry.Md5;
        var settings = TestFixtures.Workspace(tests.Root, "genshin", "global", "cn");
        foreach (var p in new[] { settings.ClientDirectory("global"), settings.ClientDirectory("cn"), settings.DataDir, settings.CacheDir, settings.SharedDir })
            Directory.CreateDirectory(p);
        tests.Run("Same NTFS volume configuration", settings.Validate);
        tests.Check("Reject overlapping configuration", FailsWith(() => new Workspace(settings.Root, settings.Config with { Clients = [new("cn", settings.ClientDirectory("global")), new("global", settings.ClientDirectory("global"))] })));
        string source = tests.PathFor("source.dat"), linked = tests.PathFor("linked.dat");
        File.WriteAllBytes(source, bytes);
        tests.Run("Native hardlink identity", () => { Native.Link(source, linked); Assert(Native.Stat(source).Id == Native.Stat(linked).Id && Native.Stat(source).Links == 2); });
        tests.Run("Atomic copy never mutates linked inode", () => { string other = tests.PathFor("other.dat"); File.WriteAllText(other, "replacement"); Native.Copy(other, linked); Assert(File.ReadAllBytes(source).SequenceEqual(bytes) && Native.Stat(source).Id != Native.Stat(linked).Id); });
        tests.Run("Owned backup cleanup preserves read-only surviving links", () =>
        {
            string backup = tests.CreateDirectory("ReadonlyBackup");
            string retained = tests.PathFor("retained-readonly.dat");
            File.WriteAllBytes(retained, bytes);
            Native.Link(retained, Path.Combine(backup, "old.dat"));
            File.SetAttributes(retained, FileAttributes.ReadOnly);
            try
            { Paths.DeleteTree(backup, tests.Root); Assert(File.ReadAllBytes(retained).SequenceEqual(bytes) && (File.GetAttributes(retained) & FileAttributes.ReadOnly) != 0 && Native.Stat(retained).Links == 1); }
            finally { File.SetAttributes(retained, FileAttributes.Normal); }
        });
        using (var first = WorkspaceLease.Acquire(settings))
            tests.Check("Lock excludes second manager", FailsWith(() => { using var second = WorkspaceLease.Acquire(settings); }));
        var index = new Dictionary<ChunkKey, List<LocalChunk>>();
        TestFixtures.IndexAll(index, new()
        {
            Entries = [entry with { Name = "source.dat" }]
        }, tests.Root);
        tests.Check("Local verified chunk index", index[(md5, bytes.Length)].Single().Path == source);
        using (var engine = TestFixtures.CreateIdleEngine(settings))
        {
            string dest = tests.PathFor("rebuilt.dat");
            await engine.RebuildStandalone(entry, dest, index);
            tests.Check("Reconstruct from local chunks without network", File.ReadAllBytes(dest).SequenceEqual(bytes));
            string chunk = Path.Combine(settings.CacheDir, "chunks", md5 + ".chunk");
            FixtureBytes.Write(chunk, bytes);
            long allocation = Native.Stat(chunk).Allocation;
            string cached = tests.PathFor("cached.dat");
            await engine.RebuildStandalone(entry, cached, []);
            tests.Check("Verified cached chunks without network", File.ReadAllBytes(cached).SequenceEqual(bytes));
            tests.Check("Final file checksum rejects corrupt reconstruction", await FailsWithAsync(() => engine.RebuildStandalone(entry with { Md5 = new string('0', 32) }, tests.PathFor("bad.dat"), index)));
            tests.Check("Failed reconstruction removes temporary file", !File.Exists(tests.PathFor("bad.dat.hoyo-part")));
            tests.Run("Cache cleaner removes owned partial data and preserves unrelated files", () =>
            {
                string unknown = Path.Combine(settings.CacheDir, "chunks", "keep.txt");
                File.WriteAllText(unknown, "keep");
                Assert(engine.ClearCache().RemovedBytes >= allocation && File.Exists(unknown)
                && !Paths.Files(Path.Combine(settings.CacheDir, "rebuild")).Any(path => path.EndsWith(".data")));
            });
            TestFixtures.MarkPending(settings);
            string checkpoint = Path.Combine(settings.Layout.Rebuild, new string('a', 64) + ".data");
            File.WriteAllBytes(chunk, bytes);
            File.WriteAllBytes(checkpoint, bytes);
            tests.Check("Pending repair permits clearing download blocks but protects checkpoints",
                engine.ClearCache().RemovedBytes == allocation && !File.Exists(chunk)
                && File.ReadAllBytes(checkpoint).SequenceEqual(bytes) && File.Exists(settings.Layout.TransactionFile));
            Native.Link(source, chunk);
            tests.Check("Removing an alias is distinct from finding an empty cache",
                engine.ClearCache() is { RemovedItems: true, RemovedBytes: 0 } && File.Exists(source)
                && engine.ClearCache() is { RemovedItems: false, RemovedBytes: 0 });
        }
    }
}
