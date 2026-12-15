using HoYoShared.Core;
using Microsoft.Data.Sqlite;

internal static class CatalogDeltaAndTransferTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "CatalogDeltaAndTransfer");
        Directory.CreateDirectory(root);
        Entry Entry(string name, byte value, int size = 32) => new()
        {
            Name = name,
            Size = size,
            Md5 = Hashes.Digest(Enumerable.Repeat(value, size).ToArray()),
            Chunks = size == 0 ? [] : [new() { Size = size, Md5 = Hashes.Digest(Enumerable.Repeat(value, size).ToArray()) }]
        };
        var first = new Manifest { Entries = [Entry("a", 1), Entry("b", 2), Entry("removed", 3), Entry("empty", 0, 0)] };
        var next = first with { Entries = [first.Entries[0], Entry("b", 8, 48), Entry("new", 4), first.Entries[3]] };
        foreach (var entry in first.Entries.Concat(next.Entries))
            File.WriteAllBytes(Path.Combine(root, entry.Name), new byte[entry.Size]);
        string data = Path.Combine(root, "Data"), database = Path.Combine(data, "resources.db");
        void Sql(string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        string Read(string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var rows = command.ExecuteReader();
            var lines = new List<string>();
            while (rows.Read())
                lines.Add(string.Join('|', Enumerable.Range(0, rows.FieldCount).Select(i => Convert.ToString(rows.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            return string.Join('\n', lines);
        }
        string Contents() => Read("SELECT * FROM catalogs ORDER BY root") + Read("SELECT * FROM blocks ORDER BY root,name,offset") + Read("SELECT * FROM catalog_files ORDER BY root,name");
        using (var index = new ResourceIndex(data))
        {
            index.Add([], first, root, [], default);
            Sql("CREATE TABLE audit(name TEXT); CREATE TRIGGER audit_delete AFTER DELETE ON blocks BEGIN INSERT INTO audit VALUES(old.name); END; CREATE TRIGGER audit_insert AFTER INSERT ON blocks BEGIN INSERT INTO audit VALUES(new.name); END");
            index.Add([], next, root, [], default);
            string audit = Read("SELECT name FROM audit ORDER BY name");
            tests.Check("Catalog deltas keep unchanged block rows and only touch changed, added or removed files", audit == "b\nb\nnew\nremoved");
            tests.Check("Catalog deltas retain empty files and remove retired file signatures", Read("SELECT name FROM catalog_files ORDER BY name") == "a\nb\nempty\nnew");
            var result = new Dictionary<(string, int), List<LocalChunk>>();
            index.Add(result, next, root, next.Entries.SelectMany(e => e.Chunks).Select(c => (c.Md5, c.Size)).ToArray(), default);
            tests.Check("Incremental source catalogs return the current block sizes and digests", result.Count == 3 && result[(next.Entries[1].Md5, 48)].Single().Path == Path.Combine(root, "b") && !result.ContainsKey((first.Entries[1].Md5, 32)));
            string fingerprint = Native.Stat(database).Fingerprint;
            index.Add([], next, root, [], default);
            tests.Check("An identical incremental catalog still avoids database writes", Native.Stat(database).Fingerprint == fingerprint);
            string baseline = Contents();
            Sql("CREATE TRIGGER fail_delta BEFORE INSERT ON blocks WHEN new.name='b' BEGIN SELECT RAISE(ABORT,'fixture'); END");
            bool failed = false;
            try
            { index.Add([], first, root, [], default); }
            catch (SqliteException) { failed = true; }
            tests.Check("A failed catalog delta rolls back block rows, file signatures and catalog signature together", failed && Contents() == baseline);
            Sql("DROP TRIGGER fail_delta");
            using (var cancel = new CancellationTokenSource())
            {
                bool stopped = false;
                try
                { index.Add([], first, root, [], cancel.Token, message => { if (message.Contains("100.0%", StringComparison.Ordinal)) cancel.Cancel(); }); }
                catch (OperationCanceledException) { stopped = true; }
                tests.Check("Cancellation at the end of a catalog delta preserves the prior complete transaction", stopped && Contents() == baseline);
            }
            bool duplicate = false;
            try
            { index.Add([], first with { Entries = [first.Entries[0], first.Entries[0] with { Name = "A" }] }, root, [], default); }
            catch (InvalidDataException) { duplicate = true; }
            tests.Check("Duplicate Windows file names cannot leave a partially applied source catalog", duplicate && Contents() == baseline);
            index.Add([], first, root, [], default);
            tests.Check("A failed or cancelled delta can be retried with the expected complete file set", Read("SELECT name FROM catalog_files ORDER BY name") == "a\nb\nempty\nremoved");
            index.Prune([]);
            tests.Check("Catalog pruning reclaims both block rows and per-file signatures", Read("SELECT name FROM catalog_files") == "" && Read("SELECT name FROM blocks") == "");
        }
        Sql("PRAGMA user_version=1");
        using (var index = new ResourceIndex(data))
        {
            index.Add([], first, root, [], default);
            tests.Check("An owned older disposable source index is rebuilt in the current format", Read("PRAGMA user_version") == "2" && Read("SELECT count(*) FROM catalog_files") == "4");
        }
        Sql("PRAGMA user_version=3");
        string future = Hashes.Digest(database);
        bool newerRejected = false;
        using (var index = new ResourceIndex(data))
            try { index.Add([], first, root, [], default); }
            catch (IOException) { newerRejected = true; }
        tests.Check("A newer owned catalog is preserved", newerRejected && Hashes.Digest(database) == future);
        Sql("PRAGMA application_id=42; PRAGMA user_version=1");
        string foreign = Hashes.Digest(database);
        bool rejected = false;
        using (var index = new ResourceIndex(data))
            try
            { index.Add([], first, root, [], default); }
            catch (IOException) { rejected = true; }
        tests.Check("An older foreign database is preserved instead of being discarded as a cache", rejected && Hashes.Digest(database) == foreign);

        byte[] content = new byte[300003];
        new Random(1230).NextBytes(content);
        using (var source = new MemoryStream(content, false))
        using (var stream = new DownloadStream(source, content.Length, TimeSpan.FromSeconds(2), _ => { }, true))
        {
            byte[] buffer = new byte[10];
            int syncBytes = stream.Read(buffer, 1, 4);
            int asyncBytes = await stream.ReadAsync(buffer, 5, 4, default);
            tests.Check("Stream adapters respect offsets and share one digest", syncBytes == 4 && asyncBytes == 4
                && buffer[0] == 0 && buffer[9] == 0 && buffer.AsSpan(1, 8).SequenceEqual(content.AsSpan(0, 8))
                && stream.Digest() == Hashes.Digest(content[..8]));
            tests.Check("Sequential readers refuse seeking and writing", stream.CanRead && !stream.CanSeek && !stream.CanWrite
                && TestRun.FailsWith<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin))
                && TestRun.FailsWith<NotSupportedException>(() => stream.Write(buffer, 0, 1)));
        }
        long progress = 0;
        using (var source = new MemoryStream(content, false))
        using (var stream = new DownloadStream(source, content.Length, TimeSpan.FromSeconds(2), done => progress = done, true))
        {
            byte[] prefix = new byte[17];
            await stream.ReadExactlyAsync(prefix);
            await stream.Drain(default);
            tests.Check("Transport-owned drain scratch preserves the full digest, progress and caller buffer", prefix.SequenceEqual(content[..17]) && stream.Digest() == Hashes.Digest(content) && progress == content.Length);
        }
        using (var source = new MemoryStream(content, false))
        using (var stream = new DownloadStream(source, 12, TimeSpan.FromSeconds(2), _ => { }, false))
        {
            rejected = false;
            try
            { await stream.Drain(default); }
            catch (InvalidDataException) { rejected = true; }
            tests.Check("Draining with reused scratch still enforces the response byte limit", rejected);
        }
        using (var source = new MemoryStream(new byte[] { 1, 2 }, false))
        using (var stream = new DownloadStream(source, 2, TimeSpan.FromMilliseconds(100), _ => { }, false))
        {
            byte[] one = new byte[1];
            await stream.ReadExactlyAsync(one);
            await Task.Delay(200);
            tests.Check("Idle decode time does not consume the next transport read deadline", await stream.ReadAsync(one) == 1 && one[0] == 2);
        }
        foreach (bool cancelRead in new[] { false, true })
        {
            using var cancel = new CancellationTokenSource();
            using var source = new Late();
            using var stream = new DownloadStream(source, 1024, TimeSpan.FromSeconds(5), _ => { }, false, cancelRead ? default : cancel.Token);
            byte[] caller = Enumerable.Repeat((byte)0xa5, 16).ToArray();
            var read = stream.ReadAsync(caller, cancelRead ? cancel.Token : default).AsTask();
            await source.Entered.Task;
            cancel.Cancel();
            bool stopped = false;
            try
            { await read.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { stopped = true; }
            source.Release.SetResult();
            await source.Finished.Task;
            tests.Check("Uncooperative reads remain isolated after " + (cancelRead ? "per-read" : "lifetime") + " cancellation", stopped && caller.All(value => value == 0xa5));
        }
        using (var source = new Late())
        using (var stream = new DownloadStream(source, 1024, TimeSpan.FromMilliseconds(100), _ => { }, false))
        {
            byte[] caller = Enumerable.Repeat((byte)0xa5, 16).ToArray();
            bool timedOut = false;
            try
            { await stream.ReadAsync(caller).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { timedOut = true; }
            rejected = false;
            try
            { _ = await stream.ReadAsync(caller); }
            catch (TimeoutException) { rejected = true; }
            source.Release.SetResult();
            await source.Finished.Task;
            tests.Check("A timed-out transport cannot reuse scratch while a late read still owns it", timedOut && rejected && source.Calls == 1 && caller.All(value => value == 0xa5));
        }
        using (var source = new Delayed(new byte[5]))
        using (var stream = new DownloadStream(source, 5, TimeSpan.FromMilliseconds(250), _ => { }, false))
        {
            byte[] one = new byte[1];
            for (int i = 0; i < 5; i++)
                await stream.ReadExactlyAsync(one);
            tests.Check("Each asynchronous read receives a fresh deadline on the reused timeout controller", source.Position == 5);
        }

        string workspace = Path.Combine(root, "Mixed");
        var settings = TestFixtures.Workspace(workspace, "genshin", "cn");
        byte[] bytes = new byte[64 * 4096];
        new Random(1240).NextBytes(bytes);
        var chunks = Enumerable.Range(0, 64).Select(i => new Chunk { Offset = i * 4096L, Size = 4096, Md5 = Hashes.Digest(bytes.AsSpan(i * 4096, 4096).ToArray()) }).ToList();
        var entryMixed = new Entry { Name = "mixed", Size = bytes.Length, Md5 = Hashes.Digest(bytes), Chunks = chunks };
        string partial;
        using (var reuse = new BlockReuse())
        using (var session = new RebuildStore(settings, reuse).Open(entryMixed, Path.Combine(workspace, "target")))
        {
            partial = session.DataPath;
            await Task.WhenAll(chunks.Select(async (chunk, i) =>
            {
                var block = bytes.AsMemory((int)chunk.Offset, chunk.Size);
                if (i % 2 == 0)
                    await session.Write(i, block, default);
                else
                { await session.WriteRange(i, 0, block, default); session.Commit(i, default); }
            }));
            session.Checkpoint();
            session.CloseData();
            tests.Check("Concurrent buffered and offset writes retain every byte across skipped empty flushes", Hashes.Digest(partial) == entryMixed.Md5);
            rejected = false;
            try
            { await session.WriteRange(0, 0, bytes.AsMemory(0, 4096), default); }
            catch (IOException) { rejected = true; }
            tests.Check("The offset fast path still rejects already committed chunks", rejected);
        }
        using (var reuse = new BlockReuse())
        using (var session = new RebuildStore(settings, reuse).Open(entryMixed, Path.Combine(workspace, "target")))
        {
            tests.Check("Mixed-write checkpoints remain durable and fully reusable after reopening", await session.Verify(default, (_, _) => { }) == bytes.Length && chunks.Select((_, i) => session.Contains(i)).All(value => value));
        }
        return tests.Passed;
    }
    sealed class Late : MemoryStream
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously), Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Calls++;
            Entered.TrySetResult();
            await Release.Task;
            buffer.Span.Fill(0x3c);
            Finished.TrySetResult();
            return buffer.Length;
        }
    }
    sealed class Delayed(byte[] content) : MemoryStream(content, false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { await Task.Delay(70, token); return await base.ReadAsync(buffer, token); }
    }
}
