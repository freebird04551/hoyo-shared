internal static class HashIndexTests
{
    public static void Run(TestRun tests)
    {
        string root = tests.CreateDirectory("HashIndex");
        string data = Path.Combine(root, "Data"), path = Path.Combine(data, "verification.db");
        string digest = Hashes.Digest([1, 2, 3]);
        using (var index = new HashIndex(data))
        { index.Put("first", digest, 3); index.Put("second", digest, 3); index.Save(); }
        tests.Check("Incremental hash transactions persist distinct physical records", TestDatabase.PhysicalHashes(path).Count == 2);
        string published = Path.Combine(root, "Published");
        using (var index = new HashIndex(published))
        {
            index.Put("old", digest, 3, readUsn: 123);
            index.Save();
            tests.Check("File-only USN evidence survives an in-process checkpoint", index.Get("old", cacheOnly: true)?.ReadUsn == 123);
            using (var metrics = OperationMetrics.Start())
            {
                for (int i = 0; i < 128; i++) index.Put("new" + i, digest, 3, published: true);
                index.Save();
                tests.Check("Publishing new fingerprints avoids one SQLite lookup per link", metrics.SqlReads == 0 && metrics.SqlCommits == 1);
            }
        }
        using (var index = new HashIndex(published))
        {
            tests.Check("Batched publications persist verified results across operations", index.Get("new127") == new VerifiedHash(digest, 3));
            tests.Check("A file USN without a journal identity never becomes persistent evidence", index.Get("old") == new VerifiedHash(digest, 3));
        }
        string lazy = Path.Combine(root, "Lazy");
        using (var index = new HashIndex(lazy)) { index.Prepare(["missing"]); tests.Check("Preparing a scan without a cache creates no database", !Directory.Exists(lazy)); }
        string empty = Path.Combine(root, "Empty"); Directory.CreateDirectory(empty);
        string emptyPath = Path.Combine(empty, "verification.db"); File.WriteAllBytes(emptyPath, []);
        using (var index = new HashIndex(empty)) { index.Prepare(["first", "second", "missing"]); tests.Check("An empty index remains a cache miss before the first result batch", index.Get("missing") == null && new FileInfo(emptyPath).Length == 0); index.Put("new", digest, 3); index.Save(); }
        tests.Check("The first result batch creates and commits its schema with its records", TestDatabase.PhysicalHashes(emptyPath).Keys.SequenceEqual(["new"]));
        string rollback = Path.Combine(root, "FirstRollback");
        using (var index = new HashIndex(rollback))
        {
            index.Put("retry", null!, 3);
            bool failed = TestRun.FailsWith<InvalidOperationException>(() => index.Save());
            var database = new TestDatabase(Path.Combine(rollback, "verification.db"));
            tests.Check("Failure in the first result batch also rolls back schema creation",
                failed && database.Read("SELECT count(*) FROM sqlite_master WHERE type='table'") == "0");
            index.Put("retry", digest, 3); index.Save();
        }
        tests.Check("A rolled-back first batch can be corrected and committed on retry", TestDatabase.PhysicalHashes(Path.Combine(rollback, "verification.db")).Keys.SequenceEqual(["retry"]));
        using (var index = new HashIndex(data)) { index.Prepare(["second"]); tests.Check("A point lookup works without preloading a scan", index.Get("second")?.Digest == digest && index.Get("missing") == null); index.Prepare(["first", "second", "missing"]); tests.Check("Bulk preloading preserves point lookup results", index.Get("first")?.Digest == digest && index.Get("missing") == null); }
        using (var index = new HashIndex(data))
        {
            index.Prepare<string>(["first", "second"], key => key, key => key == "first" ? digest : new string('0', 32));
            tests.Check("Preloading shares only matching digest strings and preserves the actual stored value",
                ReferenceEquals(index.Get("first")?.Digest, digest) && index.Get("second")?.Digest == digest);
        }
        string identity = Native.Stat(path).Fingerprint;
        using (var index = new HashIndex(data)) { index.Put("first", digest, 3); index.Save(); }
        tests.Check("An unchanged verification row leaves the database untouched", Native.Stat(path).Fingerprint == identity);
        using (var index = new HashIndex(data))
        {
            index.Put("first", digest, 3, published: true);
            index.Keep(["first", "second"]);
            index.Save();
        }
        tests.Check("Publishing and retaining unchanged hashes avoids rewriting the database", Native.Stat(path).Fingerprint == identity);
        using (var index = new HashIndex(data)) { index.Keep(["second"]); index.Save(); }
        tests.Check("Index pruning removes obsolete rows without rebuilding surviving records", TestDatabase.PhysicalHashes(path).Keys.SequenceEqual(["second"]));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var blocked = new HashIndex(data);
        bool refused = false;
        try { blocked.Put("third", digest, 3); blocked.Save(); } catch (SqliteException) { refused = true; }
        finally { try { blocked.Dispose(); } catch (SqliteException) { } File.SetAttributes(path, FileAttributes.Normal); }
        tests.Check("A blocked incremental commit preserves the existing index", refused && TestDatabase.PhysicalHashes(path).Keys.SequenceEqual(["second"]));
        string alias = Path.Combine(root, "index-alias"); Native.Link(path, alias);
        static bool RefusesLookup(string directory, string key)
        {
            using var index = new HashIndex(directory);
            return TestRun.FailsWith<IOException>(() => index.Get(key));
        }
        tests.Check("Mutable SQLite indexes cannot write through hardlinked cache files", RefusesLookup(data, "second") && Native.Stat(alias).Links == 2);
        File.Delete(alias);
        string foreignData = Path.Combine(root, "Foreign"); Directory.CreateDirectory(foreignData);
        string foreign = Path.Combine(foreignData, "verification.db");
        var foreignDb = new TestDatabase(foreign);
        foreignDb.Execute("PRAGMA application_id=42; CREATE TABLE keep(value TEXT); INSERT INTO keep VALUES('preserved');");
        string original = Hashes.Digest(foreign);
        tests.Check("Foreign SQLite databases are rejected without being reinitialized", RefusesLookup(foreignData, "any") && Hashes.Digest(foreign) == original);
        foreignDb.Execute("PRAGMA application_id=0; DROP TABLE keep; CREATE VIEW keep_view AS SELECT 'preserved';");
        original = Hashes.Digest(foreign);
        tests.Check("A foreign database containing only views is also left untouched", RefusesLookup(foreignData, "any") && Hashes.Digest(foreign) == original);
        string resources = Path.Combine(foreignData, "resources.db");
        File.Copy(foreign, resources);
        bool rejected;
        using (var index = new ResourceIndex(foreignData))
            rejected = TestRun.FailsWith<IOException>(() => index.Snapshot<string>("missing"));
        tests.Check("Resource indexing preserves unowned views too", rejected && Hashes.Digest(resources) == original);

        var cleanup = new SqliteIndex(data, "verification.db", "校验索引", 0x48595348, 1);
        string[] sidecars = [path + "-journal", path + "-wal", path + "-shm"];
        foreach (string sidecar in sidecars)
        {
            Native.Link(foreign, sidecar);
            tests.Check("SQLite refuses hardlinked auxiliary files " + sidecar[path.Length..], RefusesLookup(data, "second")
                && TestRun.FailsWith<IOException>(cleanup.DeleteFiles) && File.Exists(sidecar) && Hashes.Digest(foreign) == original);
            File.Delete(sidecar);
        }
        var owned = new TestDatabase(path);
        owned.Execute("PRAGMA user_version=2");
        tests.Check("SQLite cleanup preserves an owned database from a future version",
            TestRun.FailsWith<IOException>(cleanup.DeleteFiles) && owned.Read("PRAGMA user_version") == "2");
        owned.Execute("PRAGMA user_version=1");
        foreach (string sidecar in sidecars) File.WriteAllText(sidecar, "keep");
        using (File.OpenRead(sidecars[^1]))
            tests.Check("A locked SQLite sidecar prevents partial cleanup",
                TestRun.FailsWith<System.ComponentModel.Win32Exception>(cleanup.DeleteFiles) && File.Exists(path)
                && sidecars.All(file => File.ReadAllText(file) == "keep"));
        foreach (string candidate in sidecars.Prepend(path))
        {
            using var held = Native.OpenForDeletion(candidate);
            tests.Check("SQLite cleanup pins " + Path.GetFileName(candidate) + " against replacement",
                TestRun.FailsWith<IOException>(() => File.Move(candidate, candidate + ".old")) && TestFixtures.WriterBlocked(candidate));
        }
        cleanup.DeleteFiles();
        tests.Check("SQLite cleanup releases and removes only the owned file set", !File.Exists(path)
            && !sidecars.Any(File.Exists) && Hashes.Digest(foreign) == original);
        byte[] record = new byte[76]; BitConverter.TryWriteBytes(record.AsSpan(), record.Length); BitConverter.TryWriteBytes(record.AsSpan(4), (ushort)3);
        BitConverter.TryWriteBytes(record.AsSpan(8), 7UL); BitConverter.TryWriteBytes(record.AsSpan(16), 9UL); BitConverter.TryWriteBytes(record.AsSpan(40), 123L);
        tests.Check("USN version three preserves the complete 128-bit physical identity", Native.ParseFileUsn(record, out _, out _) == (((UInt128)9 << 64) | 7, 123));
        tests.Check("Truncated and unsupported USN records fall back instead of inventing an identity", Native.ParseFileUsn(record.AsSpan(0, 40), out _, out _) == null);
        BitConverter.TryWriteBytes(record.AsSpan(4), (ushort)99);
        tests.Check("New USN formats are treated as unavailable", Native.ParseFileUsn(record, out _, out _) == null);
        string file = Path.Combine(root, "usn.bin"); File.WriteAllBytes(file, [1, 2, 3]);
        using var tracker = new UsnTracker();
        var probe = tracker.Probe(file);
        Console.WriteLine("INFO Native USN capability: " + (probe.Key == null ? "metadata fallback" : "available"));
        var entry = new Entry { Name = "usn.bin", Size = 3, Md5 = digest };
        string checks = Path.Combine(root, "Checks");
        using (var hashes = new Hashes(checks)) tests.Check("File verification works with the current journal capability", hashes.Matches(file, entry));
        DateTime timestamp = File.GetLastWriteTimeUtc(file);
        string previousKey = Native.Stat(file).Fingerprint;
        Thread.Sleep(20);
        File.WriteAllBytes(file, [3, 2, 1]); File.SetLastWriteTimeUtc(file, timestamp);
        tests.Check("Metadata-only cache invalidates an equal-length edit with restored write time", Native.Stat(file).Fingerprint != previousKey);
        using (var hashes = new Hashes(checks)) tests.Check("Ordinary verification rejects timestamp-restored corruption", !hashes.Matches(file, entry));
        using (var hashes = new Hashes(checks)) tests.Check("USN identity changes or explicit full verification reject timestamp-restored corruption", !hashes.Matches(file, entry, probe.Key == null));
    }
}
