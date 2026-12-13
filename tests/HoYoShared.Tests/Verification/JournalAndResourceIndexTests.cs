using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using HoYoShared.Core;
using Microsoft.Data.Sqlite;
using ZstdSharp;

internal static class JournalAndResourceIndexTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok)
        { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(temporaryRoot, "JournalAndResourceIndex");
        Directory.CreateDirectory(root);
        var low = new MemoryPolicy(() => 0);
        var high = new MemoryPolicy(() => 16L << 30);
        Test("Memory pressure bounds payloads while retaining room for the largest legacy block", low.HotBytes == 16 << 20 && low.PayloadBytes == 128 << 20 && low.Files == 2 && high.PayloadBytes == 512 << 20 && high.Files == 4);
        byte[] content = new byte[8192];
        new Random(740).NextBytes(content);
        string sourcePath = Path.Combine(root, "source");
        File.WriteAllBytes(sourcePath, content);
        var parts = new[] { new Chunk { Md5 = Hashes.Digest(content[..4096]), Size = 4096 }, new Chunk { Md5 = Hashes.Digest(content[4096..]), Size = 4096 } };
        Entry One(string name, int i) => new() { Name = name, Size = 4096, Md5 = parts[i].Md5, Chunks = [parts[i]] };
        var targets = new[] { One("a", 0), One("b", 1) };
        var candidates = new Dictionary<(string, int), List<LocalChunk>> { [(parts[0].Md5, 4096)] = [new(sourcePath, 0)], [(parts[1].Md5, 4096)] = [new(sourcePath, 4096)] };
        var windows = TaskReadPlan.Create(targets, candidates, 8192);
        int reads = 0;
        using (var reader = new LocalChunkReader { ReadIssued = (_, _) => reads++ })
        {
            foreach (var part in parts)
                if (Hashes.DigestMemory(await reader.Read(sourcePath, part == parts[0] ? 0 : 4096, 4096, default, windows[(part.Md5, part.Size)])) != part.Md5)
                    throw new Exception();
            Test("Separate target files share one source-order read window", reads == 1 && windows.Count == 2);
        }
        using (var reuse = new BlockReuse(low))
        {
            var blocks = Enumerable.Range(0, 18).Select(i => { byte[] bytes = new byte[1 << 20]; bytes[0] = (byte)i; return (Bytes: bytes, Chunk: new Chunk { Size = bytes.Length, Md5 = Hashes.Digest(bytes) }); }).ToArray();
            reuse.Plan(new() { [(blocks[0].Chunk.Md5, blocks[0].Chunk.Size)] = 10 });
            foreach (var block in blocks.Take(17))
                reuse.Remember(block.Chunk, block.Bytes);
            Test("Future reuse protects useful old blocks ahead of one-use buffers", reuse.Hot(blocks[0].Chunk) != null && reuse.Hot(blocks[1].Chunk) == null);
            for (int i = 0; i < 10; i++)
                reuse.Consumed(blocks[0].Chunk);
            reuse.Remember(blocks[17].Chunk, blocks[17].Bytes);
            Test("Consumed blocks become eligible for normal bounded eviction", reuse.Hot(blocks[0].Chunk) == null);
        }
        var io = new IoScheduler(_ => ("fixture", false));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = io.Network(async () => { entered.SetResult(); await held.Task; return true; }, default, 1);
        await entered.Task;
        Test("Network waits do not consume independent CPU scheduling permits", await io.Decode(() => Task.FromResult(7), default, 1) == 7 && !network.IsCompleted);
        held.SetResult();
        await network;

        File.WriteAllBytes(Path.Combine(root, "a"), content[..4096]);
        File.WriteAllBytes(Path.Combine(root, "b"), content[4096..]);
        int probes = 0;
        var disk = new IoScheduler(_ => { probes++; return ("hdd", true); });
        Test("Only seek-heavy rebuild volumes wait for adjacent writes",
            disk.HasSeekPenalty(sourcePath) && !io.HasSeekPenalty(sourcePath)
            && !new IoScheduler(_ => ("unknown", null)).HasSeekPenalty(sourcePath));
        Test("Write ordering reuses the device description across files",
            disk.HasSeekPenalty(Path.Combine(root, "b")) && probes == 1);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        var lead = disk.Read(sourcePath, 0, async () => { firstRead.SetResult(); await releaseRead.Task; return 0; }, default);
        await firstRead.Task;
        using (var cancelQueued = new CancellationTokenSource())
        {
            var queued = new[] { 300, 100, 200 }.Select(offset => disk.Read(sourcePath, offset, () => { order.Add(offset); return Task.FromResult(offset); }, default)).ToArray();
            var cancelledRead = disk.Read<int>(sourcePath, 50, () => throw new Exception("Cancelled read executed"), cancelQueued.Token);
            cancelQueued.Cancel();
            releaseRead.SetResult();
            await lead;
            await Task.WhenAll(queued);
            bool stopped = false;
            try
            { await cancelledRead; }
            catch (OperationCanceledException) { stopped = true; }
            Test("Queued HDD reads follow source offsets and remove cancelled requests", stopped && order.SequenceEqual([100, 200, 300]));
        }
        string data = Path.Combine(root, "Index");
        var manifest = new Manifest { Entries = [One("a", 0), One("b", 1)] };
        using (var index = new ResourceIndex(data))
        {
            var result = new Dictionary<(string, int), List<LocalChunk>>();
            index.Add(result, manifest, root, [(parts[1].Md5, 4096)], default);
            Test("Persistent block lookup returns only requested target hashes", result.Count == 1 && result.Single().Value.Single().Path == Path.Combine(root, "b"));
            string before = Native.Stat(Path.Combine(data, "resources.db")).Fingerprint;
            result.Clear();
            index.Add(result, manifest, root, [(parts[0].Md5, 4096)], default);
            Test("Unchanged persistent catalogs are queried without rewriting their database", Native.Stat(Path.Combine(data, "resources.db")).Fingerprint == before && result.Count == 1);
            index.Snapshot(root + "|files", new { value = 1 });
            index.Snapshot(root + "|cursor", new JournalPoint(1, 0, 10));
            index.Prune([]);
            Test("Retired client catalogs and scan cursors are pruned together", index.Snapshot<JournalPoint>(root + "|cursor") == null);
            index.Snapshots([(root + "|files", new Dictionary<string, int> { ["value"] = 1 }), (root + "|cursor", new JournalPoint(1, 0, 10))]);
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "resources.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "CREATE TRIGGER fail_cursor BEFORE INSERT ON scans WHEN NEW.root LIKE '%|CURSOR' BEGIN SELECT RAISE(ABORT,'fixture'); END";
                command.ExecuteNonQuery();
                bool failed = false;
                try
                { index.Snapshots([(root + "|files", new Dictionary<string, int> { ["value"] = 2 }), (root + "|cursor", new JournalPoint(1, 0, 20))]); }
                catch (SqliteException) { failed = true; }
                Test("A failed cursor commit also rolls back its file-identity snapshot", failed && index.Snapshot<Dictionary<string, int>>(root + "|files")!["value"] == 1 && index.Snapshot<JournalPoint>(root + "|cursor")!.Next == 10);
                command.CommandText = "DROP TRIGGER fail_cursor; UPDATE scans SET digest='damaged' WHERE root LIKE '%|FILES'";
                command.ExecuteNonQuery();
                Test("A damaged snapshot checksum is present but cannot certify any files", index.Snapshot<Dictionary<string, int>>(root + "|files", out bool present) == null && present);
            }
            index.Add([], manifest, root, [], default);
        }
        string indexPath = Path.Combine(data, "resources.db");
        string unchanged = Native.Stat(indexPath).Fingerprint;
        File.SetAttributes(indexPath, FileAttributes.ReadOnly);
        try
        { using var readOnly = new ResourceIndex(data); var result = new Dictionary<(string, int), List<LocalChunk>>(); readOnly.Add(result, manifest, root, [(parts[0].Md5, 4096)], default); readOnly.Prune([root]); Test("Read-only catalogs allow unchanged lookups without a write transaction", result.Count == 1 && Native.Stat(indexPath).Fingerprint == unchanged); }
        finally { File.SetAttributes(indexPath, FileAttributes.Normal); }
        string alias = Path.Combine(root, "index-alias");
        Native.Link(indexPath, alias);
        bool rejected = false;
        using (var index = new ResourceIndex(data))
            try
            { index.Add([], manifest, root, [], default); }
            catch (IOException) { rejected = true; }
        Test("Persistent metadata never writes through a hardlinked index", rejected && Native.Stat(alias).Links == 2);
        File.Delete(alias);
        string foreignDir = Path.Combine(root, "Foreign");
        Directory.CreateDirectory(foreignDir);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(foreignDir, "resources.db"), Pooling = false }.ToString()))
        { connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "PRAGMA application_id=42; CREATE TABLE keep(value)"; command.ExecuteNonQuery(); }
        string foreignDigest = Hashes.Digest(Path.Combine(foreignDir, "resources.db"));
        rejected = false;
        using (var index = new ResourceIndex(foreignDir))
            try
            { index.Add([], manifest, root, [], default); }
            catch (IOException) { rejected = true; }
        Test("Foreign resource databases are preserved instead of being initialized", rejected && Hashes.Digest(Path.Combine(foreignDir, "resources.db")) == foreignDigest);

        string scanRoot = Path.Combine(root, "Scan"), scanData = Path.Combine(root, "ScanData");
        Directory.CreateDirectory(Path.Combine(scanRoot, "sub"));
        var entries = new[] { One("sub/a", 0), One("sub/b", 1) };
        foreach (var entry in entries)
            File.WriteAllBytes(Paths.Safe(scanRoot, entry.Name), content.AsSpan(entry == entries[0] ? 0 : 4096, 4096).ToArray());
        var journal = new Journal();
        int hashed = 0;
        using var resource = new ResourceIndex(scanData);
        async Task<bool[]> Scan(bool full = false, Action<Entry, long>? observe = null)
        {
            using var hashes = new Hashes(scanData, progress: (entry, read) => { if (read == 0) Interlocked.Increment(ref hashed); observe?.Invoke(entry, read); });
            return await new VerificationScan(hashes, io, new(_ => { }), resource, journal).Run(scanRoot, entries, "核对", full, false, default);
        }
        Test("A first journal-aware scan establishes a checked baseline", (await Scan()).All(ok => ok) && hashed == 2);
        string snapshotFingerprint = Native.Stat(Path.Combine(scanData, "resources.db")).Fingerprint;
        hashed = 0;
        Test("Covered unchanged files skip content verification on the next invocation", (await Scan()).All(ok => ok) && hashed == 0);
        Test("An unchanged journal checkpoint does not rewrite its metadata database", Native.Stat(Path.Combine(scanData, "resources.db")).Fingerprint == snapshotFingerprint);
        journal.Point = journal.Point with { Next = 15 };
        journal.Changes = [new("unrelated", "elsewhere", "x", 1)];
        Test("An unrelated change advances only the scan cursor without hashing",
            (await Scan()).All(ok => ok) && hashed == 0 && resource.Snapshot<JournalPoint>(scanRoot + "|cursor")!.Next == 15);
        string changed = Paths.Safe(scanRoot, "sub/b");
        DateTime stamp = File.GetLastWriteTimeUtc(changed);
        string changedId = Native.Stat(changed).Id;
        File.WriteAllBytes(changed, new byte[4096]);
        File.SetLastWriteTimeUtc(changed, stamp);
        journal.Changes = [new(changedId, Native.Stat(Path.Combine(scanRoot, "sub")).Id, "b", 1)];
        journal.Point = journal.Point with { Next = 20 };
        hashed = 0;
        var changedResults = await Scan();
        Test("Journal dirtiness forces content verification even when a timestamp was restored", changedResults[0] && !changedResults[1] && hashed == 1);
        journal.Lost = true;
        hashed = 0;
        changedResults = await Scan();
        Test("Lost journal coverage forces a full fresh scan instead of trusting old timestamps", !changedResults[1] && hashed == 2);
        File.WriteAllBytes(changed, content[4096..]);
        journal.Lost = false;
        journal.Changes = [];
        journal.Point = journal.Point with { Id = 2, Next = 30 };
        hashed = 0;
        Test("A recreated journal rebuilds the scan baseline", (await Scan()).All(ok => ok) && hashed == 2);
        hashed = 0;
        Test("Explicit full verification never skips journal-covered files", (await Scan(true)).All(ok => ok) && hashed == 2);
        string sub = Path.Combine(scanRoot, "sub"), oldSubId = Native.Stat(sub).Id;
        Directory.Move(sub, sub + "-old");
        Directory.CreateDirectory(sub);
        File.WriteAllBytes(Path.Combine(sub, "a"), content[..4096]);
        File.WriteAllBytes(Path.Combine(sub, "b"), new byte[4096]);
        journal.Point = journal.Point with { Next = 40 };
        journal.Changes = [new(oldSubId, Native.Stat(scanRoot).Id, "sub", 0x2000)];
        hashed = 0;
        changedResults = await Scan();
        Test("A replaced directory invalidates all expected descendants", changedResults[0] && !changedResults[1] && hashed == 2);
        File.WriteAllBytes(Path.Combine(sub, "b"), content[4096..]);
        await Scan();
        journal.Changes = [];
        string aliases = Path.Combine(scanRoot, "aliases");
        Directory.CreateDirectory(aliases);
        string a = Path.Combine(aliases, "a"), b = Path.Combine(aliases, "b");
        File.WriteAllBytes(a, content[..4096]);
        Native.Link(a, b);
        entries = [One("aliases/a", 0), One("aliases/b", 0)];
        journal.Point = journal.Point with { Next = 50 };
        await Scan();
        stamp = File.GetLastWriteTimeUtc(a);
        File.WriteAllBytes(a, new byte[4096]);
        File.SetLastWriteTimeUtc(a, stamp);
        journal.Point = journal.Point with { Next = 60 };
        journal.Changes = [new(Native.Stat(a).Id, Native.Stat(aliases).Id, "a", 1)];
        hashed = 0;
        changedResults = await Scan();
        Test("One changed physical identity invalidates every tracked hardlink alias", changedResults.All(ok => !ok) && hashed == 2);
        File.WriteAllBytes(a, content[..4096]);
        journal.Changes = [];
        journal.Point = new(3, 0, 70);
        int changedDuring = 0;
        await Scan(observe: (_, read) => { if (read == 0 && Interlocked.Exchange(ref changedDuring, 1) == 0) { journal.Point = journal.Point with { Next = 80 }; journal.Changes = [new(Native.Stat(a).Id, Native.Stat(aliases).Id, "a", 1)]; } });
        Test("Scan checkpoints retain the starting cursor when changes arrive during verification", resource.Snapshot<JournalPoint>(scanRoot + "|cursor")!.Next == 70);
        hashed = 0;
        await Scan();
        Test("Changes made during the previous scan are checked on the next invocation", hashed == 2);
        journal.Unavailable = true;
        hashed = 0;
        await Scan();
        Test("Losing journal permissions verifies afresh and retires the unusable checkpoint", hashed == 2 && resource.Snapshot<JournalPoint>(scanRoot + "|cursor") == null);
        journal.Unavailable = false;
        journal.Changes = [];
        entries = [One("aliases\\a", 0), One("aliases\\b", 0)];
        await Scan();
        hashed = 0;
        Test("Windows separators use the same journal identity namespace as manifest slashes", (await Scan()).All(ok => ok) && hashed == 0);
        string aliasesId = Native.Stat(aliases).Id;
        Directory.Move(aliases, aliases + "-previous");
        Directory.CreateDirectory(aliases);
        File.WriteAllBytes(Path.Combine(aliases, "a"), content[..4096]);
        File.WriteAllBytes(Path.Combine(aliases, "b"), new byte[4096]);
        journal.Point = journal.Point with { Next = 90 };
        journal.Changes = [new(aliasesId, Native.Stat(scanRoot).Id, "aliases", 0x2000)];
        hashed = 0;
        Test("Directory replacement also invalidates normalized Windows-style paths", !(await Scan())[1] && hashed == 2);
        var record = Record(2, 9, 3, 12, "资源.blk");
        var parsed = ChangeJournal.Parse(record, "7", 10, 20);
        Test("USN records retain file identity, parent identity and Unicode names", parsed is [{ Id: "7:9", Parent: "7:3", Name: "资源.blk" }]);
        Test("Torn and unknown journal layouts fall back to scanning", ChangeJournal.Parse(record.AsSpan(0, record.Length - 1), "7", 10, 20) == null && ChangeJournal.Parse(Record(4, 1, 2, 12, "x"), "7", 10, 20) == null);
        Test("Out-of-order journal records cannot certify unchanged files", ChangeJournal.Parse(record.Concat(Record(2, 1, 2, 11, "x")).ToArray(), "7", 10, 20) == null);

        byte[] large = new byte[(8 << 20) + 13];
        new Random(158).NextBytes(large);
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(large).ToArray();
        var chunk = new Chunk { Id = "large", Size = large.Length, Md5 = Hashes.Digest(large), CompressedSize = encoded.Length, CompressedMd5 = Hashes.Digest(encoded) };
        var entryLarge = new Entry { Name = "large.bin", Size = large.Length, Md5 = chunk.Md5, Chunks = [chunk], Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
        using (var handler = new Handler(encoded))
        using (var official = new StreamingOfficial(GameCatalog.Get("genshin"), handler))
        {
            using var output = new MemoryStream();
            bool early = false;
            int maximum = 0;
            await official.StreamChunk(entryLarge, chunk, async (offset, bytes, token) => { if (offset == 0) early = handler.ReadBytes < encoded.Length; maximum = Math.Max(maximum, bytes.Length); output.Position = offset; await output.WriteAsync(bytes, token); }, io, default);
            Test("Large compressed chunks reach their destination before the full response is buffered", early && maximum <= BlockPipeline.PageSize && output.ToArray().SequenceEqual(large));
        }
        var settings = TestFixtures.Workspace(Path.Combine(root, "Streaming"), "genshin", "cn");
        string first = Path.Combine(settings.Root, "first"), second = Path.Combine(settings.Root, "second");
        Directory.CreateDirectory(settings.Root);
        using (var handler = new Handler(encoded))
        using (var official = new StreamingOfficial(settings.Game, handler))
        using (var engine = new Engine(settings, _ => { }, source: official))
        {
            await Task.WhenAll(engine.Reconstruct(entryLarge, first, [], []), engine.Reconstruct(entryLarge, second, [], []));
            Test("Concurrent large-block consumers share one streamed download and publish checked files", handler.Requests == 1 && Hashes.Digest(first) == chunk.Md5 && Hashes.Digest(second) == chunk.Md5 && Native.Stat(first).Id != Native.Stat(second).Id);
        }
        byte[] tiny = content[..4096];
        byte[] tinyEncoded = compressor.Wrap(tiny).ToArray();
        var tinyChunk = new Chunk { Id = "tiny", Size = tiny.Length, Md5 = Hashes.Digest(tiny), CompressedSize = tinyEncoded.Length, CompressedMd5 = Hashes.Digest(tinyEncoded) };
        byte[] mixedBytes = tiny.Concat(large).Concat(tiny).ToArray();
        var mixedEntry = entryLarge with { Name = "mixed.bin", Size = mixedBytes.Length, Md5 = Hashes.Digest(mixedBytes), Chunks = [tinyChunk, chunk with { Offset = tiny.Length }, tinyChunk with { Offset = tiny.Length + (long)large.Length }] };
        using (var official = new StreamingOfficial(settings.Game, new MixedHandler(encoded, tinyEncoded)))
        using (var engine = new Engine(settings, _ => { }, source: official))
        {
            string mixedTarget = Path.Combine(settings.Root, "mixed");
            await engine.Reconstruct(mixedEntry, mixedTarget, [], []);
            Test("Buffered small writes and concurrent streamed ranges preserve exact file offsets", Hashes.Digest(mixedTarget) == mixedEntry.Md5);
        }
        var mixedSettings = TestFixtures.Workspace(Path.Combine(root, "MixedCheckpoint"), "genshin", "cn");
        byte[] checkedBytes = new byte[22 << 20];
        new Random(712).NextBytes(checkedBytes);
        var checkedChunks = Enumerable.Range(0, 96).Select(i => new Chunk { Offset = i * 65536L, Size = 65536, Md5 = Hashes.Digest(checkedBytes.AsSpan(i * 65536, 65536).ToArray()) }).ToList();
        checkedChunks.AddRange(Enumerable.Range(0, 2).Select(i => new Chunk { Offset = (6L + i * 8) << 20, Size = 8 << 20, Md5 = Hashes.Digest(checkedBytes.AsSpan((6 + i * 8) << 20, 8 << 20).ToArray()) }));
        var checkedEntry = new Entry { Name = "mixed", Size = checkedBytes.Length, Md5 = Hashes.Digest(checkedBytes), Chunks = checkedChunks };
        using (var reuse = new BlockReuse())
        {
            var store = new RebuildStore(mixedSettings, reuse);
            string checkedTarget = Path.Combine(mixedSettings.Root, "target");
            using (var session = store.Open(checkedEntry, checkedTarget))
            {
                async Task SmallWrites()
                { for (int i = 0; i < 96; i++) { await session.Write(i, checkedBytes.AsMemory(i * 65536, 65536), default); await Task.Yield(); } }
                async Task LargeWrites(int index)
                {
                    var block = checkedChunks[index];
                    for (int offset = 0; offset < block.Size; offset += 262144)
                        await session.WriteRange(index, offset, checkedBytes.AsMemory((int)block.Offset + offset, 262144), default);
                    session.Commit(index, default);
                }
                await Task.WhenAll(SmallWrites(), LargeWrites(96), LargeWrites(97), Task.Run(async () => { for (int i = 0; i < 8; i++) { session.Checkpoint(); await Task.Yield(); } }));
                session.Checkpoint();
                session.CloseData();
                Test("Concurrent checkpoints serialize buffered writes without corrupting streamed offsets", Hashes.Digest(session.DataPath) == checkedEntry.Md5);
            }
            using var resumed = store.Open(checkedEntry, checkedTarget);
            Test("Mixed async writes leave a durable checkpoint that resumes all verified ranges", await resumed.Verify(default, (_, _) => { }) == checkedEntry.Size);
        }
        string cacheRoot = Path.Combine(root, "DestinationFailure");
        Directory.CreateDirectory(Path.Combine(cacheRoot, "chunks"));
        File.WriteAllBytes(Path.Combine(cacheRoot, "chunks", chunk.Md5 + ".zchunk"), encoded);
        var writeError = new IOException("fixture destination full");
        bool destinationFailed = false;
        try
        { await new ChunkCache(cacheRoot).Stream(chunk, (_, _, _) => throw writeError, io, default); }
        catch (BlockWriteFailure failure) { destinationFailed = ReferenceEquals(failure.InnerException, writeError); }
        Test("Destination write errors are terminal rather than treated as damaged source caches", destinationFailed);
        string badRoot = Path.Combine(root, "BadStream");
        var bad = TestFixtures.Workspace(badRoot, "genshin", "cn");
        Directory.CreateDirectory(badRoot);
        string live = Path.Combine(badRoot, "live");
        File.WriteAllText(live, "original");
        rejected = false;
        using (var official = new StreamingOfficial(bad.Game, new Handler(encoded)))
        using (var engine = new Engine(bad, _ => { }, source: official))
            try
            { await engine.Reconstruct(entryLarge with { Chunks = [chunk with { CompressedMd5 = new string('0', 32) }] }, live, [], []); }
            catch (InvalidDataException) { rejected = true; }
        Test("A compressed-checksum failure cannot publish streamed but uncommitted bytes", rejected && File.ReadAllText(live) == "original");
        byte[] other = (byte[])large.Clone();
        other[0] ^= 1;
        byte[] encodedOther = compressor.Wrap(other).ToArray();
        var splitSettings = TestFixtures.Workspace(Path.Combine(root, "SharedFailure"), "genshin", "cn");
        Directory.CreateDirectory(splitSettings.Root);
        string failedTarget = Path.Combine(splitSettings.Root, "failed"), survivor = Path.Combine(splitSettings.Root, "survivor");
        File.WriteAllText(failedTarget, "original");
        var slow = chunk with { Id = "slow" };
        var broken = chunk with { Id = "bad", Md5 = Hashes.Digest(other), CompressedSize = encodedOther.Length, CompressedMd5 = new string('0', 32) };
        var owner = entryLarge with { Name = "owner.bin", Size = other.Length + (long)large.Length, Md5 = Hashes.Digest(other.Concat(large).ToArray()), Chunks = [broken, slow with { Offset = other.Length }] };
        using (var handler = new SplitHandler(encoded, encodedOther))
        using (var official = new StreamingOfficial(splitSettings.Game, handler))
        using (var engine = new Engine(splitSettings, _ => { }, source: official))
        {
            var failed = engine.Reconstruct(owner, failedTarget, [], []);
            var survived = engine.Reconstruct(entryLarge with { Chunks = [slow] }, survivor, [], []);
            bool firstFailed = false;
            try
            { await failed; }
            catch (InvalidDataException) { firstFailed = true; }
            await survived;
            Test("A failed first consumer drains its writer while a sibling finishes the shared stream", firstFailed && handler.SlowRequests == 1 && File.ReadAllText(failedTarget) == "original" && Hashes.Digest(survivor) == chunk.Md5);
        }
        using (var cancelled = new CancellationTokenSource())
        using (var official = new StreamingOfficial(settings.Game, new Handler(encoded)))
        {
            int writes = 0;
            bool stopped = false;
            try
            { await official.StreamChunk(entryLarge, chunk, (_, _, _) => { writes++; cancelled.Cancel(); return Task.CompletedTask; }, io, cancelled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Test("Streaming cancellation stops between pages and releases the transfer", stopped && writes == 1);
        }
        string direct = Path.Combine(root, "direct");
        File.WriteAllBytes(direct, large);
        bool directAvailable = true;
        try
        { Test("Aligned native reads preserve an unaligned final EOF and full digest", DirectReader.Digest(direct, large.Length, default, null) == chunk.Md5); }
        catch (Win32Exception error) when (error.NativeErrorCode is 1 or 5 or 50 or 87) { directAvailable = false; Console.WriteLine("INFO Direct I/O unavailable; buffered fallback retained"); Test("Unsupported direct I/O keeps ordinary verification available", Hashes.Digest(direct) == chunk.Md5); }
        if (directAvailable)
        {
            rejected = false;
            try
            { DirectReader.Digest(direct, large.Length, default, null, Native.Stat(sourcePath).Id); }
            catch (IOException) { rejected = true; }
            using (var exclusive = File.OpenHandle(direct, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Test("Native direct verification rejects a different identity without leaking its guard", rejected && !exclusive.IsInvalid);
        }
        string calibrated = Path.Combine(root, "calibrated");
        using (var file = new FileStream(calibrated, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
            for (int i = 0; i < 32; i++)
                file.Write(large.AsSpan(0, 8 << 20));
        using (var expected = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5))
        {
            for (int i = 0; i < 32; i++)
                expected.AppendData(large.AsSpan(0, 8 << 20));
            Test("Large-file I/O calibration resets the original reader before complete verification", Hashes.Digest(calibrated) == Convert.ToHexStringLower(expected.GetHashAndReset()));
        }
        return passed;
    }
    static byte[] Record(ushort version, ulong id, ulong parent, long usn, string name)
    {
        byte[] text = Encoding.Unicode.GetBytes(name);
        int header = version == 3 ? 76 : 60;
        byte[] result = new byte[(header + text.Length + 7) & ~7];
        BinaryPrimitives.WriteInt32LittleEndian(result, result.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), version);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(8), id);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(version == 3 ? 24 : 16), parent);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(version == 3 ? 40 : 24), usn);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(header - 4), (ushort)text.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(header - 2), (ushort)header);
        text.CopyTo(result, header);
        return result;
    }
    sealed class Journal : IChangeJournal
    {
        public JournalPoint Point = new(1, 0, 10); public List<FileChange> Changes = []; public bool Lost, Unavailable;
        public JournalPoint? Capture(string root) => Unavailable ? null : Point;
        public IReadOnlyList<FileChange>? Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token) => Lost || previous.Id != current.Id || previous.Next < current.First ? null : Changes;
    }
    sealed class MixedHandler(byte[] large, byte[] tiny) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { await Task.Delay(10, token); return new(HttpStatusCode.OK) { Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith("tiny", StringComparison.Ordinal) ? tiny : large) }; }
    }
    sealed class SplitHandler(byte[] slow, byte[] bad) : HttpMessageHandler
    {
        public int SlowRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool delayed = request.RequestUri!.AbsolutePath.EndsWith("slow", StringComparison.Ordinal);
            if (delayed)
                Interlocked.Increment(ref SlowRequests);
            await Task.Delay(delayed ? 250 : 5, token);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(delayed ? slow : bad) };
        }
    }
    sealed class Handler(byte[] bytes) : HttpMessageHandler
    {
        public int Requests; public long ReadBytes;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Interlocked.Increment(ref Requests); await Task.Delay(30, token); return new(HttpStatusCode.OK) { Content = new StreamContent(new Tracked(bytes, read => Interlocked.Add(ref ReadBytes, read))) }; }
        sealed class Tracked(byte[] bytes, Action<int> read) : MemoryStream(bytes, false)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) { int count = await base.ReadAsync(buffer, token); read(count); return count; }
        }
    }
}
