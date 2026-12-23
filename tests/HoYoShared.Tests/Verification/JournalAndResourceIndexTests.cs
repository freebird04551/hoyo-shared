using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Text;
using HoYoShared.Core;
using Microsoft.Data.Sqlite;
using ZstdSharp;

internal static class JournalAndResourceIndexTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "JournalAndResourceIndex");
        var low = new MemoryPolicy(() => 0);
        var high = new MemoryPolicy(() => 16L << 30);
        tests.Check("Memory pressure bounds payloads while retaining room for the largest legacy block", low.HotBytes == 16 << 20 && low.PayloadBytes == 128 << 20 && low.Files == 2 && high.PayloadBytes == 512 << 20 && high.Files == 4);
        var content = FixtureBytes.Seeded(740, 8192);
        string sourcePath = Path.Combine(root, "source");
        FixtureBytes.Write(sourcePath, content);
        byte[] firstBlock = content[..4096], secondBlock = content[4096..];
        var parts = new[] { firstBlock, secondBlock }.Select(bytes => TestFixtures.ChunkAt(bytes, 0, bytes.Length)).ToArray();
        Entry One(string name, int i) => new() { Name = name, Size = 4096, Md5 = parts[i].Md5, Chunks = [parts[i]] };
        var manifest = new Manifest { Entries = [One("a", 0), One("b", 1)] };
        var candidates = new Dictionary<(string, int), List<LocalChunk>> { [(parts[0].Md5, 4096)] = [new(sourcePath, 0)], [(parts[1].Md5, 4096)] = [new(sourcePath, 4096)] };
        var windows = TaskReadPlan.Create(TestFixtures.ChunkKeys(manifest.Entries), candidates, 8192);
        int reads = 0;
        using (var reader = new LocalChunkReader { ReadIssued = (_, _) => reads++ })
        {
            foreach (var (i, part) in parts.Index())
            {
                var bytes = await reader.Read(sourcePath, i * 4096, part.Size, default, windows[(part.Md5, part.Size)]);
                TestRun.Assert(Hashes.DigestMemory(bytes) == part.Md5);
            }
            tests.Check("Separate target files share one source-order read window", reads == 1 && windows.Count == 2);
        }
        using (var reuse = new BlockReuse(low))
        {
            var blocks = Enumerable.Range(0, 18).Select(i =>
            {
                byte[] bytes = new byte[1 << 20];
                bytes[0] = (byte)i;
                return (Bytes: bytes, Chunk: TestFixtures.ChunkAt(bytes, 0, bytes.Length));
            }).ToArray();
            reuse.Plan(new() { [(blocks[0].Chunk.Md5, blocks[0].Chunk.Size)] = 10 });
            foreach (var block in blocks.Take(17))
                reuse.Remember(block.Chunk, block.Bytes);
            tests.Check("Future reuse protects useful old blocks ahead of one-use buffers", reuse.Hot(blocks[0].Chunk) != null && reuse.Hot(blocks[1].Chunk) == null);
            for (int i = 0; i < 10; i++)
                reuse.Consumed(blocks[0].Chunk);
            reuse.Remember(blocks[17].Chunk, blocks[17].Bytes);
            tests.Check("Consumed blocks become eligible for normal bounded eviction", reuse.Hot(blocks[0].Chunk) == null);
        }
        var io = new IoScheduler(_ => ("fixture", false));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = io.Network(async () => { entered.SetResult(); await held.Task; return true; }, default, 1);
        await entered.Task;
        tests.Check("Network waits do not consume independent CPU scheduling permits", await io.Decode(() => Task.FromResult(7), default, 1) == 7 && !network.IsCompleted);
        held.SetResult();
        await network;

        File.WriteAllBytes(Path.Combine(root, "a"), firstBlock);
        File.WriteAllBytes(Path.Combine(root, "b"), secondBlock);
        int probes = 0;
        var disk = new IoScheduler(_ => { probes++; return ("hdd", true); });
        tests.Check("Only seek-heavy rebuild volumes wait for adjacent writes",
            disk.HasSeekPenalty(sourcePath) && !io.HasSeekPenalty(sourcePath)
            && !new IoScheduler(_ => ("unknown", null)).HasSeekPenalty(sourcePath));
        tests.Check("Write ordering reuses the device description across files",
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
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(
                () => cancelledRead);
            tests.Check("Queued HDD reads follow source offsets and remove cancelled requests", stopped && order.SequenceEqual([100, 200, 300]));
        }
        string data = Path.Combine(root, "Index");
        string indexPath = Path.Combine(data, WorkspaceLayout.ResourceIndex);
        using (var index = new ResourceIndex(data))
        {
            var result = new Dictionary<(string, int), List<LocalChunk>>();
            index.Add(result, manifest, root, [(parts[1].Md5, 4096)], default);
            tests.Check("Persistent block lookup returns only requested target hashes", result.Count == 1 && result.Single().Value.Single().Path == Path.Combine(root, "b"));
            string before = Native.Stat(indexPath).Fingerprint;
            result.Clear();
            index.Add(result, manifest, root, [(parts[0].Md5, 4096)], default);
            tests.Check("Unchanged persistent catalogs are queried without rewriting their database", Native.Stat(indexPath).Fingerprint == before && result.Count == 1);
            var db = new TestDatabase(indexPath);
            var sample = new { name = "资源/数据.bin", value = 1 };
            index.SaveSnapshots((root + "|files", sample));
            string json = System.Text.Json.JsonSerializer.Serialize(sample);
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            tests.Check("Scan snapshots retain the original JSON text and SHA256",
                db.Read("SELECT typeof(payload),payload,digest FROM scans WHERE root LIKE '%|FILES'") == $"text|{json}|{digest}");
            index.SaveSnapshots((root + "|cursor", new JournalPoint(1, 0, 10)));
            index.Prune([]);
            tests.Check("Retired client catalogs and scan cursors are pruned together", index.Snapshot<JournalPoint>(root + "|cursor") == null);
            index.SaveSnapshots((root + "|files", new Dictionary<string, int> { ["value"] = 1 }), (root + "|cursor", new JournalPoint(1, 0, 10)));
            db.Execute("CREATE TRIGGER fail_cursor BEFORE INSERT ON scans WHEN NEW.root LIKE '%|CURSOR' BEGIN SELECT RAISE(ABORT,'fixture'); END");
            bool failed = TestRun.FailsWith<SqliteException>(() =>
                index.SaveSnapshots((root + "|files", new Dictionary<string, int> { ["value"] = 2 }), (root + "|cursor", new JournalPoint(1, 0, 20))));
            tests.Check("A failed cursor commit also rolls back its file-identity snapshot", failed
                && index.Snapshot<Dictionary<string, int>>(root + "|files")!["value"] == 1
                && index.Snapshot<JournalPoint>(root + "|cursor")!.Next == 10);
            db.Execute("DROP TRIGGER fail_cursor; UPDATE scans SET digest='damaged' WHERE root LIKE '%|FILES'");
            tests.Check("A damaged snapshot checksum is present but cannot certify any files",
                index.Snapshot<Dictionary<string, int>>(root + "|files", out bool present) == null && present);
            index.Add([], manifest, root, [], default);
        }
        File.SetAttributes(indexPath, FileAttributes.ReadOnly);
        string unchanged = Native.Stat(indexPath).Fingerprint;
        try
        { using var readOnly = new ResourceIndex(data); var result = new Dictionary<(string, int), List<LocalChunk>>(); readOnly.Add(result, manifest, root, [(parts[0].Md5, 4096)], default); readOnly.Prune([root]); tests.Check("Read-only catalogs allow unchanged lookups without a write transaction", result.Count == 1 && Native.Stat(indexPath).Fingerprint == unchanged); }
        finally { File.SetAttributes(indexPath, FileAttributes.Normal); }
        string alias = Path.Combine(root, "index-alias");
        Native.Link(indexPath, alias);
        bool RejectsIndex(string directory)
        {
            using var index = new ResourceIndex(directory);
            return TestRun.FailsWith<IOException>(() => index.Add([], manifest, root, [], default));
        }
        tests.Check("Persistent metadata never writes through a hardlinked index", RejectsIndex(data) && Native.Stat(alias).Links == 2);
        File.Delete(alias);
        string foreignDir = Path.Combine(root, "Foreign");
        Directory.CreateDirectory(foreignDir);
        string foreignPath = Path.Combine(foreignDir, WorkspaceLayout.ResourceIndex);
        new TestDatabase(foreignPath).Execute("PRAGMA application_id=42; CREATE TABLE keep(value)");
        string foreignDigest = Hashes.Digest(foreignPath);
        tests.Check("Foreign resource databases are preserved instead of being initialized", RejectsIndex(foreignDir) && Hashes.Digest(foreignPath) == foreignDigest);

        string scanRoot = Path.Combine(root, "Scan"), scanData = Path.Combine(root, "ScanData");
        var entries = new[] { One("sub/a", 0), One("sub/b", 1) };
        string sub = Path.Combine(scanRoot, "sub"), changed = Path.Combine(sub, "b");
        FixtureBytes.Write(Path.Combine(sub, "a"), firstBlock);
        File.WriteAllBytes(changed, secondBlock);
        var journal = new TestJournal();
        using var resource = new ResourceIndex(scanData);
        async Task<(bool[] Results, int Hashed)> Scan(bool full = false, Action? onFirstRead = null, ResourceIndex? index = null)
        {
            int hashed = 0;
            using var hashes = new Hashes(scanData, progress: (_, read) =>
            {
                if (read == 0 && Interlocked.Increment(ref hashed) == 1) onFirstRead?.Invoke();
            });
            var scan = new VerificationScan(hashes, io, new(_ => { }), index ?? resource, journal);
            return (await scan.Run(scanRoot, entries, "核对", full, false, default), hashed);
        }
        tests.Check("A first journal-aware scan establishes a checked baseline", await Scan() is ([true, true], 2));
        string scanIndex = Path.Combine(scanData, WorkspaceLayout.ResourceIndex);
        string snapshotFingerprint = Native.Stat(scanIndex).Fingerprint;
        tests.Check("Covered unchanged files skip content verification on the next invocation", await Scan() is ([true, true], 0));
        tests.Check("An unchanged journal checkpoint does not rewrite its metadata database", Native.Stat(scanIndex).Fingerprint == snapshotFingerprint);
        journal.Point = journal.Point with { Next = 15 };
        journal.Changes = [new("unrelated", "elsewhere", "x", 1)];
        tests.Check("An unrelated change advances only the scan cursor without hashing",
            await Scan() is ([true, true], 0) && resource.Snapshot<JournalPoint>(scanRoot + "|cursor")!.Next == 15);
        DateTime stamp = File.GetLastWriteTimeUtc(changed);
        string changedId = Native.Stat(changed).Id;
        File.WriteAllBytes(changed, new byte[4096]);
        File.SetLastWriteTimeUtc(changed, stamp);
        journal.Changes = [new(changedId, Native.Stat(sub).Id, "b", 1)];
        journal.Point = journal.Point with { Next = 20 };
        tests.Check("Journal dirtiness forces content verification even when a timestamp was restored",
            await Scan() is ([true, false], 1));
        journal.Changes = [];
        tests.Check("A failed full verification detects unreported edits and preserves the old cursor",
            await Scan(true) is ([true, false], 2) && resource.Snapshot<JournalPoint>(scanRoot + "|cursor")!.Next == 15);
        journal.Lost = true;
        tests.Check("Lost journal coverage forces a full fresh scan instead of trusting old timestamps",
            await Scan() is ([true, false], 2));
        File.WriteAllBytes(changed, secondBlock);
        journal.Lost = false;
        journal.Point = journal.Point with { Id = 2, Next = 30 };
        tests.Check("A recreated journal rebuilds the scan baseline", await Scan() is ([true, true], 2));
        var metrics = OperationMetrics.Active.Value = new OperationMetrics();
        try
        {
            var scan = new IncrementalScan(scanRoot, resource, journal);
            tests.Check("Full verification preparation does not query old snapshots",
                scan.Prepare(entries, new bool[entries.Length], true, default) == 0 && metrics.SqlReads == 0);
        }
        finally { OperationMetrics.Active.Value = null; }
        journal.Point = journal.Point with { Next = 31 };
        tests.Check("Explicit full verification never skips journal-covered files",
            await Scan(true, () => journal.Point = journal.Point with { Next = 32 }) is ([true, true], 2));
        tests.Check("Full verification publishes the cursor captured before content reads",
            resource.Snapshot<JournalPoint>(scanRoot + "|cursor")!.Next == 31);
        using (var foreign = new ResourceIndex(foreignDir))
            tests.Check("Publishing a full verification snapshot leaves a foreign database untouched",
                await Scan(true, index: foreign) is ([true, true], 2) && Hashes.Digest(foreignPath) == foreignDigest);
        void ReplaceDirectory(string path, long next)
        {
            string oldId = Native.Stat(path).Id;
            Directory.Move(path, path + "-old");
            FixtureBytes.Write(Path.Combine(path, "a"), firstBlock);
            File.WriteAllBytes(Path.Combine(path, "b"), new byte[4096]);
            journal.Point = journal.Point with { Next = next };
            journal.Changes = [new(oldId, Native.Stat(scanRoot).Id, Path.GetFileName(path), 0x2000)];
        }
        ReplaceDirectory(sub, 40);
        tests.Check("A replaced directory invalidates all expected descendants", await Scan() is ([true, false], 2));
        File.WriteAllBytes(changed, secondBlock);
        await Scan();
        journal.Changes = [];
        string aliases = Path.Combine(scanRoot, "aliases");
        string a = Path.Combine(aliases, "a"), b = Path.Combine(aliases, "b");
        FixtureBytes.Write(a, firstBlock);
        Native.Link(a, b);
        entries = [One("aliases/a", 0), One("aliases/b", 0)];
        journal.Point = journal.Point with { Next = 50 };
        await Scan();
        stamp = File.GetLastWriteTimeUtc(a);
        File.WriteAllBytes(a, new byte[4096]);
        File.SetLastWriteTimeUtc(a, stamp);
        journal.Point = journal.Point with { Next = 60 };
        journal.Changes = [new(Native.Stat(a).Id, Native.Stat(aliases).Id, "a", 1)];
        tests.Check("One changed physical identity invalidates every tracked hardlink alias", await Scan() is ([false, false], 2));
        File.WriteAllBytes(a, firstBlock);
        journal.Changes = [];
        journal.Point = new(3, 0, 70);
        await Scan(onFirstRead: () =>
        {
            journal.Point = journal.Point with { Next = 80 };
            journal.Changes = [new(Native.Stat(a).Id, Native.Stat(aliases).Id, "a", 1)];
        });
        tests.Check("Scan checkpoints retain the starting cursor when changes arrive during verification", resource.Snapshot<JournalPoint>(scanRoot + "|cursor")!.Next == 70);
        tests.Check("Changes made during the previous scan are checked on the next invocation", (await Scan()).Hashed == 2);
        journal.Unavailable = true;
        tests.Check("Losing journal permissions verifies afresh and retires the unusable checkpoint", (await Scan()).Hashed == 2 && resource.Snapshot<JournalPoint>(scanRoot + "|cursor") == null);
        journal.Unavailable = false;
        journal.Changes = [];
        entries = [One("aliases\\a", 0), One("aliases\\b", 0)];
        await Scan();
        tests.Check("Windows separators use the same journal identity namespace as manifest slashes", await Scan() is ([true, true], 0));
        ReplaceDirectory(aliases, 90);
        tests.Check("Directory replacement also invalidates normalized Windows-style paths", await Scan() is ([true, false], 2));
        var record = Record(2, 9, 3, 12, "资源.blk");
        List<FileChange> parsed = [];
        tests.Check("USN records retain file identity, parent identity and Unicode names",
            ChangeJournal.TryAppend(record, "7", 10, 20, parsed) && parsed is [{ Id: "7:9", Parent: "7:3", Name: "资源.blk" }]);
        tests.Check("Consecutive USN batches retain earlier entries and exclude the end cursor",
            ChangeJournal.TryAppend([.. Record(3, 10, 4, 15, "b"), .. Record(2, 11, 4, 20, "c")], "7", 15, 20, parsed)
            && parsed is [{ Id: "7:9" }, { Id: "7:10", Parent: "7:4", Name: "b" }]);
        tests.Check("Torn and unknown journal layouts fall back to scanning",
            !ChangeJournal.TryAppend(record.AsSpan(0, record.Length - 1), "7", 10, 20, [])
            && !ChangeJournal.TryAppend(Record(4, 1, 2, 12, "x"), "7", 10, 20, []));
        tests.Check("Out-of-order journal records cannot certify unchanged files",
            !ChangeJournal.TryAppend([.. record, .. Record(2, 1, 2, 11, "x")], "7", 10, 20, []));

        var large = FixtureBytes.Seeded(158, (8 << 20) + 13);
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
            tests.Check("Large compressed chunks reach their destination before the full response is buffered", early && maximum <= BlockPipeline.PageSize && output.Matches(large));
        }
        var settings = TestFixtures.Workspace(Path.Combine(root, "Streaming"), "genshin", "cn");
        string first = Path.Combine(settings.Root, "first"), second = Path.Combine(settings.Root, "second");
        Directory.CreateDirectory(settings.Root);
        using (var handler = new Handler(encoded))
        using (var official = new StreamingOfficial(settings.Game, handler))
        using (var engine = new Engine(settings, _ => { }, source: official))
        {
            await Task.WhenAll(engine.RebuildStandalone(entryLarge, first, []), engine.RebuildStandalone(entryLarge, second, []));
            tests.Check("Concurrent large-block consumers share one streamed download and publish checked files", handler.Requests == 1 && Hashes.Digest(first) == chunk.Md5 && Hashes.Digest(second) == chunk.Md5 && Native.Stat(first).Id != Native.Stat(second).Id);
        }
        byte[] tinyEncoded = compressor.Wrap(firstBlock).ToArray();
        var tinyChunk = parts[0] with { Id = "tiny", CompressedSize = tinyEncoded.Length, CompressedMd5 = Hashes.Digest(tinyEncoded) };
        byte[] mixedBytes = [.. firstBlock, .. large, .. firstBlock];
        var mixedEntry = entryLarge with { Name = "mixed.bin", Size = mixedBytes.Length, Md5 = Hashes.Digest(mixedBytes),
            Chunks = [tinyChunk, chunk with { Offset = tinyChunk.Size }, tinyChunk with { Offset = tinyChunk.Size + (long)large.Length }] };
        using (var official = new StreamingOfficial(settings.Game, new MixedHandler(encoded, tinyEncoded)))
        using (var engine = new Engine(settings, _ => { }, source: official))
        {
            string mixedTarget = Path.Combine(settings.Root, "mixed");
            await engine.RebuildStandalone(mixedEntry, mixedTarget, []);
            tests.Check("Buffered small writes and concurrent streamed ranges preserve exact file offsets", Hashes.Digest(mixedTarget) == mixedEntry.Md5);
        }
        var mixedSettings = TestFixtures.Workspace(Path.Combine(root, "MixedCheckpoint"), "genshin", "cn");
        var checkedBytes = FixtureBytes.Seeded(712, 22 << 20);
        var checkedChunks = Enumerable.Range(0, 96).Select(i => TestFixtures.ChunkAt(checkedBytes, i * 65536, 65536)).ToList();
        checkedChunks.AddRange(Enumerable.Range(0, 2).Select(i => TestFixtures.ChunkAt(checkedBytes, (6 + i * 8) << 20, 8 << 20)));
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
                tests.Check("Concurrent checkpoints serialize buffered writes without corrupting streamed offsets", Hashes.Digest(session.DataPath) == checkedEntry.Md5);
            }
            using var resumed = store.Open(checkedEntry, checkedTarget);
            tests.Check("Mixed async writes leave a durable checkpoint that resumes all verified ranges", await resumed.Verify(default, (_, _) => { }) == checkedEntry.Size);
        }
        string cacheRoot = Path.Combine(root, "DestinationFailure");
        FixtureBytes.Write(Path.Combine(cacheRoot, WorkspaceLayout.ChunksFolder, chunk.Md5 + ".zchunk"), encoded);
        var writeError = new IOException("fixture destination full");
        tests.Check("Destination write errors are terminal rather than treated as damaged source caches", await TestRun.FailsWithAsync(
            () => new ChunkCache(cacheRoot).Stream(chunk, (_, _, _) => throw writeError, io, default),
            error => error is BlockWriteFailure && ReferenceEquals(error.InnerException, writeError)));
        string badRoot = Path.Combine(root, "BadStream");
        var bad = TestFixtures.Workspace(badRoot, "genshin", "cn");
        string live = Path.Combine(badRoot, "live");
        FixtureBytes.Write(live, "original");
        bool rejected;
        using (var official = new StreamingOfficial(bad.Game, new Handler(encoded)))
        using (var engine = new Engine(bad, _ => { }, source: official))
            rejected = await TestRun.FailsWithAsync<InvalidDataException>(() => engine.RebuildStandalone(
                entryLarge with { Chunks = [chunk with { CompressedMd5 = new string('0', 32) }] }, live, []));
        tests.Check("A compressed-checksum failure cannot publish streamed but uncommitted bytes", rejected && File.ReadAllText(live) == "original");
        byte[] other = (byte[])large.Clone();
        other[0] ^= 1;
        byte[] encodedOther = compressor.Wrap(other).ToArray();
        var splitSettings = TestFixtures.Workspace(Path.Combine(root, "SharedFailure"), "genshin", "cn");
        string failedTarget = Path.Combine(splitSettings.Root, "failed"), survivor = Path.Combine(splitSettings.Root, "survivor");
        FixtureBytes.Write(failedTarget, "original");
        var slow = chunk with { Id = "slow" };
        var broken = chunk with { Id = "bad", Md5 = Hashes.Digest(other), CompressedSize = encodedOther.Length, CompressedMd5 = new string('0', 32) };
        var owner = entryLarge with { Name = "owner.bin", Size = other.Length + (long)large.Length, Md5 = Hashes.Digest(other.Concat(large).ToArray()), Chunks = [broken, slow with { Offset = other.Length }] };
        using (var handler = new SplitHandler(encoded, encodedOther))
        using (var official = new StreamingOfficial(splitSettings.Game, handler))
        using (var engine = new Engine(splitSettings, _ => { }, source: official))
        {
            var failed = engine.RebuildStandalone(owner, failedTarget, []);
            var survived = engine.RebuildStandalone(entryLarge with { Chunks = [slow] }, survivor, []);
            bool firstFailed = await TestRun.FailsWithAsync<InvalidDataException>(
                () => failed);
            await survived;
            tests.Check("A failed first consumer drains its writer while a sibling finishes the shared stream", firstFailed && handler.SlowRequests == 1 && File.ReadAllText(failedTarget) == "original" && Hashes.Digest(survivor) == chunk.Md5);
        }
        using (var cancelled = new CancellationTokenSource())
        using (var official = new StreamingOfficial(settings.Game, new Handler(encoded)))
        {
            int writes = 0;
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => official.StreamChunk(entryLarge, chunk,
                (_, _, _) => { writes++; cancelled.Cancel(); return Task.CompletedTask; }, io, cancelled.Token));
            tests.Check("Streaming cancellation stops between pages and releases the transfer", stopped && writes == 1);
        }
        string direct = Path.Combine(root, "direct");
        File.WriteAllBytes(direct, large);
        bool directAvailable = true;
        try
        {
            tests.Check("Aligned native reads preserve an unaligned final EOF and full digest",
                DirectReader.Digest(direct, large.Length, default, null, Native.Stat(direct).Id) == chunk.Md5);
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 1 or 5 or 50 or 87) { directAvailable = false; Console.WriteLine("INFO Direct I/O unavailable; buffered fallback retained"); tests.Check("Unsupported direct I/O keeps ordinary verification available", Hashes.Digest(direct) == chunk.Md5); }
        if (directAvailable)
        {
            rejected = TestRun.FailsWith<IOException>(
                () => DirectReader.Digest(direct, large.Length, default, null, Native.Stat(sourcePath).Id));
            tests.Check("Native direct verification rejects a different identity without leaking its guard", rejected && TestFixtures.CanOpenExclusively(direct));
        }
        string calibrated = Path.Combine(root, "calibrated");
        using (var file = new FileStream(calibrated, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
            for (int i = 0; i < 32; i++)
                file.Write(large.AsSpan(0, 8 << 20));
        using (var expected = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5))
        {
            for (int i = 0; i < 32; i++)
                expected.AppendData(large.AsSpan(0, 8 << 20));
            tests.Check("Large-file I/O calibration resets the original reader before complete verification", Hashes.Digest(calibrated) == Convert.ToHexStringLower(expected.GetHashAndReset()));
        }
        return tests.Passed;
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
