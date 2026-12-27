internal static class RebuildCheckpointTests
{
    static readonly byte[][] blocks = Enumerable.Range(0, 4).Select(i => FixtureBytes.Seeded(890 + i, 32768)).ToArray();
    static Entry Resource() => TestFixtures.ChunkedEntry("resume.bin", blocks, "b");
    static Workspace At(string root) => TestFixtures.Workspace(root, "genshin", "cn");
    public static async Task<int> Child(string root, bool removeRecord)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = At(root);
        using var reuse = new BlockReuse();
        var store = new RebuildStore(settings, reuse);
        using var session = store.Open(Resource(), Path.Combine(root, "target.bin"));
        await session.Write(0, blocks[0], default);
        session.Checkpoint();
        if (removeRecord)
            File.Delete(Path.ChangeExtension(session.DataPath, ".journal"));
        Json.Write(Path.Combine(root, "ready.json"), new { ready = true }, durable: true);
        await Task.Delay(Timeout.Infinite);
        return 1;
    }
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.PathFor("RebuildCheckpoint");
        var entry = Resource();
        var payloads = blocks.Index().ToDictionary(x => "b" + x.Index, x => x.Item);
        MultiGameOfficial Source(GameDefinition game) => new(game, [], payloads);
        byte[] content = FixtureBytes.Concat(blocks);
        var cross = At(Path.Combine(root, "VersionChange"));
        var repeated = TestFixtures.ChunkedEntry("repeat.bin", [blocks[0], blocks[1], blocks[1]], "b");
        var messages = new List<string>();
        var provider = Source(cross.Game);
        using (var engine = TestFixtures.CreateIdleEngine(cross, provider, report: messages.Add))
        {
            var store = engine.Resources.Rebuilds;
            string Target(Entry file) => Path.Combine(cross.ClientDirectory("cn"), file.Name);
            async Task<string> Partial(Entry file)
            {
                using var session = store.Open(file, Target(file));
                await session.Write(0, blocks[0], default);
                session.Checkpoint();
                return session.DataPath;
            }
            using (var mixed = store.Open(entry, Path.Combine(root, "mixed.bin")))
            {
                await mixed.Write(0, blocks[0], default);
                await mixed.Write(1, blocks[1], default);
                await mixed.WriteRange(3, 0, blocks[3], default);
                mixed.Commit(3, default);
                await mixed.Write(2, blocks[2], default);
                mixed.Checkpoint();
                using var reader = File.Open(mixed.DataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] actual = new byte[content.Length];
                reader.ReadExactly(actual);
                tests.Check("A checkpoint drains adjacent blocks around a streamed range", actual.SequenceEqual(content));
            }
            var sibling = repeated with { Name = "sibling.bin" };
            string keep = await Partial(repeated), sameSize = await Partial(sibling), stale = await Partial(entry);
            string swapped = await Partial(entry with { Name = "swapped.bin" });
            File.Move(swapped, swapped + ".original");
            File.WriteAllText(swapped, "keep");
            string linked = await Partial(entry with { Name = "linked.bin" });
            Native.Link(linked, Path.Combine(cross.Root, "alias"));
            string extra = await Partial(entry with { Name = "streams.bin" });
            File.WriteAllText(extra + ":notes", "keep");
            var catalog = new ManifestCatalog(cross, new Dictionary<string, Manifest>
                { ["cn"] = new() { Version = "2", Entries = [repeated, sibling, repeated with { Name = "other.bin" }, entry with { Md5 = repeated.Md5 }] } });
            store.Prune(catalog, engine.Context);
            tests.Check("All matching partials of the same size survive pruning", File.Exists(keep) && File.Exists(sameSize));
            tests.Check("Cross-version pruning retires only the obsolete checkpoint and its matching payload",
                !File.Exists(stale) && !File.Exists(Path.ChangeExtension(stale, ".journal")) && File.Exists(keep)
                && File.ReadAllText(swapped) == "keep" && File.Exists(linked) && File.ReadAllText(extra + ":notes") == "keep");
            using var hashes = new Hashes(cross.DataDir);
            await engine.Resources.Reconstruct(repeated, Target(repeated), new() { Resuming = true }, hashes, default);
            tests.Check("Repeated missing blocks count once in the resume estimate and transfer",
                messages.Any(m => m.Contains("待补 1 块") && m.Contains("repeat.bin")) && provider.Requests.Count == 1
                && Hashes.Digest(Target(repeated)) == repeated.Md5);
            await Partial(entry);
            using (var part = store.Open(entry, Target(entry)))
            {
                await part.Write(2, blocks[2], default);
                part.Checkpoint();
            }
            await engine.Resources.Reconstruct(entry, Target(entry), new() { Resuming = true }, hashes, default);
            tests.Check("Resume counts both gaps around a verified chunk and restores the exact file",
                messages.Any(m => m.Contains("待补 2 块") && m.Contains("resume.bin")) && Hashes.Digest(Target(entry)) == entry.Md5);
            engine.Context.Progress.EndDownloads();
            engine.Context.Progress.EndDownloads();
            var summary = messages.Single(s => s.StartsWith("续传汇总："));
            tests.Check("Multiple resumes report one total without carrying it into the next update",
                summary.Contains($"2 个文件，已校验复用 {3 * blocks[0].Length / 1048576.0:F1} MiB")
                && summary.Contains($"合计预计下载 {2 * blocks[0].Length / 1048576.0:F1} MiB"));
            var reports = new StageProgress(messages.Add);
            var key = entry.Chunks[0].Key;
            foreach (long bytes in new[] { 1L << 20, 2L << 20, 1L << 20 })
                reports.Resume(entry, 0, 0, new() { [key] = bytes });
            reports.EndDownloads();
            tests.Check("Cross-file resume totals count the largest remaining transfer once",
                messages[^1].Contains($"合计预计下载 {2:F1} MiB"));
            var tracked = new Dictionary<ChunkKey, long> { [key] = 1 };
            reports.Resume(entry, 0, 0, tracked);
            var stopped = new CancellationToken(true);
            tests.Check("Cancellation stops resume aggregation without reporting a partial file",
                TestRun.FailsWith<OperationCanceledException>(() => reports.Resume(entry, 0, 0, new() { [key] = 2 }, stopped))
                && tracked[key] == 1);
            tests.Check("Cancellation interrupts preparation totals before starting a stage",
                TestRun.FailsWith<OperationCanceledException>(() => reports.StartPreparation("官服", [entry], stopped)));
            reports.Supplied(entry.Chunks[0], last: true);
            tests.Check("The last planned consumer releases resume bookkeeping before the next file", tracked.Count == 0);
            reports.EndDownloads();

            byte[] local = FixtureBytes.Seeded(901, 1 << 18), cached = FixtureBytes.Seeded(902, 1 << 18);
            byte[] corrupt = FixtureBytes.Seeded(903, 1 << 19);
            var repair = TestFixtures.ChunkedEntry("credit.bin", [blocks[0], local, cached, corrupt], "credit");
            await Partial(repair);
            string peer = Path.Combine(root, "peer.bin");
            FixtureBytes.Write(peer, local);
            string Cache(int i) => Path.Combine(cross.CacheDir, WorkspaceLayout.ChunksFolder, repair.Chunks[i].Md5 + ".chunk");
            FixtureBytes.Write(Cache(2), cached);
            FixtureBytes.Write(Cache(3), new byte[corrupt.Length]);
            provider.Data["credit3"] = corrupt;
            var reads = new TaskReadPlan { Resuming = true, CacheIndex = new(() => ChunkCache.Index(cross.CacheDir, default)) };
            reads.Index[repair.Chunks[1].Key] = [new(peer, 0)];
            engine.Resources.Resolver.Reuse.Plan(repair.Chunks.ToDictionary(c => c.Key, _ => 1));
            int before = provider.Requests.Count;
            await engine.Resources.Reconstruct(repair, Target(repair), reads, hashes, default);
            engine.Context.Progress.EndDownloads();
            tests.Check("Resume estimate credits local and indexed cache candidates",
                messages.Any(m => m.Contains("credit.bin") && m.Contains($"还需下载 {0:F1} MiB")));
            tests.Check("A corrupt indexed cache block restores the estimate and only its payload is downloaded",
                messages[^1].Contains($"合计预计下载 {0.5:F1} MiB") && provider.Requests.Count == before + 1 &&
                provider.Requests[^1].EndsWith("credit3") && Hashes.Digest(Target(repair)) == repair.Md5);
            string redundant = await Partial(repeated);
            store.Prune(catalog, engine.Context, []);
            tests.Check("An already verified client can release its bound partial before new work",
                !File.Exists(redundant) && Hashes.Digest(Target(repeated)) == repeated.Md5);
            store.Clear(default, _ => { });
            tests.Check("Post-update cleanup also preserves substituted, linked and annotated partials",
                File.ReadAllText(swapped) == "keep" && File.Exists(linked) && File.ReadAllText(extra + ":notes") == "keep");
        }
        using (var reuse = new BlockReuse())
        {
            var store = new RebuildStore(At(Path.Combine(root, "PlanIdentity")), reuse);
            var planned = Resource();
            string target = Path.Combine(root, planned.Name), first;
            using (var session = store.Open(planned, target))
            {
                first = session.DataPath;
                string neighbor = Path.Combine(root, "neighbor.bin");
                File.WriteAllBytes(neighbor, [7]);
                await session.WriteRange(0, 0, new byte[1], default);
                await reuse.RangeReader.Read(neighbor, 0, 1, default);
                await reuse.RangeReader.Read(first, 0, 1, default);
                session.CloseData();
                tests.Check("Closing a single-link payload retains unrelated readers",
                    TestFixtures.CanOpenExclusively(first) && !TestFixtures.CanOpenExclusively(neighbor));
            }
            var estimate = store.AdditionalBytes;
            estimate(planned, target);
            var many = TestFixtures.ChunkedEntry("many.bin", Enumerable.Repeat(new byte[] { 1 }, 1024).ToArray());
            var manyPath = Path.Combine(root, many.Name);
            estimate(many, manyPath);
            tests.Check("Large resume plans reuse the validated block layout",
                ReferenceEquals(store.ValidatedChunks(many, manyPath), store.ValidatedChunks(many, manyPath)));
            var snapshot = store.ValidatedChunks(planned, target);
            for (int i = 0; i < 4100; i++) estimate(planned, Path.Combine(root, $"missing-{i}.bin"));
            tests.Check("Thousands of estimates retain an earlier interrupted file's layout",
                ReferenceEquals(snapshot, store.ValidatedChunks(planned, target)));
            tests.Check("Admission reuses the matching block snapshot", ReferenceEquals(snapshot, store.ValidatedChunks(planned, target)));
            string marker = Path.Combine(Path.GetDirectoryName(first)!, ".hoyo-rebuild-store.json");
            string original = File.ReadAllText(marker);
            File.WriteAllText(marker, "{}");
            tests.Check("The plan shares one marker check but admission and open reject a replaced marker",
                estimate(planned, target).Bytes >= 0 && TestRun.FailsWith<IOException>(() => store.AdditionalBytes(planned, target))
                && TestRun.FailsWith<IOException>(() => { using var unexpected = store.Open(planned, target); }));
            File.WriteAllText(marker, original);
            planned.Chunks[0] = planned.Chunks[0] with { Md5 = planned.Chunks[1].Md5 };
            tests.Check("Changed block metadata forces a fresh validated snapshot", store.ValidatedChunks(planned, target)[0] != snapshot[0]);
            using var changed = store.Open(planned, target);
            tests.Check("Changed block metadata invalidates the planned rebuild name", first != changed.DataPath);
        }
        using (var reuse = new BlockReuse())
        {
            var store = new RebuildStore(At(Path.Combine(root, "SparseGaps")), reuse);
            var data = new byte[2 << 20];
            data[0] = 1;
            data[^1] = 2;
            var file = TestFixtures.FileEntry("gaps.bin", data);
            string target = Path.Combine(root, file.Name);
            using (var writing = store.Open(file, target))
            {
                await writing.WriteRange(0, 0, data.AsMemory(0, 1), default);
                await writing.WriteRange(0, data.Length - 1, data.AsMemory(data.Length - 1), default);
            }
            using var reopened = store.Open(file, target);
            tests.Check("A partially allocated block verifies zero-filled holes and reads the trailing extent",
                await reopened.Verify(default, (_, _) => { }) == data.Length && reopened.Contains(0));
        }
        foreach (var (inPlace, missing) in new[] { (false, false), (true, false), (false, true) })
        foreach (var (damage, resuming) in new[] { (false, true), (true, true), (false, false), (true, false) })
        {
            var workspace = At(Path.Combine(root, $"Complete-{damage}-{resuming}-{inPlace}-{missing}"));
            string destination = Path.Combine(workspace.Root, "finished.bin");
            var source = Source(workspace.Game);
            using var engine = TestFixtures.CreateIdleEngine(workspace, source);
            if (inPlace) FixtureBytes.Write(destination, new byte[content.Length]);
            Native.FileInfo? Live() => inPlace ? Native.Stat(destination) : null;
            using (var session = engine.Resources.Rebuilds.Open(entry, destination, live: Live()))
            {
                for (int i = 0; i < blocks.Length; i++) await session.Write(i, blocks[i], default);
                using (var flushes = OperationMetrics.Start())
                {
                    session.Checkpoint();
                    long flushed = flushes.FlushCount;
                    session.CloseData();
                    tests.Check("A final checkpoint needs no second data flush before closing",
                        flushed >= 2 && flushes.FlushCount == flushed && !File.GetAttributes(session.DataPath).HasFlag(FileAttributes.SparseFile));
                }
                if (missing) File.Delete(Path.ChangeExtension(session.DataPath, ".journal"));
                if (damage) File.WriteAllBytes(session.DataPath, [.. blocks[1], .. content.AsSpan(blocks[0].Length)]);
            }
            using var hashes = new Hashes(workspace.DataDir);
            var metrics = OperationMetrics.Start();
            using (metrics) await engine.Resources.Reconstruct(entry, destination, new() { Resuming = resuming }, hashes, default, live: Live());
            tests.Check((missing ? "Lost journal: " : "") + (damage ? "Only the damaged block needs repair"
                : "Completed resume data needs one full read and no transfer"),
                Hashes.Digest(destination) == entry.Md5 && (damage ? source.Requests.Single().EndsWith("/b0")
                    : source.Requests.Count == 0 && metrics.HashBytes == entry.Size));
        }
        var reversed = entry with { Chunks = [.. entry.Chunks.AsEnumerable().Reverse()] };
        TestRun.Assert(ManifestParser.Validate(reversed).SequenceEqual(entry.Chunks) && reversed.Chunks[0] == entry.Chunks[^1]);
        foreach (bool swapData in new[] { true, false })
        {
            var fixture = At(Path.Combine(root, swapData ? "ReplacedPartial" : "ReplacedDestination"));
            string destination = Path.Combine(fixture.Root, "result.bin");
            string? inserted = null, insertedId = null;
            using var engine = new Engine(fixture, message =>
            {
                if (inserted != null || !message.StartsWith("校验重建文件：")) return;
                inserted = swapData ? Directory.EnumerateFiles(fixture.Layout.Rebuild, "*.data").Single() : destination;
                if (swapData) File.Move(inserted, inserted + ".saved");
                File.WriteAllBytes(inserted, content);
                insertedId = Native.Stat(inserted).Id;
            }, source: Source(fixture.Game));
            tests.Check(swapData ? "Reconstruction refuses a byte-identical replacement of the partial file"
                    : "Reconstruction preserves a destination created during final verification",
                await TestRun.FailsWithAsync<IOException>(() => engine.RebuildStandalone(entry, destination, []))
                && insertedId != null && Native.TryStat(inserted!)?.Id == insertedId && (!swapData || !File.Exists(destination)));
        }
        foreach (bool corrupt in new[] { false, true })
        {
            var settings = At(Path.Combine(root, corrupt ? "Corrupt" : "Resume"));
            string target = Path.Combine(settings.Root, "target.bin"), partial;
            using (var reuse = new BlockReuse())
            {
                var store = new RebuildStore(settings, reuse);
                using var session = store.Open(corrupt ? reversed : entry, target);
                await session.Write(0, blocks[0], default);
                await session.Write(1, blocks[1], default);
                session.Checkpoint();
                partial = session.DataPath;
            }
            string identity = Convert.ToHexStringLower(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    target = Path.GetFullPath(target).ToUpperInvariant(), entry.Size, entry.Md5,
                    chunks = entry.Chunks.OrderBy(x => x.Offset).Select(x => new { x.Offset, x.Size, x.Md5 })
                })));
            tests.Check("Streaming identity finds existing checkpoints", Path.GetFileNameWithoutExtension(partial) == identity);
            string next = Path.ChangeExtension(partial, ".next");
            string orphan = Path.ChangeExtension(partial, $"{Guid.NewGuid():N}.next");
            File.Copy(Path.ChangeExtension(partial, ".journal"), orphan);
            byte[] torn = File.ReadAllBytes(orphan)[..48];
            File.WriteAllBytes(next, torn);
            string damaged = Path.ChangeExtension(partial, $"{Guid.NewGuid():N}.next");
            File.WriteAllBytes(damaged, torn);
            string untouched = Path.ChangeExtension(partial, ".json");
            File.WriteAllText(untouched, "legacy");
            File.WriteAllText(target, "original target");
            if (corrupt)
            { using var file = File.OpenWrite(partial); file.WriteByte((byte)(blocks[0][0] ^ 1)); }
            var source = Source(settings.Game);
            using (var engine = new Engine(settings, _ => { }, source: source))
                await engine.RebuildStandalone(entry, target, []);
            tests.Check(corrupt ? "Resume rechecks completed ranges and repairs only the corrupt or missing blocks" : "Resume preserves completed ranges and downloads only missing blocks",
                source.Requests.Count == (corrupt ? 3 : 2) && !source.Requests.Any(url => url.EndsWith("/b1", StringComparison.Ordinal)) && Hashes.Digest(target) == entry.Md5 && !File.Exists(partial)
                && !File.GetAttributes(target).HasFlag(FileAttributes.SparseFile));
            using (var reuse = new BlockReuse())
                new RebuildStore(settings, reuse).Clear(default, _ => { });
            tests.Check("Cleanup removes only the complete orphan after " + (corrupt ? "repair" : "resume"),
                !File.Exists(orphan) && File.ReadAllBytes(next).SequenceEqual(torn) && File.ReadAllBytes(damaged).SequenceEqual(torn)
                && !File.Exists(Path.ChangeExtension(partial, ".journal")));
            tests.Check("Resume and cache cleanup leave legacy JSON untouched", File.ReadAllText(untouched) == "legacy");
            tests.Check("A completed resumed reconstruction creates no duplicate downloaded block files", !Directory.Exists(Path.Combine(settings.CacheDir, "chunks")));
        }
        var cancelled = At(Path.Combine(root, "Cancel"));
        var merged = At(Path.Combine(root, "MergedValidation"));
        using (var hashes = new Hashes(merged.DataDir))
        using (var engine = new Engine(merged, _ => { }, source: Source(merged.Game)))
        {
            string first = Path.Combine(merged.Root, "first.bin"), second = Path.Combine(merged.Root, "second.bin");
            var shareable = entry with { Name = merged.Game.Client("cn").DataDirectory + "/StreamingAssets/shared.blk" };
            var plan = new TaskReadPlan();
            await engine.Resources.Reconstruct(shareable, first, plan, hashes, default);
            bool rejected = await TestRun.FailsWithAsync<InvalidDataException>(
                () => engine.Resources.Reconstruct(shareable with { Chunks = [shareable.Chunks[0] with { Offset = 1 }] }, second, plan, hashes, default));
            tests.Check("An existing merged file cannot bypass validation of a later manifest", rejected && !File.Exists(second) && Hashes.Digest(first) == entry.Md5);
            File.Delete(first);
            var single = new TaskReadPlan();
            var catalog = new ManifestCatalog(merged, new Dictionary<string, Manifest> { ["cn"] = new() { Entries = [shareable] } });
            await engine.Resources.Reconstruct(shareable, second, single, hashes, default, catalog: catalog);
            tests.Check("Only repeated targets need a shared file job", single.FileJobs.IsEmpty && plan.FileJobs.Count == 1);
            tests.Check("A new plan cannot inherit a completed file job from the previous one", Hashes.Digest(second) == entry.Md5);
        }
        string cancelledTarget = Path.Combine(cancelled.Root, "target.bin");
        FixtureBytes.Write(cancelledTarget, "live original");
        using (var cancel = new CancellationTokenSource())
        using (var engine = new Engine(cancelled, text => { if (text.StartsWith("正在将重建文件写入磁盘")) cancel.Cancel(); }, cancel.Token, Source(cancelled.Game)))
        {
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(
                () => engine.RebuildStandalone(entry, cancelledTarget, []));
            tests.Check("Cancelling before publication preserves the live file and a durable resume checkpoint", stopped && File.ReadAllText(cancelledTarget) == "live original"
                && Directory.EnumerateFiles(cancelled.Layout.Rebuild, "*.data").Count() == 1);
        }
        var resumed = Source(cancelled.Game);
        using (var engine = new Engine(cancelled, _ => { }, source: resumed))
            await engine.RebuildStandalone(entry, cancelledTarget, []);
        tests.Check("A fully written cancelled file resumes without downloading or rewriting its blocks", resumed.Requests.Count == 0 && Hashes.Digest(cancelledTarget) == entry.Md5);
        var protectedSettings = At(Path.Combine(root, "Protection"));
        using (var reuse = new BlockReuse())
        {
            var store = new RebuildStore(protectedSettings, reuse);
            string partial, target = Path.Combine(protectedSettings.Root, "target");
            using (var session = store.Open(entry, target))
            { partial = session.DataPath; }
            string alias = Path.Combine(protectedSettings.Root, "alias");
            Native.Link(partial, alias);
            bool rejected = TestRun.FailsWith<IOException>(() => store.Open(entry, target).Dispose());
            tests.Check("A linked partial cannot be overwritten through a shared physical file", rejected && File.Exists(alias) && Native.Stat(alias).Links == 2);
            string unknown = Path.Combine(protectedSettings.Layout.Rebuild, "keep.txt");
            File.WriteAllText(unknown, "keep");
            string next = Path.ChangeExtension(partial, ".next");
            File.WriteAllText(next, "personal");
            bool reported = false;
            store.Clear(default, message => reported |= message.Contains(Path.GetFileName(next)));
            tests.Check("Cache cleanup reports and preserves a foreign snapshot", reported && File.ReadAllText(next) == "personal");
            tests.Check("Owned rebuild cleanup preserves unknown files and surviving hardlinks", File.ReadAllText(unknown) == "keep" && File.Exists(alias));
        }
        var budget = new IoBudget(8);
        using (await budget.Acquire(8, default))
        using (var cancel = new CancellationTokenSource())
        {
            var waiting = budget.Acquire(4, cancel.Token);
            tests.Check("Byte budgets prevent queued work from exceeding their memory limit", !waiting.IsCompleted);
            cancel.Cancel();
            tests.Check("Queued byte-budget cancellation releases no unowned permits",
                await TestRun.FailsWithAsync<OperationCanceledException>(async () => { using var ignored = await waiting; }));
        }
        using (await budget.Acquire(8, default))
            tests.Check("A cancelled byte waiter leaves the complete budget available", true);
        Task<IDisposable> fits;
        using (await budget.Acquire(6, default))
        {
            var tooLarge = budget.Acquire(7, default);
            fits = budget.Acquire(4, default);
            budget.Resize(4);
            tests.Check("Shrinking the byte budget rejects an impossible waiter without overcommitting",
                await TestRun.FailsWithAsync<IOException>(() => tooLarge.WaitAsync(TimeSpan.FromSeconds(2)))
                && !fits.IsCompleted && budget.Used == 6);
        }
        using (await fits.WaitAsync(TimeSpan.FromSeconds(2)))
            tests.Check("A smaller waiter can run after the old leases drain", budget.Used == 4);
        tests.Check("A request above the current limit fails without leaking a lease",
            await TestRun.FailsWithAsync<ArgumentOutOfRangeException>(() => budget.Acquire(5, default).WaitAsync(TimeSpan.FromSeconds(2))) && budget.Used == 0);

        int active = 0;
        var scheduler = new IoScheduler(_ => ("fixture-disk", true));
        async Task<int> Work()
        {
            int current = Interlocked.Increment(ref active);
            try { await Task.Delay(5); return current; }
            finally { Interlocked.Decrement(ref active); }
        }
        var counts = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => scheduler.Run(Path.Combine(root, i + ".bin"), Work, default)));
        tests.Check("Seek-heavy storage serializes disk operations across files", counts.All(count => count == 1) && active == 0);

        byte[] raw = FixtureBytes.Concat(Enumerable.Repeat(content, 64));
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(raw).ToArray();
        var chunk = TestFixtures.CompressedChunk("block", raw, encoded);
        var compressedFile = new Entry { Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
        var badChecksum = chunk with { CompressedMd5 = new string('0', 32) };
        byte[] archive = FixtureBytes.Seeded(11, 256 * 1024);
        var package = new ChannelSdk { Size = archive.Length, Md5 = Hashes.Digest(archive), Url = "https://fixture.mihoyo.com/sdk.zip" };
        await using (var destination = File.Create(Path.Combine(root, "download.part")))
        {
            bool streamed = false;
            var handler = new StreamHandler(attempt => new Fragmented(archive, 32768) { ReadCompleted = read =>
            {
                if (read == 3 && attempt == 1) throw new TimeoutException();
                if (read == 3 && destination.Position == 65536) streamed = true;
            } });
            using var source = new StreamingOfficial(protectedSettings.Game, handler) { RetryDelay = _ => TimeSpan.Zero };
            await source.DownloadPackage(package, destination, default);
            destination.Position = 0;
            byte[] copy = new byte[archive.Length];
            await destination.ReadExactlyAsync(copy);
            tests.Check("Component transfer streams to disk and retries without duplicating bytes",
                streamed && handler.Calls == 2 && destination.Length == archive.Length && copy.SequenceEqual(archive));
            tests.Check("Streaming components reject bad digests and truncated responses",
                await TestRun.FailsWithAsync<InvalidDataException>(() => source.DownloadPackage(package with { Md5 = chunk.Md5 }, destination, default))
                && await TestRun.FailsWithAsync<InvalidDataException>(() => source.DownloadPackage(package with { Size = package.Size + 1 }, destination, default)));
        }
        foreach (bool knownLength in new[] { false, true })
        {
            long? length = knownLength ? encoded.Length : null;
            using var source = new StreamingOfficial(protectedSettings.Game, new StreamHandler(_ => new Fragmented(encoded, 113), length));
            source.Progress = p => { if (p.Bytes > 0) TestRun.Assert(p.Total == length); };
            async Task<bool> DownloadMatches(Chunk requested)
            {
                using var output = new MemoryStream(raw.Length);
                await source.StreamChunk(compressedFile, requested, (_, bytes, token) => output.WriteAsync(bytes, token).AsTask(), new IoScheduler(), default);
                return output.Matches(raw);
            }
            tests.Check("Streaming decode checks raw and compressed bytes with " + (knownLength ? "known" : "unknown") + " response length", await DownloadMatches(chunk));
            tests.Check("Streaming compressed-checksum failures never return decoded payloads",
                await TestRun.FailsWithAsync<InvalidDataException>(() => DownloadMatches(badChecksum)));
            tests.Check("Bounded chunk reads decode " + (knownLength ? "known" : "unknown") + " response lengths",
                (await source.DownloadChunk(compressedFile, chunk, default)).SequenceEqual(raw));
            tests.Check("Bounded chunk reads reject corrupt compressed checksums",
                await TestRun.FailsWithAsync<InvalidDataException>(() => source.DownloadChunk(compressedFile, badChecksum, default)));
            tests.Check("Bounded reads reject extra bytes in uncompressed responses",
                await TestRun.FailsWithAsync<InvalidDataException>(() => source.DownloadChunk(compressedFile with { Download = compressedFile.Download with { Compression = 0 } },
                    chunk with { Size = encoded.Length - 1, CompressedMd5 = "" }, default)));
            tests.Check("Streaming decompression refuses output larger than the declared resource",
                await TestRun.FailsWithAsync<InvalidDataException>(() => DownloadMatches(chunk with { Size = 4 * 1024 * 1024 })));
        }
        foreach (string mode in new[] { "corrupt", "ignored", "wrong", "416" })
        {
            var recovery = new InterruptedDownload(Path.Combine(root, mode), mode);
            await recovery.Run();
            recovery.Validate();
            tests.Check("Full download repairs partial ranges after " + mode,
                recovery.Requests == (mode == "ignored" ? 1 : 2) && recovery.Received == InterruptedDownload.Size +
                    (mode == "corrupt" ? InterruptedDownload.Size - InterruptedDownload.Prefix : 0));
        }
        foreach (bool removeRecord in new[] { false, true })
        {
            string crashRoot = Path.Combine(root, removeRecord ? "ProcessKillNoRecord" : "ProcessKill");
            Directory.CreateDirectory(crashRoot);
            CrashRecoveryTests.Interrupt("--rebuild-child", crashRoot, 15, removeRecord.ToString());
            var crashSettings = At(crashRoot);
            var source = Source(crashSettings.Game);
            using var engine = new Engine(crashSettings, _ => { }, source: source);
            string target = Path.Combine(crashRoot, "target.bin");
            await engine.RebuildStandalone(entry, target, []);
            tests.Check("A real process kill preserves durable blocks " + (removeRecord ? "without a bitmap record" : "with a bitmap record"),
                source.Requests.Count == 3 && !source.Requests.Any(url => url.EndsWith("/b0", StringComparison.Ordinal)) && Hashes.Digest(target) == entry.Md5);
        }
    }
}
