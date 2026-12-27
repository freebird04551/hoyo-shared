internal static class PerformanceTuningTests
{
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.PathFor("PerformanceTuning");
        Workspace At(string name) => TestFixtures.Workspace(Path.Combine(root, name), "genshin", "cn");
        var bytes = FixtureBytes.Seeded(507, 2 << 20);
        var entry = TestFixtures.FileEntry("payload", bytes, "", "block");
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
            tests.Check("Cancelled retry comparisons do not continue writing", await TestRun.FailsWithAsync<OperationCanceledException>(
                () => session.WriteRange(0, 0, bytes.AsMemory(0, 4096), new CancellationToken(true), 4096)));
            await session.WriteRange(0, 1536 << 10, bytes.AsMemory(1536 << 10), default);
            session.Commit(0, default);
            session.CloseData();
            tests.Check("Mixed reused and rewritten pages still produce the declared complete file", Hashes.Digest(session.DataPath) == entry.Md5);
        }
        var large = FixtureBytes.Seeded(519, 8 << 20);
        var retrySettings = At("Retry");
        var largeEntry = TestFixtures.FileEntry("large.bin", large, chunkId: "retry");
        largeEntry.Chunks[0] = largeEntry.Chunks[0] with { CompressedMd5 = largeEntry.Md5 };
        var handler = new StreamHandler(attempt => new RetryStream(large, attempt == 1));
        var retrySource = new StreamingOfficial(retrySettings.Game, handler) { RetryDelay = _ => TimeSpan.Zero };
        using (var engine = new Engine(retrySettings, _ => { }, source: retrySource))
        {
            string target = Path.Combine(retrySettings.Root, "large");
            await engine.RebuildStandalone(largeEntry, target, []);
            tests.Check("A real streamed timeout retries and publishes a fully checked file", handler.Calls == 2 && Hashes.Digest(target) == largeEntry.Md5);
        }
        var ranges = new RetryHandler(large);
        var ranged = At("RetryRange");
        using (var engine = new Engine(ranged, _ => { }, source: new StreamingOfficial(ranged.Game, ranges) { RetryDelay = _ => TimeSpan.Zero }))
        {
            string target = Path.Combine(ranged.Root, "large");
            await engine.RebuildStandalone(largeEntry, target, []);
            tests.Check("A timeout resumes at an already written page and verifies the joined block",
                ranges.Starts is [0, > 0 and <= 4194304] && ranges.Starts[1] % BlockPipeline.PageSize == 0 && Hashes.Digest(target) == largeEntry.Md5);
        }
        async Task<string> RebuildWithPeer(string name, HttpMessageHandler transport, Entry file, int prefix = 0)
        {
            var workspace = At(name);
            using var engine = new Engine(workspace, _ => { }, source: new StreamingOfficial(workspace.Game, transport) { RetryDelay = _ => TimeSpan.Zero });
            using var hashes = new Hashes(workspace.DataDir);
            string target = Path.Combine(workspace.Root, "large");
            var peer = TestFixtures.FileEntry("large.bin", large, "https://backup.mihoyo.com", "peer");
            var plan = new TaskReadPlan { Alternatives = new(() => new() { [peer.Chunks[0].Key] = (peer, peer.Chunks[0]) }) };
            if (prefix > 0)
            {
                using var session = engine.Resources.Rebuilds.Open(file, target);
                await session.WriteRange(0, 0, large.AsMemory(0, prefix), default);
                tests.Check("A smaller compressed block stays on its original source",
                    plan.First((file, file.Chunks[0]), 1 << 20).File == file);
            }
            await engine.Resources.Reconstruct(file, target, plan, hashes, default);
            return Hashes.Digest(target);
        }
        var raw = new RetryHandler(large);
        var packed = largeEntry with { Download = largeEntry.Download with { Compression = 1 },
            Chunks = [largeEntry.Chunks[0] with { CompressedSize = 6 << 20, CompressedMd5 = "" }] };
        tests.Check("A decoded prefix resumes via a smaller raw tail and verifies the entire block",
            await RebuildWithPeer("DecodedPrefix", raw, packed, 4 << 20) == packed.Md5 && raw.Starts is [4194304] && raw.UsedBackup);
        var domestic = new TaskReadPlan { Domestic = new(() => [packed.Download.UrlPrefix]),
            Alternatives = new(() => throw new Exception("Unexpected foreign lookup")) };
        tests.Check("A shorter overseas tail does not trigger a switch away from CN",
            domestic.First((packed, packed.Chunks[0]), 4 << 20).File == packed);
        foreach (int response in new[] { 200, 416 })
        {
            var workspace = At("Range" + response);
            var transport = new RetryHandler(large, reject: response);
            using var engine = new Engine(workspace, _ => { }, source: new StreamingOfficial(workspace.Game, transport));
            var plan = new TaskReadPlan();
            foreach (string name in new[] { "first", "second" })
            {
                engine.Resources.Resolver.Reuse.Plan([]);
                string target = Path.Combine(workspace.Root, name);
                using (var session = engine.Resources.Rebuilds.Open(largeEntry, target))
                    await session.WriteRange(0, 0, large.AsMemory(0, 4 << 20), default);
                using var hashes = new Hashes(workspace.DataDir);
                await engine.Resources.Reconstruct(largeEntry, target, new(plan), hashes, default);
                tests.Check($"Full block verified after Range {response} on {name}", Hashes.Digest(target) == largeEntry.Md5);
            }
            tests.Check($"Range {response} is remembered only within this task ({string.Join(",", transport.Starts)})",
                transport.Starts.SequenceEqual(response == 200 ? new[] { 4194304, 0 } : [4194304, 0, 0]) &&
                new TaskReadPlan().CanResume(largeEntry, largeEntry.Chunks[0]));
        }
        var corrupt = new StreamHandler(n => new MemoryStream(n == 1 ? new byte[large.Length] : large));
        tests.Check("Corrupt streamed pages are repaired before publication",
            await RebuildWithPeer("CorruptStream", corrupt, largeEntry) == largeEntry.Md5 && corrupt.Calls == 2);
        var nodes = new RetryHandler(large, switchNode: true);
        tests.Check("A second timeout resumes on the alternate node at the same page and verifies the joined file",
            await RebuildWithPeer("SwitchRange", nodes, largeEntry) == largeEntry.Md5 &&
            nodes.Starts is [0, > 0, _] && nodes.Starts[1] == nodes.Starts[2] && nodes.UsedBackup);
        foreach (bool fail in new[] { false, true })
        {
            var slowSettings = At(fail ? "TailFailure" : "SlowHead");
            Directory.CreateDirectory(slowSettings.Root);
            string target = Path.Combine(slowSettings.Root, "target");
            File.WriteAllText(target, "original");
            var source = new SlowHead(slowSettings.Game, fail);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            bool rejected;
            using (var engine = new Engine(slowSettings, _ => { }, timeout.Token, source))
                rejected = await TestRun.FailsWithAsync(() => engine.RebuildStandalone(source.Entry, target, []),
                    error => fail && error is InvalidDataException);
            tests.Check(fail ? "A failed ready tail cancels a blocked head and preserves the original target" : "Ready chunks replenish prefetch while the first chunk is still blocked",
                fail ? rejected && source.Active == 0 && File.ReadAllText(target) == "original" : source.BeyondInitial && Hashes.Digest(target) == source.Entry.Md5);
            tests.Check("Completion-driven prefetch keeps its active requests bounded", source.Peak <= 8 && !timeout.IsCancellationRequested);
        }

        var maintenanceSettings = At("Maintenance");
        foreach (string directory in new[] { maintenanceSettings.ClientDirectory("cn"), maintenanceSettings.SharedDir, maintenanceSettings.CacheDir, maintenanceSettings.Layout.Manifests })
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
                scan.CanSkip(manifests, manifestReplaced: true);
                using var hashes = new Hashes(maintenanceSettings.DataDir);
                hashes.Keep([live, pooled], scan.Observer);
                scan.Save();
            }
            tests.Check("Cleanup starts with a full scan when no reliable checkpoint exists", !NewScan().CanSkip(manifests));
            Baseline();
            index.Prune([maintenanceSettings.ClientDirectory("cn")]);
            string database = Path.Combine(maintenanceSettings.DataDir, WorkspaceLayout.ResourceIndex), identity = Native.Stat(database).Fingerprint;
            using (var metrics = OperationMetrics.Start())
                tests.Check("Replacing a manifest bypasses the old cleanup snapshot", !NewScan().CanSkip(manifests, manifestReplaced: true) && metrics.SqlReads == 0);
            journal.Point = new(1, 0, 20);
            tests.Check("Reliable unchanged coverage skips pool, cache and hash-index cleanup", NewScan().CanSkip(manifests));
            tests.Check("Skipping cleanup does not rewrite its checkpoint", Native.Stat(database).Fingerprint == identity);
            journal.Changes = [new("unrelated", "unrelated-parent", "other", 0x100)];
            tests.Check("Unrelated volume changes do not invalidate cleanup coverage", NewScan().CanSkip(manifests));
            journal.Changes = Enumerable.Repeat(journal.Changes[0], 1024).ToList();
            tests.Check("Large unrelated batches advance the cursor without rewriting cleanup coverage",
                NewScan().CanSkip(manifests) && index.Snapshot<JournalPoint>(MaintenanceScan.CursorKey) == journal.Point);
            journal.Point = new(1, 0, 25);
            journal.Changes = [.. journal.Changes, new(Native.Stat(live).Id, "outside", "alias", 0x10000)];
            tests.Check("Hardlink changes outside watched directories still invalidate known cleanup files", !NewScan().CanSkip(manifests)
                && index.Snapshot<JournalPoint>(MaintenanceScan.CursorKey)?.Next == 20);
            journal.Changes = [new("probe", Native.Stat(maintenanceSettings.SharedDir).Id, ".hoyo-preflight-" + Guid.NewGuid().ToString("N"), 0x100)];
            tests.Check("A permission probe under a watched root still invalidates cleanup coverage", !NewScan().CanSkip(manifests));
            var probes = new HashSet<(string Id, string Name)>();
            Preflight.Check(maintenanceSettings, default, _ => { }, probes);
            string parent = Native.Stat(maintenanceSettings.ClientDirectory("cn")).Id;
            var probe = probes.First();
            journal.Changes = [new(probe.Id, parent, probe.Name, 0x200)];
            tests.Check("Only the exact retired permission probe can advance the cleanup cursor",
                NewScan().CanSkip(manifests, probes: probes) && index.Snapshot<JournalPoint>(MaintenanceScan.CursorKey) == journal.Point);
            journal.Changes = [new("other", parent, probe.Name, 0x100)];
            tests.Check("A reused probe name never hides a different identity", !NewScan().CanSkip(manifests, probes: probes));
            journal.Changes = [new(probe.Id, parent, "other", 0x100)];
            tests.Check("An unrelated name never inherits probe status", !NewScan().CanSkip(manifests, probes: probes));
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
            during.Observer!(Native.Stat(live).Id);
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

        {
            var updateSettings = TestFixtures.Workspace(Path.Combine(root, "EndToEnd"), "genshin", "cn", "global");
            TestFixtures.InitializeClients(updateSettings, "1.0.0");
            var payloads = bytes.Chunk(1024).Take(8).ToDictionary(Hashes.Digest);
            var installed = new Dictionary<string, Manifest>();
            foreach (var client in updateSettings.ClientsInOrder)
            {
                string prefix = client.Info.DataDirectory + "/StreamingAssets/AssetBundles/";
                var entries = payloads.Values.Select((block, i) => TestFixtures.FileEntry(prefix + i + ".blk", block, "", "b" + i))
                    .Append(TestFixtures.FileEntry(client.Info.Executable, payloads.Values.First())).ToList();
                installed.Add(client.Info.Id, new() { Version = "1.0.0", Entries = entries });
                foreach (var file in entries)
                    FixtureBytes.Write(Paths.Safe(client.Directory, file.Name), payloads[file.Md5]);
            }
            var updateJournal = new TestJournal();
            var messages = new List<string>();
            bool ScannedPool() => messages.Any(message => message.StartsWith("检查可清理的共享资源", StringComparison.Ordinal));
            async Task Update(Action? beforeSharing = null)
            {
                messages.Clear();
                var fixture = new MultiGameOfficial(updateSettings.Game, installed, []);
                await updateJournal.Update(updateSettings, fixture, beforeSharing, messages.Add);
                TestRun.Assert(fixture.Requests.Count == 0);
            }
            await Update();
            await Update();
            tests.Check("Confirmed shared batches still report final progress",
                messages.Any(m => m.StartsWith("整理共享资源 100") && m.Contains("已共享")));
            tests.Check("Unchanged complete maintenance skips the pool walk end to end", !ScannedPool());
            updateJournal.Point = updateJournal.Point with { Next = updateJournal.Point.Next + 1 };
            var commits = OperationMetrics.Start();
            using (commits) await Update();
            using (var index = new ResourceIndex(updateSettings.DataDir))
                tests.Check("Unchanged clients advance their journal cursors in a single commit", commits.SqlCommits == 1 &&
                    updateSettings.ClientDirectories.All(dir => index.Snapshot<JournalPoint>(dir + "|cursor") == updateJournal.Point));
            string cnPath = Paths.Safe(updateSettings.ClientDirectory("cn"), installed["cn"].Entries[0].Name);
            string peerPath = Paths.Safe(updateSettings.ClientDirectory("global"), installed["global"].Entries[0].Name);
            bool replaced = false;
            await Update(() =>
            {
                Native.DeleteName(cnPath);
                File.Copy(peerPath, cnPath);
                replaced = true;
                updateJournal.Changes = [new(Native.Stat(peerPath).Id, "external", "alias", 0x10000)];
            });
            tests.Check("A hardlink change between verification and sharing invalidates the cached identity",
                replaced && Native.Stat(peerPath).Id == Native.Stat(cnPath).Id);
            void Split()
            {
                Native.DeleteName(peerPath);
                File.Copy(cnPath, peerPath);
            }
            Split();
            updateJournal.Changes = [new(Native.Stat(peerPath).Id, Native.Stat(Path.GetDirectoryName(peerPath)!).Id, Path.GetFileName(peerPath), 0x100)];
            await Update();
            tests.Check("A changed client link is repaired even when its bytes still match", Native.Stat(peerPath).Id == Native.Stat(cnPath).Id);
            Split();
            updateJournal.Changes = [];
            updateJournal.Lost = true;
            await Update();
            tests.Check("Lost journal coverage cannot hide an unlinked client file", Native.Stat(peerPath).Id == Native.Stat(cnPath).Id);
            updateJournal.Lost = false;
            string bucket = Directory.EnumerateDirectories(updateSettings.Layout.Objects).First();
            string orphan = Path.Combine(bucket, Path.GetFileName(bucket) + new string('0', 30) + ".asset");
            File.WriteAllBytes(orphan, [1, 2, 3]);
            updateJournal.Changes = [new(Native.Stat(orphan).Id, Native.Stat(bucket).Id, Path.GetFileName(orphan), 0x100)];
            await Update();
            tests.Check("An invalidated cleanup checkpoint reclaims a newly orphaned owned pool object", !File.Exists(orphan) && ScannedPool());
            foreach (bool lost in new[] { false, true })
            {
                foreach (string id in installed.Keys)
                    installed[id] = installed[id] with { Version = lost ? "1.2.0" : "1.1.0" };
                updateJournal.Changes = [];
                using var metrics = OperationMetrics.Start();
                await Update(() =>
                {
                    Split();
                    updateJournal.Lost = lost;
                    if (!lost) updateJournal.Changes = [new(Native.Stat(cnPath).Id, "external", "alias", 0x10000)];
                });
                tests.Check(lost ? "Lost coverage rechecks all rebuilt links" : "Only changed links need rechecking after a version update",
                    metrics.ProvenGroups == (lost ? 0 : payloads.Count - 1) && Native.Stat(peerPath).Id == Native.Stat(cnPath).Id);
            }
            updateJournal.Lost = false;
            updateJournal.Unavailable = true;
            await Update();
            tests.Check("Complete updates still run the normal cleanup when journal access is unavailable", ScannedPool());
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
        ConcurrencyFeedback Probe(bool increase, double duration, double latency)
        {
            var feedback = new ConcurrencyFeedback(8, increase ? 2 : 4, increase ? 50 : 10, () => clock);
            Window(feedback, 320, increase ? 20 : 100);
            Window(feedback, duration, latency);
            return feedback;
        }
        var faster = Probe(true, 250, 25);
        tests.Check("Higher aggregate throughput can justify slightly slower individual requests", faster.Limit == 3);
        tests.Check("Excessive tail latency rejects an otherwise faster concurrency probe", Probe(true, 250, 100).Limit == 2);
        tests.Check("A lower concurrency preserving throughput is retained under sustained latency", Probe(false, 320, 60).Limit == 3);
        tests.Check("Lower concurrency is rejected when aggregate throughput falls substantially", Probe(false, 500, 40).Limit == 4);
        var noWork = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(noWork, 320, 20, true, 0);
        tests.Check("Skipped writes and zero-byte operations do not manufacture throughput gains", noWork.Limit == 2);
        var underloaded = new ConcurrencyFeedback(8, 2, 50, () => clock);
        Window(underloaded, 320, 20, false);
        tests.Check("Unsaturated workloads do not grow the concurrency limit", underloaded.Limit == 2);
        tests.Check("Memory pressure immediately constrains the measured concurrency", faster.Constrain(1) == 1);
        faster.Started();
        tests.Check("A failed operation backs off without consuming a permanent permit", faster.Completed(0, 10, false) == 1);
    }
    sealed class RetryHandler(byte[] bytes, bool switchNode = false, int reject = 0) : HttpMessageHandler
    {
        public readonly List<int> Starts = [];
        public bool UsedBackup;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int start = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            Starts.Add(start);
            UsedBackup = request.RequestUri!.Host == "backup.mihoyo.com";
            if (start > 0 && reject != 0)
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)reject) { Content = new ByteArrayContent(bytes) });
            if (switchNode && Starts.Count == 2) throw new TimeoutException();
            if (start == 0) return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(new RetryStream(bytes, Starts.Count == 1)) });
            var tail = new ByteArrayContent(bytes, start, bytes.Length - start);
            tail.Headers.ContentRange = new(start, bytes.Length - 1, bytes.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = tail });
        }
    }
    sealed class RetryStream(byte[] bytes, bool fail) : MemoryStream(bytes, false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (fail && Position >= 4 << 20) throw new TimeoutException("fixture interrupted download");
            return base.ReadAsync(buffer, token);
        }
    }
    sealed class SlowHead : Official
    {
        readonly byte[][] data = Enumerable.Range(0, 12).Select(i => FixtureBytes.Seeded(600 + i, 8192)).ToArray();
        readonly TaskCompletionSource release = TestRun.Signal();
        readonly bool fail;
        readonly Lock gate = new();
        public int Active { get; private set; }
        public int Peak { get; private set; }
        public bool BeyondInitial;
        public Entry Entry { get; }
        public SlowHead(GameDefinition game, bool fail) : base(game)
        {
            this.fail = fail;
            Entry = TestFixtures.ChunkedEntry("slow.bin", data);
        }
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            lock (gate) Peak = Math.Max(Peak, ++Active);
            try
            {
                int index = int.Parse(url.AsSpan(url.LastIndexOf('/') + 1));
                if (index == 0)
                    await release.Task.WaitAsync(token);
                if (index == 10)
                { BeyondInitial = true; release.TrySetResult(); }
                await Task.Delay(5, token);
                return fail && index == 7 ? new byte[data[index].Length] : data[index];
            }
            finally { lock (gate) Active--; }
        }
    }
}
