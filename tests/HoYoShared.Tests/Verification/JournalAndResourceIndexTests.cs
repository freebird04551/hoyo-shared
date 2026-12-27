using System.Buffers.Binary;
using System.ComponentModel;

internal static class JournalAndResourceIndexTests
{
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.PathFor("JournalAndResourceIndex");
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
        var candidates = new Dictionary<ChunkKey, List<LocalChunk>> { [(parts[0].Md5, 4096)] = [new(sourcePath, 0)], [(parts[1].Md5, 4096)] = [new(sourcePath, 4096)] };
        var windows = TaskReadPlan.Create(candidates, 8192);
        int reads = 0;
        using (var reader = new LocalChunkReader { ReadIssued = (_, _) => reads++ })
        {
            foreach (var (i, part) in parts.Index())
            {
                var bytes = await reader.Read(sourcePath, i * 4096, part.Size, default, windows[part.Key]);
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
            tests.Check("The last consumer releases hot data immediately", reuse.Hot(blocks[0].Chunk) == null);
        }
        var io = new IoScheduler(_ => ("fixture", false)) { Policy = high };
        var held = TestRun.Signal();
        var entered = TestRun.Signal();
        var network = io.Network(async () => { entered.SetResult(); await held.Task; return true; }, default, 1);
        await entered.Task;
        tests.Check("Network waits do not consume independent CPU scheduling permits", await io.Decode(() => Task.FromResult(7), default, 1) == 7 && !network.IsCompleted);
        held.SetResult();
        await network;

        File.WriteAllBytes(Path.Combine(root, "a"), firstBlock);
        File.WriteAllBytes(Path.Combine(root, "b"), secondBlock);
        int probes = 0;
        var disk = new IoScheduler(_ => { probes++; return ("hdd", true); });
        var window = io.ReadAhead(sourcePath);
        int initial = window();
        io.Retry();
        tests.Check("Read-ahead leaves room for peers and follows disk limits and network backoff", initial == 7 && window() == 6 && disk.ReadAhead(sourcePath)() == 2);
        io.Policy = low;
        tests.Check("Read-ahead reacts to memory pressure", window() == 3);
        io.Policy = high;
        tests.Check("Only seek-heavy rebuild volumes wait for adjacent writes",
            disk.HasSeekPenalty(sourcePath) && !io.HasSeekPenalty(sourcePath)
            && !new IoScheduler(_ => ("unknown", null)).HasSeekPenalty(sourcePath));
        tests.Check("Write ordering reuses the device description across files",
            disk.HasSeekPenalty(Path.Combine(root, "b")) && probes == 1);
        tests.Check("Only large update scans on known SSDs prefetch metadata",
            io.CanPrefetch(sourcePath, 64) && !io.CanPrefetch(sourcePath, 2) && !disk.CanPrefetch(sourcePath, 64)
            && !new IoScheduler(_ => ("unknown", null)).CanPrefetch(sourcePath, 64));
        var releaseRead = TestRun.Signal();
        var firstRead = TestRun.Signal();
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
            var result = new Dictionary<ChunkKey, List<LocalChunk>>();
            index.Add(result, manifest, root, [(parts[1].Md5, 4096)], default);
            tests.Check("Persistent block lookup returns only requested target hashes", result.Count == 1 && result.Single().Value.Single().Path == Path.Combine(root, "b"));
            string before = Native.Stat(indexPath).Fingerprint;
            result.Clear();
            index.Add(result, manifest, root, [(parts[0].Md5, 4096)], default);
            tests.Check("Unchanged persistent catalogs are queried without rewriting their database", Native.Stat(indexPath).Fingerprint == before && result.Count == 1);
            var peer = Directory.CreateDirectory(Path.Combine(root, "peer")).FullName;
            Native.Link(Path.Combine(root, "a"), Path.Combine(peer, "a"));
            var batch = new ResourceIndex.QueryBatch();
            index.Add(result, manifest, peer, [parts[0].Key], default, queryBatch: batch);
            tests.Check("Hard-linked names use one candidate slot and retain a fallback path",
                result[parts[0].Key].Single().Aliases?.Single() == Path.Combine(peer, "a"));
            var copy = Directory.CreateDirectory(Path.Combine(root, "copy")).FullName;
            File.Copy(Path.Combine(root, "a"), Path.Combine(copy, "a"));
            index.Add(result, manifest, copy, [parts[0].Key], default, queryBatch: batch);
            tests.Check("Three regions reuse one file identity lookup per candidate path", batch.Count == 3);
            tests.Check("Independent copies remain available for block recovery", result[parts[0].Key].Count == 2);
            using (var queries = OperationMetrics.Start())
            {
                var replay = new Dictionary<ChunkKey, List<LocalChunk>>();
                index.Add(replay, manifest, root, [parts[0].Key], default, queryBatch: batch);
                tests.Check("An identical catalog only checks its signature and resolves paths in its own region",
                    queries.SqlReads == 1 && replay[parts[0].Key].Single().Path == Path.Combine(root, "a"));
                replay.Clear();
                index.Add(replay, manifest with { Entries = [One("b", 0)] }, copy, [parts[0].Key], default, queryBatch: batch);
                tests.Check("A changed region cannot replay a different catalog's relative paths", replay.Count == 0);
                long beforeReplay = queries.SqlReads;
                index.Add(replay, manifest, peer, [parts[0].Key], default, queryBatch: batch);
                tests.Check("Interleaved catalogs reuse block rows but resolve the current region's own path",
                    queries.SqlReads == beforeReplay + 1 && replay[parts[0].Key].Single().Path == Path.Combine(peer, "a"));
            }
            // Restore the copy's deliberately changed catalog before measuring unchanged reads.
            index.Add(new(), manifest, copy, [], default);
            using (var queries = OperationMetrics.Start())
            {
                var regionsBatch = new ResourceIndex.QueryBatch([root, peer, copy]);
                var regionalMatches = new Dictionary<ChunkKey, List<LocalChunk>>();
                index.Add(regionalMatches, manifest, root, [parts[0].Key], default, queryBatch: regionsBatch);
                long initialReads = queries.SqlReads;
                index.Add(regionalMatches, manifest, peer, [parts[0].Key], default, queryBatch: regionsBatch);
                index.Add(regionalMatches, manifest, copy, [parts[0].Key], default, queryBatch: regionsBatch);
                tests.Check("One signature query covers multiple roots without losing independent sources",
                    initialReads == 2 && initialReads == queries.SqlReads && regionalMatches[parts[0].Key].Count == 2);
            }
            var oversized = new Manifest { Entries = [One("a", 0) with { Size = 4097L * 4096,
                Chunks = Enumerable.Range(0, 4097).Select(i => parts[i == 4096 ? 1 : 0] with { Offset = 4096L * i }).ToList() }] };
            var overflow = new ResourceIndex.QueryBatch();
            foreach (var region in new[] { peer, copy })
            {
                result.Clear();
                index.Add(result, oversized, region, [parts[0].Key, parts[1].Key], default, queryBatch: overflow);
                tests.Check("Oversized catalogs stream all rows with a bounded batch in " + Path.GetFileName(region),
                    overflow.Matches.Single().Value == null && result[parts[1].Key].Single().Path == Path.Combine(region, "a"));
            }
            var db = new TestDatabase(indexPath);
            ResourceIndex.Catalog Region(string path, Manifest m) => new(path, m, CatalogSignatures.Create(m.Entries, default), path);
            var regions = new[] { Region(root, manifest), Region(peer, manifest) };
            index.Prune([]);
            using (var commits = OperationMetrics.Start())
            {
                var invalid = manifest with { Entries = [One("a", 0), One("A", 1)] };
                tests.Check("A failed second region rolls back the whole catalog refresh",
                    TestRun.FailsWith<InvalidDataException>(() => index.Refresh([regions[0], Region(peer, invalid)], _ => { }, default))
                    && db.Read("SELECT COUNT(*) FROM catalogs") == "0");
                index.Refresh(regions, _ => { }, default);
                long readsBefore = commits.SqlReads;
                index.Refresh(regions, _ => { }, default);
                tests.Check("Unchanged regions share a single catalog signature query", commits.SqlReads == readsBefore + 1);
                index.Prune([root, peer]);
                tests.Check("One query checks both catalog and scan cleanup without a write", commits.SqlReads == readsBefore + 2 && commits.SqlCommits == 1);
                tests.Check("Changed catalogs share one commit and unchanged regions need none",
                    commits.SqlCommits == 1 && db.Read("SELECT COUNT(*) FROM catalogs") == "2");
            }
            var sample = new { name = "资源/数据.bin", value = 1 };
            index.SaveSnapshots(default, (root + "|files", sample));
            string json = JsonSerializer.Serialize(sample);
            string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            tests.Check("Scan snapshots retain the original JSON text and SHA256",
                db.Read("SELECT typeof(payload),payload,digest FROM scans WHERE root LIKE '%|FILES'") == $"text|{json}|{digest}");
            var snapshotData = Enumerable.Repeat(new string('x', 4096), 500).ToArray();
            index.SaveSnapshots(default, ("snapshotData", snapshotData));
            long startBytes = GC.GetAllocatedBytesForCurrentThread();
            index.SaveSnapshots(default, ("snapshotData", snapshotData), (root + "|cursor", new JournalPoint(1, 0, 10)));
            long savedBytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
            tests.Check($"Large pooled snapshots bind only the written prefix ({savedBytes} bytes allocated)",
                savedBytes < 1024 * 1024 && index.Snapshot<string[]>("snapshotData")!.SequenceEqual(snapshotData));
            using (var cancelRead = new CancellationTokenSource())
            {
                tests.Check("Large cancellable snapshots preserve the complete JSON value",
                    index.Snapshot<string[]>("snapshotData", cancelRead.Token)!.SequenceEqual(snapshotData));
                cancelRead.Cancel();
                tests.Check("A cancelled snapshot read does not consume the payload",
                    TestRun.FailsWith<OperationCanceledException>(() => index.Snapshot<string[]>("snapshotData", cancelRead.Token)));
            }
            var largeBody = new ScanSnapshot(1, new string('x', 600_000), [], []);
            index.SaveSnapshots(default, ("snapshotData", largeBody));
            using (var stop = new CancellationTokenSource())
            {
                var valid = index.Scan("snapshotData", root + "|cursor", new(1, 0, 20), stop.Token);
                tests.Check("A valid cursor and a large scan body are read together",
                    valid.Cursor?.Next == 10 && valid.Body?.RootId == largeBody.RootId);
            }
            long beforeExpired = GC.GetAllocatedBytesForCurrentThread();
            var expired = index.Scan("snapshotData", root + "|cursor", new(1, 11, 20), default);
            var absent = index.Scan("snapshotData", "missing-cursor", new(1, 0, 20), default);
            tests.Check("Missing or expired cursors skip large bodies", expired == default && absent == default
                && GC.GetAllocatedBytesForCurrentThread() - beforeExpired < 128 * 1024);
            index.Prune([]);
            tests.Check("Retired client catalogs and scan cursors are pruned together", index.Snapshot<JournalPoint>(root + "|cursor") == null);
            index.SaveSnapshots(default, (root + "|files", new Dictionary<string, int> { ["value"] = 1 }), (root + "|cursor", new JournalPoint(1, 0, 10)));
            bool SnapshotIntact() => index.Snapshot<JournalPoint>(root + "|cursor")?.Next == 10
                && index.Snapshot<Dictionary<string, int>>(root + "|files")?["value"] == 1;
            using var stopSnapshot = new CancellationTokenSource();
            int emitted = 0;
            IEnumerable<string> Oversized(bool cancel = false)
            {
                string part = new('x', 8192);
                while (emitted < 4096)
                {
                    if (cancel && emitted == 4) stopSnapshot.Cancel();
                    emitted++;
                    yield return part;
                }
            }
            tests.Check("Cancelling snapshot serialization retains the previous body and cursor",
                TestRun.FailsWith<OperationCanceledException>(() => index.SaveSnapshots(stopSnapshot.Token,
                    (root + "|cursor", new JournalPoint(1, 0, 50)), (root + "|files", Oversized(true)))) && emitted < 32 && SnapshotIntact());
            emitted = 0;
            tests.Check("Oversized snapshots stop serialization early and preserve both prior records",
                !index.SaveSnapshots(default, (root + "|cursor", new JournalPoint(1, 0, 99)), (root + "|files", Oversized())) && emitted < 4096 && SnapshotIntact());
            db.Execute("INSERT INTO scans VALUES('TOO_BIG',zeroblob(16777217),'bad')");
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            tests.Check("Oversized stored snapshots are rejected before allocating a managed payload",
                index.Snapshot<JournalPoint>("TOO_BIG") == null && GC.GetAllocatedBytesForCurrentThread() - allocated < 1024 * 1024);
            db.Execute("DELETE FROM scans WHERE root='TOO_BIG'");
            db.Execute("CREATE TRIGGER fail_cursor BEFORE INSERT ON scans WHEN NEW.root LIKE '%|CURSOR' BEGIN SELECT RAISE(ABORT,'fixture'); END");
            bool failed = TestRun.FailsWith<SqliteException>(() =>
                index.SaveSnapshots(default, (root + "|files", new Dictionary<string, int> { ["value"] = 2 }), (root + "|cursor", new JournalPoint(1, 0, 20))));
            tests.Check("A failed cursor commit also rolls back its file-identity snapshot", failed && SnapshotIntact());
            db.Execute("DROP TRIGGER fail_cursor; UPDATE scans SET digest='damaged' WHERE root LIKE '%|FILES'");
            tests.Check("A damaged snapshot checksum is present but cannot certify any files",
                index.Snapshot<Dictionary<string, int>>(root + "|files") == null && index.HasSnapshots(root + "|files"));
            index.Add([], manifest, root, [], default);
        }
        File.SetAttributes(indexPath, FileAttributes.ReadOnly);
        string unchanged = Native.Stat(indexPath).Fingerprint;
        try
        { using var readOnly = new ResourceIndex(data); var result = new Dictionary<ChunkKey, List<LocalChunk>>(); readOnly.Add(result, manifest, root, [(parts[0].Md5, 4096)], default); readOnly.Prune([root]); tests.Check("Read-only catalogs allow unchanged lookups without a write transaction", result.Count == 1 && Native.Stat(indexPath).Fingerprint == unchanged); }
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
        var progress = new List<string>();
        using var resource = new ResourceIndex(scanData);
        async Task<(bool[] Results, int Hashed)> Scan(bool full = false, Action? onFirstRead = null, ResourceIndex? index = null)
        {
            int hashed = 0;
            using var hashes = new Hashes(scanData, progress: (_, read) =>
            {
                if (read == 0 && Interlocked.Increment(ref hashed) == 1) onFirstRead?.Invoke();
            });
            progress.Clear();
            var scan = new VerificationScan(hashes, io, new(progress.Add), index ?? resource, journal);
            return (await scan.Run(scanRoot, entries, "核对", full, false, default), hashed);
        }
        using (var stop = new CancellationTokenSource())
        {
            var selection = (manifest with { ExcludedCategories = ["unused"] }).SelectFiles(stop.Token);
            stop.Cancel();
            tests.Check("Cancelling a filtered manifest stops selection", TestRun.FailsWith<OperationCanceledException>(
                () => selection.ToArray()));
        }
        tests.Check("A first journal-aware scan establishes a checked baseline", await Scan() is ([true, true], 2));
        string scanIndex = Path.Combine(scanData, WorkspaceLayout.ResourceIndex);
        string snapshotFingerprint = Native.Stat(scanIndex).Fingerprint;
        tests.Check("Covered unchanged files skip content verification on the next invocation", await Scan() is ([true, true], 0));
        tests.Check("A fully covered scan reports completion directly", progress.Count == 1 && progress[0].Contains("2/2 文件"));
        tests.Check("An unchanged journal checkpoint does not rewrite its metadata database", Native.Stat(scanIndex).Fingerprint == snapshotFingerprint);
        var originalEntries = entries;
        entries = [entries[0]];
        tests.Check("A smaller manifest drops retired names without rehashing the remaining file",
            await Scan() is ([true], 0) && resource.Snapshot<ScanSnapshot>(scanRoot + "|files")!.Files.Count == 1);
        entries = originalEntries;
        tests.Check("An expanded manifest verifies only the newly added name and persists it",
            await Scan() is ([true, true], 1) && await Scan() is ([true, true], 0));
        using (var hashes = new Hashes(scanData))
        {
            var scanner = new VerificationScan(hashes, io, new(_ => { }), resource, journal);
            string parent = Native.Stat(sub).Id;
            journal.Changes = [new(Native.Stat(changed).Id, parent, "b", 1)];
            await scanner.Run(scanRoot, entries, "核对", false, true, default);
            tests.Check("Partial verification retains unrelated link evidence for sharing",
                scanner.StableClients(default)?[scanRoot] is { Count: 1 } stable && stable.ContainsKey("sub/a"));
            journal.Changes = [new("replaced", parent, "A", 0x100)];
            tests.Check("Replaced names invalidate link evidence even with a new file ID",
                scanner.StableClients(default)?[scanRoot]?.Count == 0);
            journal.Lost = true;
            tests.Check("Lost coverage cannot certify any previously verified link", scanner.StableClients(default)?[scanRoot] == null);
            journal.Lost = false;
        }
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
        using (var metrics = OperationMetrics.Start())
        {
            var scan = new IncrementalScan(scanRoot, resource, journal);
            tests.Check("Full verification preparation does not query old snapshots",
                scan.Prepare(entries, null, default) == (0, 0L) && metrics.SqlReads == 0);
        }
        var oversizedScan = new IncrementalScan(scanRoot, resource, journal);
        var many = Enumerable.Range(0, 4096).Select(i => entries[0] with { Name = "flat" + i }).ToArray();
        oversizedScan.Prepare(many, null, default);
        string longId = new('1', 4096);
        foreach (var entry in many) oversizedScan.Verified(entry, longId);
        long beforeSave = GC.GetAllocatedBytesForCurrentThread();
        oversizedScan.Save(default);
        tests.Check("An oversized file map is rejected before sorting or touching the saved baseline",
            GC.GetAllocatedBytesForCurrentThread() - beforeSave < 65536 && !oversizedScan.HasBaseline
            && resource.Snapshot<ScanSnapshot>(scanRoot + "|files")!.Files.Count == entries.Length);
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
        using (var metrics = OperationMetrics.Start())
        {
            var fallback = new IncrementalScan(scanRoot, resource, journal);
            fallback.Prepare(entries, new bool[entries.Length], default);
            fallback.Save(default);
            tests.Check("No journal and no checkpoint need only one presence query", !fallback.RequireFresh && metrics.SqlReads == 1);
        }
        resource.SaveSnapshots(default, (scanRoot + "|cursor", journal.Point));
        tests.Check("An orphaned cursor still forces fresh checks without journal access",
            (await Scan()).Hashed == 2 && !resource.HasSnapshots(scanRoot + "|cursor"));
        journal.Unavailable = false;
        journal.Changes = [];
        entries = [One("aliases\\a", 0), One("aliases\\b", 0)];
        await Scan();
        tests.Check("Windows separators use the same journal identity namespace as manifest slashes", await Scan() is ([true, true], 0));
        ReplaceDirectory(aliases, 90);
        tests.Check("Directory replacement also invalidates normalized Windows-style paths", await Scan() is ([true, false], 2));
        var record = Record(2, 9, 3, 12, "资源.blk");
        List<FileChange> parsed = [];
        bool Collect(FileChange change) { parsed.Add(change); return true; }
        tests.Check("USN records retain file identity, parent identity and Unicode names",
            ChangeJournal.TryVisit(record, "7", 10, 20, Collect) && parsed is [{ Id: "7:9", Parent: "7:3", Name: "资源.blk" }]);
        tests.Check("Consecutive USN batches retain earlier entries and exclude the end cursor",
            ChangeJournal.TryVisit([.. Record(3, 10, 4, 15, "b"), .. Record(2, 11, 4, 20, "c")], "7", 15, 20, Collect)
            && parsed is [{ Id: "7:9" }, { Id: "7:10", Parent: "7:4", Name: "b" }]);
        int visits = 0;
        tests.Check("An invalidating journal entry stops processing the current batch",
            !ChangeJournal.TryVisit([.. record, .. record], "7", 10, 20, _ => ++visits != 1) && visits == 1);
        tests.Check("Torn and unknown journal layouts fall back to scanning",
            !ChangeJournal.TryVisit(record.AsSpan(0, record.Length - 1), "7", 10, 20, Collect)
            && !ChangeJournal.TryVisit(Record(4, 1, 2, 12, "x"), "7", 10, 20, Collect));
        tests.Check("Out-of-order journal records cannot certify unchanged files",
            !ChangeJournal.TryVisit([.. record, .. Record(2, 1, 2, 11, "x")], "7", 10, 20, Collect));

        var large = FixtureBytes.Seeded(158, (8 << 20) + 13);
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(large).ToArray();
        var chunk = TestFixtures.CompressedChunk("large", large, encoded);
        var entryLarge = new Entry { Name = "large.bin", Size = large.Length, Md5 = chunk.Md5, Chunks = [chunk], Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
        var handler = new Handler(encoded);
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
        var sharedHandler = new Handler(encoded);
        using (var engine = new Engine(settings, _ => { }, source: new StreamingOfficial(settings.Game, sharedHandler)))
        {
            await Task.WhenAll(engine.RebuildStandalone(entryLarge, first, []), engine.RebuildStandalone(entryLarge, second, []));
            tests.Check("Concurrent large-block consumers share one streamed download and publish checked files", sharedHandler.Requests == 1 && Hashes.Digest(first) == chunk.Md5 && Hashes.Digest(second) == chunk.Md5 && Native.Stat(first).Id != Native.Stat(second).Id);
        }
        byte[] tinyEncoded = compressor.Wrap(firstBlock).ToArray();
        var tinyChunk = parts[0] with { Id = "tiny", CompressedSize = tinyEncoded.Length, CompressedMd5 = Hashes.Digest(tinyEncoded) };
        byte[] mixedBytes = [.. firstBlock, .. large, .. firstBlock];
        var mixedEntry = entryLarge with { Name = "mixed.bin", Size = mixedBytes.Length, Md5 = Hashes.Digest(mixedBytes),
            Chunks = [tinyChunk, chunk with { Offset = tinyChunk.Size }, tinyChunk with { Offset = tinyChunk.Size + (long)large.Length }] };
        using (var engine = new Engine(settings, _ => { }, source: new StreamingOfficial(settings.Game, new SplitHandler("tiny", tinyEncoded, encoded, 10, 10))))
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
        using (var engine = new Engine(bad, _ => { }, source: new StreamingOfficial(bad.Game, new Handler(encoded))))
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
        var splitHandler = new SplitHandler("slow", encoded, encodedOther, 250, 5);
        using (var engine = new Engine(splitSettings, _ => { }, source: new StreamingOfficial(splitSettings.Game, splitHandler)))
        {
            var failed = engine.RebuildStandalone(owner, failedTarget, []);
            var survived = engine.RebuildStandalone(entryLarge with { Chunks = [slow] }, survivor, []);
            bool firstFailed = await TestRun.FailsWithAsync<InvalidDataException>(
                () => failed);
            await survived;
            tests.Check("A failed first consumer drains its writer while a sibling finishes the shared stream", firstFailed && splitHandler.MatchedRequests == 1 && File.ReadAllText(failedTarget) == "original" && Hashes.Digest(survivor) == chunk.Md5);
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
            using var stopRead = new CancellationTokenSource();
            tests.Check("Cancelled direct verification releases the pinned page and file",
                TestRun.FailsWith<OperationCanceledException>(() => DirectReader.Digest(direct, large.Length, stopRead.Token,
                    read => { if (read > 0) stopRead.Cancel(); }, Native.Stat(direct).Id)) && TestFixtures.CanOpenExclusively(direct));
            tests.Check("Native direct verification rejects a different identity without leaking its guard", rejected && TestFixtures.CanOpenExclusively(direct));
        }
        string calibrated = Path.Combine(root, "calibrated");
        using (var file = new FileStream(calibrated, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
            for (int i = 0; i < 32; i++)
                file.Write(large.AsSpan(0, 8 << 20));
        using (var expected = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            for (int i = 0; i < 32; i++)
                expected.AppendData(large.AsSpan(0, 8 << 20));
            tests.Check("Large-file I/O calibration resets the original reader before complete verification", Hashes.Digest(calibrated) == Convert.ToHexStringLower(expected.GetHashAndReset()));
        }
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

    sealed class SplitHandler(string suffix, byte[] match, byte[] other, int matchDelay, int otherDelay) : HttpMessageHandler
    {
        public int MatchedRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool matched = request.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal);
            if (matched) Interlocked.Increment(ref MatchedRequests);
            await Task.Delay(matched ? matchDelay : otherDelay, token);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(matched ? match : other) };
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
