using System.Net;
using HoYoShared.Core;

internal static class PerformanceTuningTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "PerformanceTuning");
        Workspace At(string name) => TestFixtures.Workspace(Path.Combine(root, name), "genshin", "cn");
        byte[] bytes = new byte[2 << 20];
        new Random(507).NextBytes(bytes);
        var chunk = new Chunk { Id = "block", Size = bytes.Length, CompressedSize = bytes.Length, Md5 = Hashes.Digest(bytes) };
        var entry = new Entry { Name = "payload", Size = bytes.Length, Md5 = chunk.Md5, Chunks = [chunk] };
        var settings = At("Ranges");
        using (var reuse = new BlockReuse())
        {
            var store = new RebuildStore(settings, reuse);
            using var session = store.Open(entry, Path.Combine(settings.Root, "target"));
            tests.Check("Fresh streamed pages are written without a comparison read", await session.WriteRange(0, 0, bytes.AsMemory(0, 1 << 20), default) == 1 << 20);
            tests.Check("Identical retry pages avoid every repeated destination byte", await session.WriteRange(0, 0, bytes.AsMemory(0, 1 << 20), default, 1 << 20) == 0);
            tests.Check("Different retry page boundaries reuse the matching prefix and write only the new tail", await session.WriteRange(0, 512 << 10, bytes.AsMemory(512 << 10, 1 << 20), default, 512 << 10) == 512 << 10);
            byte[] damaged = bytes[..(1 << 20)];
            damaged[0] ^= 1;
            await session.WriteRange(0, 0, damaged, default, damaged.Length);
            tests.Check("A changed retry page is physically repaired rather than trusted", await session.WriteRange(0, 0, bytes.AsMemory(0, 1 << 20), default, 1 << 20) == 1 << 20);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            bool stopped = await TestRun.FailsWithAsync(
                () => session.WriteRange(0, 0, bytes.AsMemory(0, 4096), cancel.Token, 4096),
                error => error is OperationCanceledException);
            tests.Check("Cancelled retry comparisons do not continue writing", stopped);
            await session.WriteRange(0, 1536 << 10, bytes.AsMemory(1536 << 10), default);
            session.Commit(0, default);
            session.CloseData();
            tests.Check("Mixed reused and rewritten pages still produce the declared complete file", Hashes.Digest(session.DataPath) == entry.Md5);
        }
        byte[] large = new byte[8 << 20];
        new Random(519).NextBytes(large);
        var retrySettings = At("Retry");
        var largeChunk = new Chunk { Id = "retry", Size = large.Length, CompressedSize = large.Length, Md5 = Hashes.Digest(large), CompressedMd5 = Hashes.Digest(large) };
        var largeEntry = new Entry { Name = "large.bin", Size = large.Length, Md5 = largeChunk.Md5, Chunks = [largeChunk], Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        using (var handler = new RetryHandler(large))
        using (var source = new StreamingOfficial(retrySettings.Game, handler) { RetryDelay = _ => TimeSpan.Zero })
        using (var engine = new Engine(retrySettings, _ => { }, source: source))
        {
            string target = Path.Combine(retrySettings.Root, "large");
            await engine.Reconstruct(largeEntry, target, [], []);
            tests.Check("A real streamed timeout retries and publishes a fully checked file", handler.Requests == 2 && Hashes.Digest(target) == largeEntry.Md5);
        }
        foreach (bool fail in new[] { false, true })
        {
            var slowSettings = At(fail ? "TailFailure" : "SlowHead");
            Directory.CreateDirectory(slowSettings.Root);
            string target = Path.Combine(slowSettings.Root, "target");
            File.WriteAllText(target, "original");
            using var source = new SlowHead(slowSettings.Game, fail);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            bool rejected = false;
            using (var engine = new Engine(slowSettings, _ => { }, timeout.Token, source))
                try
                { await engine.Reconstruct(source.Entry, target, [], []); }
                catch (InvalidDataException) { rejected = true; }
            tests.Check(fail ? "A failed ready tail cancels a blocked head and preserves the original target" : "Ready chunks replenish prefetch while the first chunk is still blocked",
                fail ? rejected && source.Active == 0 && File.ReadAllText(target) == "original" : source.BeyondInitial && Hashes.Digest(target) == source.Entry.Md5);
            tests.Check("Completion-driven prefetch keeps its active requests bounded", source.Peak <= 8 && !timeout.IsCancellationRequested);
        }

        var maintenanceSettings = At("Maintenance");
        foreach (string directory in new[] { maintenanceSettings.ClientDirectory("cn"), maintenanceSettings.SharedDir, maintenanceSettings.CacheDir, Path.Combine(maintenanceSettings.DataDir, "manifests") })
            Directory.CreateDirectory(directory);
        string nestedCache = Path.Combine(maintenanceSettings.CacheDir, "nested");
        Directory.CreateDirectory(nestedCache);
        string live = Path.Combine(maintenanceSettings.ClientDirectory("cn"), "live"), pooled = Path.Combine(maintenanceSettings.SharedDir, "pooled");
        File.WriteAllBytes(live, bytes);
        Native.Link(live, pooled);
        var manifests = new Dictionary<string, Manifest> { ["cn"] = new() { Version = "1.0.0", Entries = [entry] } };
        var journal = new TestJournal();
        using (var index = new ResourceIndex(maintenanceSettings.DataDir))
        {
            MaintenanceScan NewScan() => new(maintenanceSettings, index, journal, default);
            void Baseline()
            {
                var scan = NewScan();
                scan.CanSkip(manifests);
                using var hashes = new Hashes(maintenanceSettings.DataDir);
                hashes.Keep([live, pooled], scan.Observed);
                scan.Save();
            }
            tests.Check("Cleanup starts with a full scan when no reliable checkpoint exists", !NewScan().CanSkip(manifests));
            Baseline();
            index.Prune([maintenanceSettings.ClientDirectory("cn")]);
            string database = Path.Combine(maintenanceSettings.DataDir, "resources.db"), identity = Native.Stat(database).Fingerprint;
            journal.Point = new(1, 0, 20);
            tests.Check("Reliable unchanged coverage skips pool, cache and hash-index cleanup", NewScan().CanSkip(manifests));
            tests.Check("Skipping cleanup does not rewrite its checkpoint", Native.Stat(database).Fingerprint == identity);
            journal.Changes = [new("unrelated", "unrelated-parent", "other", 0x100)];
            tests.Check("Unrelated volume changes do not invalidate cleanup coverage", NewScan().CanSkip(manifests));
            journal.Changes = [new(Native.Stat(live).Id, "outside", "alias", 0x10000)];
            tests.Check("Hardlink changes outside watched directories still invalidate known cleanup files", !NewScan().CanSkip(manifests));
            journal.Changes = [new("new-cache", Native.Stat(maintenanceSettings.CacheDir).Id, "cache", 0x100)];
            tests.Check("New cache entries invalidate the incremental cleanup checkpoint", !NewScan().CanSkip(manifests));
            journal.Changes = [new("nested-cache", Native.Stat(nestedCache).Id, "cache", 0x100)];
            tests.Check("Nested cache directory changes also invalidate cleanup coverage", !NewScan().CanSkip(manifests));
            journal.Changes = [new(Native.Stat(maintenanceSettings.Root).Id, "outside", "moved", 0x1000)];
            tests.Check("Ancestor renames force complete cleanup", !NewScan().CanSkip(manifests));
            journal.Changes = [];
            string movedCache = maintenanceSettings.CacheDir + ".saved";
            Directory.Move(maintenanceSettings.CacheDir, movedCache);
            tests.Check("A missing previously watched directory forces complete cleanup", !NewScan().CanSkip(manifests));
            File.WriteAllText(maintenanceSettings.CacheDir, "file");
            tests.Check("A file replacing a watched directory forces complete cleanup", !NewScan().CanSkip(manifests));
            File.Delete(maintenanceSettings.CacheDir);
            TestDirectory.CreateJunction(maintenanceSettings.CacheDir, movedCache);
            try { tests.Check("A junction to the original directory forces complete cleanup", !NewScan().CanSkip(manifests)); }
            finally { Directory.Delete(maintenanceSettings.CacheDir); }
            Directory.CreateDirectory(maintenanceSettings.CacheDir);
            tests.Check("Replacing a directory is detected from its actual identity even without matching change names", !NewScan().CanSkip(manifests));
            Directory.Delete(maintenanceSettings.CacheDir);
            Directory.Move(movedCache, maintenanceSettings.CacheDir);
            manifests["cn"] = manifests["cn"] with { Version = "2.0.0" };
            tests.Check("Changed resource selections or versions force complete cleanup", !NewScan().CanSkip(manifests));
            manifests["cn"] = manifests["cn"] with { Version = "1.0.0" };
            journal.Lost = true;
            tests.Check("Lost journal coverage falls back to complete cleanup", !NewScan().CanSkip(manifests));
            journal.Lost = false;
            journal.Point = new(2, 0, 30);
            tests.Check("Recreated journals cannot certify an older cleanup checkpoint", !NewScan().CanSkip(manifests));
            Baseline();
            var during = NewScan();
            during.CanSkip(manifests);
            during.Observed(Native.Stat(live));
            journal.Point = new(2, 0, 40);
            during.Save();
            tests.Check("Cleanup checkpoints retain their starting cursor across concurrent changes", index.Snapshot<MaintenanceSnapshot>(MaintenanceScan.Key)!.Point.Next == 30);
            journal.Changes = [new(Native.Stat(live).Id, "outside", "alias", 0x100)];
            tests.Check("Changes during cleanup remain visible on the next invocation", !NewScan().CanSkip(manifests));
            journal.Changes = [];
            new TestDatabase(database).Execute("UPDATE scans SET digest='damaged' WHERE root=$root", ("$root", MaintenanceScan.Key));
            tests.Check("A damaged cleanup snapshot never suppresses the full scan", !NewScan().CanSkip(manifests));
            journal.Unavailable = true;
            identity = Native.Stat(database).Fingerprint;
            var unavailable = NewScan();
            bool skipped = unavailable.CanSkip(manifests);
            unavailable.Save();
            tests.Check("Unavailable native journal permissions keep full cleanup without new cache writes", !skipped && Native.Stat(database).Fingerprint == identity);
        }

        string updateRoot = Path.Combine(root, "EndToEnd");
        var updateSettings = TestFixtures.Workspace(updateRoot, "genshin", "cn", "global");
        using (var source = new InstalledSource(updateSettings.Game))
        {
            foreach (var client in updateSettings.ClientsInOrder)
            {
                Directory.CreateDirectory(client.Directory);
                File.WriteAllText(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=1.0.0\nchannel=" + client.Info.Channel + "\n");
                foreach (var file in source.For(client.Info.Id).Entries)
                { string path = Paths.Safe(client.Directory, file.Name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, source.Bytes[file.Md5]); }
            }
            var updateJournal = new TestJournal();
            var messages = new List<string>();
            async Task Update()
            {
                using var fixture = new InstalledSource(updateSettings.Game);
                using var engine = new Engine(updateSettings, messages.Add, source: fixture) { Context = { IdleCheck = () => { }, Journal = updateJournal } };
                await engine.Update();
            }
            await Update();
            messages.Clear();
            await Update();
            tests.Check("Unchanged complete maintenance skips the pool walk end to end", !messages.Any(message => message.StartsWith("检查可清理的共享资源", StringComparison.Ordinal)));
            string bucket = Directory.EnumerateDirectories(Path.Combine(updateSettings.SharedDir, "objects")).First();
            string orphan = Path.Combine(bucket, Path.GetFileName(bucket) + new string('0', 30) + ".asset");
            File.WriteAllBytes(orphan, [1, 2, 3]);
            updateJournal.Changes = [new(Native.Stat(orphan).Id, Native.Stat(bucket).Id, Path.GetFileName(orphan), 0x100)];
            messages.Clear();
            await Update();
            tests.Check("An invalidated cleanup checkpoint reclaims a newly orphaned owned pool object", !File.Exists(orphan) && messages.Any(message => message.StartsWith("检查可清理的共享资源", StringComparison.Ordinal)));
            updateJournal.Unavailable = true;
            messages.Clear();
            await Update();
            tests.Check("Complete updates still run the normal cleanup when journal access is unavailable", messages.Any(message => message.StartsWith("检查可清理的共享资源", StringComparison.Ordinal)));
        }

        double clock = 0;
        void Window(ConcurrencyFeedback feedback, double duration, double latency, bool saturated = true, long completedBytes = 1 << 20)
        {
            int width = saturated ? feedback.Limit : 1;
            for (int i = 0; i < width; i++)
                feedback.Started();
            for (int i = 0; i < 16; i++)
            { clock += duration / 16; feedback.Completed(completedBytes, latency, true); if (i < 16 - width) feedback.Started(); }
        }
        var plateau = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(plateau, 320, 20);
        tests.Check("Saturated aggregate throughput can probe one additional permit", plateau.Limit == 3);
        Window(plateau, 320, 22);
        tests.Check("More concurrency without throughput gain returns to the prior limit", plateau.Limit == 2);
        for (int i = 0; i < 4; i++)
            Window(plateau, 320, 20);
        tests.Check("Rejected concurrency probes cool down before being tried again", plateau.Limit == 2);
        Window(plateau, 320, 20);
        Window(plateau, 320, 20);
        tests.Check("A throughput plateau also probes lower concurrency and retains equal throughput", plateau.Limit == 1);
        var faster = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(faster, 320, 20);
        Window(faster, 250, 25);
        tests.Check("Higher aggregate throughput can justify slightly slower individual requests", faster.Limit == 3);
        var tail = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(tail, 320, 20);
        Window(tail, 250, 100);
        tests.Check("Excessive tail latency rejects an otherwise faster concurrency probe", tail.Limit == 2);
        var lower = new ConcurrencyFeedback(8, 4, 10, () => clock);
        Window(lower, 320, 100);
        Window(lower, 320, 60);
        tests.Check("A lower concurrency preserving throughput is retained under sustained latency", lower.Limit == 3);
        var lowerLoss = new ConcurrencyFeedback(8, 4, 10, () => clock);
        Window(lowerLoss, 320, 100);
        Window(lowerLoss, 500, 40);
        tests.Check("Lower concurrency is rejected when aggregate throughput falls substantially", lowerLoss.Limit == 4);
        var noWork = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(noWork, 320, 20, true, 0);
        tests.Check("Skipped writes and zero-byte operations do not manufacture throughput gains", noWork.Limit == 2);
        var underloaded = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(underloaded, 320, 20, false);
        tests.Check("Unsaturated workloads do not grow the concurrency limit", underloaded.Limit == 2);
        tests.Check("Memory pressure immediately constrains the measured concurrency", faster.Constrain(1) == 1);
        faster.Started();
        tests.Check("A failed operation backs off without consuming a permanent permit", faster.Completed(0, 10, false) == 1);
        return tests.Passed;
    }
    sealed class RetryHandler(byte[] bytes) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int attempt = Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Response(bytes, attempt == 1)) });
        }
        sealed class Response(byte[] bytes, bool fail) : MemoryStream(bytes, false)
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            { if (fail && Position >= 4 << 20) throw new TimeoutException("fixture interrupted download"); return base.ReadAsync(buffer, token); }
        }
    }
    sealed class SlowHead : Official
    {
        readonly Dictionary<string, byte[]> data = [];
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly bool fail;
        int active, peak;
        public int Active => active; public int Peak => peak; public bool BeyondInitial;
        public Entry Entry { get; }
        public SlowHead(GameDefinition game, bool fail) : base(game)
        {
            this.fail = fail;
            using var all = new MemoryStream();
            var chunks = new List<Chunk>();
            for (int i = 0; i < 12; i++)
            {
                byte[] block = new byte[8192];
                new Random(600 + i).NextBytes(block);
                data[i.ToString()] = block;
                chunks.Add(new() { Id = i.ToString(), Offset = all.Length, Size = block.Length, CompressedSize = block.Length, Md5 = Hashes.Digest(block) });
                all.Write(block);
            }
            Entry = new() { Name = "slow.bin", Size = all.Length, Md5 = Hashes.Digest(all.ToArray()), Chunks = chunks, Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        }
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            int current = Interlocked.Increment(ref active);
            int observed;
            do
            { observed = peak; if (observed >= current) break; } while (Interlocked.CompareExchange(ref peak, current, observed) != observed);
            try
            {
                string name = url.Split('/').Last();
                if (name == "0")
                    await release.Task.WaitAsync(token);
                if (name == "10")
                { BeyondInitial = true; release.TrySetResult(); }
                await Task.Delay(5, token);
                return fail && name == "7" ? new byte[8192] : data[name];
            }
            finally { Interlocked.Decrement(ref active); }
        }
    }
    sealed class InstalledSource : Official
    {
        readonly GameDefinition game;
        public InstalledSource(GameDefinition game) : base(game) { this.game = game; }
        public readonly Dictionary<string, byte[]> Bytes = Enumerable.Range(0, 8).Select(i => { byte[] bytes = new byte[1024]; new Random(820 + i).NextBytes(bytes); return bytes; }).ToDictionary(Hashes.Digest);
        public Manifest For(string region) => new()
        {
            Version = "1.0.0",
            Entries = Bytes.Select((value, i) => new Entry { Name = game.Client(region).DataDirectory + "/StreamingAssets/AssetBundles/" + i + ".blk", Size = value.Value.Length, Md5 = value.Key, Chunks = [new() { Id = "b" + i, Size = value.Value.Length, CompressedSize = value.Value.Length, Md5 = value.Key }] })
                .Append(TestFixtures.FileEntry(game.Client(region).Executable, Bytes.Values.First())).ToList()
        };
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(For(region));
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) => throw new Exception("Unexpected download");
    }
}
