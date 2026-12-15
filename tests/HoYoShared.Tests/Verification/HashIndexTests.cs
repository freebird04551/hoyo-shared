using HoYoShared.Core;
using Microsoft.Data.Sqlite;

internal static class HashIndexTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "HashIndex"); Directory.CreateDirectory(root);
        string data = Path.Combine(root, "Data"), path = Path.Combine(data, "verification.db");
        string digest = Hashes.Digest([1, 2, 3]);
        using (var index = new HashIndex(data)) { index.Put("first", digest, 3); index.Put("second", digest, 3); index.Save(); }
        tests.Check("Incremental hash transactions persist distinct physical records", PhysicalHashes.Read(path).Count == 2);
        string lazy = Path.Combine(root, "Lazy");
        using (var index = new HashIndex(lazy)) { index.Prepare(["missing"]); tests.Check("Preparing a scan without a cache creates no database", !Directory.Exists(lazy)); }
        string empty = Path.Combine(root, "Empty"); Directory.CreateDirectory(empty);
        string emptyPath = Path.Combine(empty, "verification.db"); File.WriteAllBytes(emptyPath, []);
        using (var index = new HashIndex(empty)) { index.Prepare(["first", "second", "missing"]); tests.Check("An empty index remains a cache miss before the first result batch", index.Get("missing") == null && new FileInfo(emptyPath).Length == 0); index.Put("new", digest, 3); index.Save(); }
        tests.Check("The first result batch creates and commits its schema with its records", PhysicalHashes.Read(emptyPath).Keys.SequenceEqual(["new"]));
        string rollback = Path.Combine(root, "FirstRollback");
        using (var index = new HashIndex(rollback))
        {
            index.Put("retry", null!, 3);
            bool failed = false;
            try { index.Save(); } catch (InvalidOperationException) { failed = true; }
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(rollback, "verification.db"), Pooling = false }.ToString()))
            {
                connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table'";
                tests.Check("Failure in the first result batch also rolls back schema creation", failed && (long)command.ExecuteScalar()! == 0);
            }
            index.Put("retry", digest, 3); index.Save();
        }
        tests.Check("A rolled-back first batch can be corrected and committed on retry", PhysicalHashes.Read(Path.Combine(rollback, "verification.db")).Keys.SequenceEqual(["retry"]));
        using (var index = new HashIndex(data)) { index.Prepare(["second"]); tests.Check("A point lookup works without preloading a scan", index.Get("second")?.Digest == digest && index.Get("missing") == null); index.Prepare(["first", "second", "missing"]); tests.Check("Bulk preloading preserves point lookup results", index.Get("first")?.Digest == digest && index.Get("missing") == null); }
        string identity = Native.Stat(path).Fingerprint;
        using (var index = new HashIndex(data)) { index.Put("first", digest, 3); index.Save(); }
        tests.Check("An unchanged verification row leaves the database untouched", Native.Stat(path).Fingerprint == identity);
        using (var index = new HashIndex(data)) { index.Keep(["second"]); index.Save(); }
        tests.Check("Index pruning removes obsolete rows without rebuilding surviving records", PhysicalHashes.Read(path).Keys.SequenceEqual(["second"]));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var blocked = new HashIndex(data);
        bool refused = false;
        try { blocked.Put("third", digest, 3); blocked.Save(); } catch (SqliteException) { refused = true; }
        finally { try { blocked.Dispose(); } catch (SqliteException) { } File.SetAttributes(path, FileAttributes.Normal); }
        tests.Check("A blocked incremental commit preserves the existing index", refused && PhysicalHashes.Read(path).Keys.SequenceEqual(["second"]));
        string alias = Path.Combine(root, "index-alias"); Native.Link(path, alias);
        bool rejected = false;
        using (var index = new HashIndex(data))
            try { _ = index.Get("second"); } catch (IOException) { rejected = true; }
        tests.Check("Mutable SQLite indexes cannot write through hardlinked cache files", rejected && Native.Stat(alias).Links == 2);
        File.Delete(alias);
        string foreignData = Path.Combine(root, "Foreign"); Directory.CreateDirectory(foreignData);
        string foreign = Path.Combine(foreignData, "verification.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = foreign, Pooling = false }.ToString()))
        {
            connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "PRAGMA application_id=42; CREATE TABLE keep(value TEXT); INSERT INTO keep VALUES('preserved');"; command.ExecuteNonQuery();
        }
        string original = Hashes.Digest(foreign);
        rejected = false;
        using (var index = new HashIndex(foreignData))
            try { _ = index.Get("any"); } catch (IOException) { rejected = true; }
        tests.Check("Foreign SQLite databases are rejected without being reinitialized", rejected && Hashes.Digest(foreign) == original);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = foreign, Pooling = false }.ToString()))
        {
            connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "PRAGMA application_id=0; DROP TABLE keep; CREATE VIEW keep_view AS SELECT 'preserved';"; command.ExecuteNonQuery();
        }
        original = Hashes.Digest(foreign); rejected = false;
        using (var index = new HashIndex(foreignData))
            try { _ = index.Get("any"); } catch (IOException) { rejected = true; }
        tests.Check("A foreign database containing only views is also left untouched", rejected && Hashes.Digest(foreign) == original);
        string resources = Path.Combine(foreignData, "resources.db");
        File.Copy(foreign, resources);
        rejected = false;
        using (var index = new ResourceIndex(foreignData))
            try { _ = index.Snapshot<string>("missing"); } catch (IOException) { rejected = true; }
        tests.Check("Resource indexing preserves unowned views too", rejected && Hashes.Digest(resources) == original);

        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
        {
            string sidecar = path + suffix;
            Native.Link(foreign, sidecar);
            rejected = false;
            using (var index = new HashIndex(data))
                try { _ = index.Get("second"); } catch (IOException) { rejected = true; }
            tests.Check("SQLite refuses hardlinked auxiliary files " + suffix, rejected && Hashes.Digest(foreign) == original);
            File.Delete(sidecar);
        }
        byte[] record = new byte[76]; BitConverter.TryWriteBytes(record.AsSpan(), record.Length); BitConverter.TryWriteBytes(record.AsSpan(4), (ushort)3);
        BitConverter.TryWriteBytes(record.AsSpan(8), 7UL); BitConverter.TryWriteBytes(record.AsSpan(16), 9UL); BitConverter.TryWriteBytes(record.AsSpan(40), 123L);
        tests.Check("USN version three preserves the complete 128-bit physical identity", Native.ParseFileUsn(record) == (((UInt128)9 << 64) | 7, 123));
        tests.Check("Truncated and unsupported USN records fall back instead of inventing an identity", Native.ParseFileUsn(record.AsSpan(0, 40)) == null);
        BitConverter.TryWriteBytes(record.AsSpan(4), (ushort)99);
        tests.Check("New USN formats are treated as unavailable", Native.ParseFileUsn(record) == null);
        string file = Path.Combine(root, "usn.bin"); File.WriteAllBytes(file, [1, 2, 3]);
        using var tracker = new UsnTracker();
        var probe = tracker.Probe(file);
        Console.WriteLine("INFO Native USN capability: " + (probe.Key == null ? "metadata fallback" : "available"));
        var entry = new Entry { Name = "usn.bin", Size = 3, Md5 = digest };
        string checks = Path.Combine(root, "Checks");
        using (var hashes = new Hashes(checks)) tests.Check("File verification works with the current journal capability", hashes.Matches(file, entry));
        DateTime timestamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllBytes(file, [3, 2, 1]); File.SetLastWriteTimeUtc(file, timestamp);
        using (var hashes = new Hashes(checks)) tests.Check("USN identity changes or explicit full verification reject timestamp-restored corruption", !hashes.Matches(file, entry, probe.Key == null));
        return tests.Passed;
    }
}
