using System.Buffers;

internal static class ChunkCacheAndReadWindowTests
{
    public static async Task RunAsync(TestRun tests)
    {
        static string Seed(string directory, string md5, byte[] content, bool compressed = false)
        {
            string path = Paths.Safe(directory, WorkspaceLayout.ChunksFolder + "/" + md5 + (compressed ? ".zchunk" : ".chunk"));
            FixtureBytes.Write(path, content);
            return path;
        }
        string root = tests.CreateDirectory("ChunkCacheAndReadWindow");
        var messages = new List<string>();
        var progress = new StageProgress(messages.Add);
        var probe = new FormattingProbe();
        progress.StartCount("核对", 10000, "项");
        progress.Report($"跳过 {probe}"); progress.Bytes($"跳过 {probe}", 1, 2);
        tests.Check("Throttled progress skips interpolation and phase formatting", probe.Calls == 0);
        progress.ReportNow($"强制 {probe}");
        tests.Check("Forced progress still renders its complete message", probe.Calls == 1 && messages[^1].Contains("probe"));
        progress.StartCount("完成", 2, "项");
        progress.Advance($"first {probe}"); progress.Advance($"last {probe}");
        tests.Check("Skipped progress formatting never skips item counts or the final message", probe.Calls == 2 && messages[^1].Contains("2/2 项") && messages[^1].Contains("100.0%") && messages[^1].Contains("last probe"));

        byte[] bytes = FixtureBytes.Concat(Enumerable.Repeat(FixtureBytes.Seeded(49, 1024), 64));
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(bytes).ToArray();
        using (var decoder = Official.Decoder(new MemoryStream(encoded)))
            tests.Check("Streaming cache verification enforces the decompressed byte limit",
                TestRun.FailsWith<InvalidDataException>(() => Hashes.ComputeDigest(decoder.Read, 4096, default, null, bytes.Length - 1)));
        var chunk = TestFixtures.CompressedChunk("compressed", bytes, encoded);
        string cacheDir = Path.Combine(root, "Cache");
        var cache = new ChunkCache(cacheDir);
        tests.Check("A missing block cache needs no per-block probing", ChunkCache.Index(cacheDir, default)?.Contains(chunk.Md5) == false);
        Directory.CreateDirectory(Path.Combine(cacheDir, WorkspaceLayout.ChunksFolder));
        tests.Check("An empty block cache needs no per-block probing", ChunkCache.Index(cacheDir, default)?.Contains(chunk.Md5) == false);
        var largeIndex = new ChunkCache.Lookup();
        for (int i = 0; i < 20000; i++) largeIndex.Add(i.ToString("X32"));
        tests.Check("Large cache indexes retain hits beyond 8192 and skip most misses",
            Enumerable.Range(0, 20000).All(i => largeIndex.Contains(i.ToString("x32"))) &&
            Enumerable.Range(20000, 1000).Count(i => largeIndex.Contains(i.ToString("x32"))) < 50);
        string compressedPath = Seed(cacheDir, chunk.Md5, encoded, true);
        tests.Check("A later update detects newly cached blocks", ChunkCache.Index(cacheDir, default)?.Contains(chunk.Md5) == true);
        var indexed = new TaskReadPlan { CacheIndex = new(() => ChunkCache.Index(cacheDir, default)) };
        var absent = chunk with { Md5 = Hashes.Digest([1, 2, 3]) };
        tests.Check("A nonempty cache skips missing blocks and keeps verified lookups for hits",
            !indexed.MayBeCached(absent) && indexed.MayBeCached(chunk));
        var selected = ChunkCache.Index(cacheDir, default, [absent.Key]);
        tests.Check("Small lookups probe only requested names and recognize compressed blocks",
            selected != null && !selected.Contains(chunk.Md5) && !selected.Contains(absent.Md5)
            && ChunkCache.Index(cacheDir, default, [chunk.Key])?.Contains(chunk.Md5) == true);
        tests.Check("An incomplete directory listing falls back to per-block probing",
            new TaskReadPlan { CacheIndex = new(() => null) }.MayBeCached(absent));
        tests.Check("Cache indexing observes cancellation", TestRun.FailsWith<OperationCanceledException>(
            () => ChunkCache.Index(cacheDir, new CancellationToken(true))));
        tests.Check("Compressed cached blocks are decoded and checked against the raw checksum", (await cache.Read(chunk, default))!.SequenceEqual(bytes));
        var pool = new ReadBufferPool();
        var pooledCache = new ChunkCache(cacheDir) { Buffers = pool };
        byte[] decoded = (await pooledCache.Read(chunk, default))!;
        tests.Check("Compressed reads decode only the file bytes and return an independent checked result", decoded.SequenceEqual(bytes) && pool.Rents == 1 && pool.Returns == 1);
        tests.Check("Later compressed reads reuse temporary buffers without changing earlier results", (await pooledCache.Read(chunk, default))!.SequenceEqual(bytes)
            && decoded.SequenceEqual(bytes) && pool.Rents == 2 && pool.Returns == 2 && pool.Allocations == 1);
        using (var cancelRead = new CancellationTokenSource())
        {
            string identity = Native.Stat(compressedPath).Fingerprint;
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => pooledCache.Read(chunk, cancelRead.Token,
                (read, _) => { if (read > 0) cancelRead.Cancel(); }));
            tests.Check("Cancelling a pooled read returns its buffer and preserves the cache", stopped && pool.Rents == pool.Returns && Native.Stat(compressedPath).Fingerprint == identity);
        }
        bool callbackFailed = await TestRun.FailsWithAsync(() => pooledCache.Read(chunk, default,
            (_, _) => throw new IOException("Injected progress failure")), error => error is IOException { Message: "Injected progress failure" });
        tests.Check("Read callback failures also return rented compression buffers", callbackFailed && pool.Rents == pool.Returns);
        File.WriteAllBytes(compressedPath, [1, 2, 3]);
        tests.Check("Damaged compressed caches are rejected and their rented buffers returned", await pooledCache.Read(chunk, default) == null && pool.Rents == pool.Returns);
        tests.Check("Corrupt private cache blocks are removed", !File.Exists(compressedPath));
        File.WriteAllBytes(compressedPath, [1, 2, 3]);
        File.WriteAllText(compressedPath + ":notes", "keep");
        tests.Check("Damaged caches with named streams are preserved", await pooledCache.Read(chunk, default) == null
            && File.ReadAllText(compressedPath + ":notes") == "keep");
        File.Delete(compressedPath);
        File.WriteAllBytes(compressedPath, compressor.Wrap(bytes.Reverse().ToArray()).ToArray());
        Native.Link(compressedPath, compressedPath + ".alias");
        tests.Check("Decodable compressed blocks with the wrong raw checksum release their buffers", await pooledCache.Read(chunk, default) == null && pool.Rents == pool.Returns);
        tests.Check("Damaged caches with additional links are preserved", File.Exists(compressedPath));
        string rawPath = Seed(cacheDir, chunk.Md5, bytes);
        tests.Check("Valid raw cache blocks remain usable after a compressed cache is damaged", (await cache.Read(chunk, default))!.SequenceEqual(bytes));
        byte[] tinyBytes = [1, 2, 3];
        var tiny = TestFixtures.ChunkAt(tinyBytes, 0, tinyBytes.Length, "tiny");
        Seed(cacheDir, tiny.Md5, tinyBytes);
        int rents = pool.Rents;
        tests.Check("Raw cache reads return owned data without renting a compression buffer", (await pooledCache.Read(tiny, default))!.SequenceEqual(tinyBytes) && pool.Rents == rents);
        using (var cancel = new CancellationTokenSource())
        {
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => cache.Read(chunk, cancel.Token,
                (read, _) => { if (read > 0) cancel.Cancel(); }));
            tests.Check("Cancelling cached block reads leaves resumable cache files intact", stopped && File.Exists(rawPath));
        }

        var settings = TestFixtures.Workspace(Path.Combine(root, "Maintenance"), "genshin", "cn");
        string current = Seed(settings.CacheDir, chunk.Md5, encoded, true);
        string obsolete = Seed(settings.CacheDir, tiny.Md5, tinyBytes);
        string unknown = Paths.Safe(settings.CacheDir, "chunks/notes.zchunk"); File.WriteAllText(unknown, "keep");
        Manifest[] active = [new() { Entries = [new() { Chunks = [chunk] }] }];
        string referenced = Seed(settings.CacheDir, chunk.Md5, bytes);
        string compressed = Seed(settings.CacheDir, tiny.Md5, encoded, true);
        string mismatch = Seed(settings.CacheDir, Hashes.Digest(encoded), bytes);
        string truncatedCache = Seed(settings.CacheDir, Hashes.Digest(encoded), encoded[..^1], true);
        byte[] busyBytes = [9, 5];
        string busy = Seed(settings.CacheDir, Hashes.Digest(busyBytes), busyBytes);
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Native.Link(referenced, referenced + ".alias");
            tests.Check("Only verified private raw and compressed blocks count toward reclaimable storage",
                CacheMaintenance.Reclaimable(settings, default) == Native.Stat(obsolete).Allocation + Native.Stat(current).Allocation
                && File.Exists(referenced));
            File.Delete(referenced + ".alias");
            byte[] stale = FixtureBytes.Seeded(738, 8192);
            string packed = Seed(settings.CacheDir, Hashes.Digest(stale), compressor.Wrap(stale).ToArray(), true);
            string other = Seed(settings.CacheDir, Hashes.Digest(busyBytes), compressor.Wrap(busyBytes).ToArray(), true);
            var linkedBytes = FixtureBytes.Seeded(739, 8192);
            var streamedBytes = FixtureBytes.Seeded(740, 8192);
            string linkedCache = Seed(settings.CacheDir, Hashes.Digest(linkedBytes), compressor.Wrap(linkedBytes).ToArray(), true);
            string streamedCache = Seed(settings.CacheDir, Hashes.Digest(streamedBytes), compressor.Wrap(streamedBytes).ToArray(), true);
            Native.Link(linkedCache, linkedCache + ".user");
            File.WriteAllText(streamedCache + ":user", "keep");
            Dictionary<Native.FileStamp, string> checks = [];
            CacheMaintenance.Run(settings, active, false, default, _ => { }, earlyChecks: checks);
            tests.Check("Truncated compressed blocks are remembered but never deleted",
                checks.ContainsValue(Path.GetFileName(truncatedCache)) && File.Exists(truncatedCache));
            tests.Check("Pressure retires only verified obsolete compressed blocks",
                !File.Exists(packed) && !File.Exists(other) && File.Exists(current) && File.Exists(compressed));
            tests.Check("Early compressed cleanup protects extra names and alternate streams",
                File.Exists(linkedCache) && File.ReadAllText(streamedCache + ":user") == "keep");
            using (var metrics = OperationMetrics.Start())
            {
                long warm = CacheMaintenance.Reclaimable(settings, default, checks);
                long hashed = metrics.HashBytes;
                long cold = CacheMaintenance.Reclaimable(settings, default);
                tests.Check("Space hints reuse only unchanged blocks from this cleanup",
                    warm == cold && metrics.HashBytes == hashed * 2 + 2 * bytes.Length);
                File.WriteAllBytes(mismatch, encoded);
                tests.Check("Replacing a rejected block invalidates the previous estimate",
                    CacheMaintenance.Reclaimable(settings, default, checks) == cold + Native.Stat(mismatch).Allocation);
            }
        }
        tests.Check("Early cache cleanup requires an unreferenced block with matching bytes",
            !File.Exists(obsolete) && File.Exists(referenced) && File.Exists(compressed) && File.Exists(mismatch) && File.Exists(busy));
        Seed(settings.CacheDir, tiny.Md5, tinyBytes);
        CacheMaintenance.Run(settings, [new Manifest(), .. active], false, default, _ => { });
        tests.Check("Automatic cleanup protects both formats across clients and removes both obsolete variants",
            File.Exists(current) && File.Exists(referenced) && !File.Exists(obsolete) && !File.Exists(compressed));
        using (var stop = new CancellationTokenSource())
            tests.Check("Cancelling cleanup after one deletion preserves the remaining block and unknown names",
                TestRun.FailsWith<OperationCanceledException>(() => CacheMaintenance.Run(settings, [], true, stop.Token, _ => stop.Cancel()))
                && File.Exists(current) != File.Exists(referenced) && File.ReadAllText(unknown) == "keep");
        CacheMaintenance.Run(settings, [], true, default, _ => { });
        tests.Check("Manual cache cleaning handles compressed blocks while preserving unknown names",
            !File.Exists(current) && !File.Exists(referenced) && File.ReadAllText(unknown) == "keep");

        var firstCache = Seed(settings.CacheDir, chunk.Md5, encoded, true);
        var secondCache = Seed(settings.CacheDir, tiny.Md5, compressor.Wrap(tinyBytes).ToArray(), true);
        CacheMaintenance.Run(settings, [new Manifest()], false, default, _ => { }, [], () => true);
        tests.Check("Reclamation stops once the next write fits", File.Exists(firstCache) != File.Exists(secondCache));
        var localBytes = FixtureBytes.Seeded(95, 1024 * 1024);
        var noisy = TestFixtures.ChunkAt(localBytes, 0, 65536);
        byte[] oversized = compressor.Wrap(localBytes.AsSpan(0, noisy.Size)).ToArray();
        string noisyPath = Seed(cacheDir, noisy.Md5, oversized, true);
        tests.Check("Compressed input larger than the raw block decodes without an oversized pool rental",
            oversized.Length > noisy.InputBytes && (await pooledCache.Read(noisy, default))!.AsSpan().SequenceEqual(localBytes.AsSpan(0, noisy.Size))
            && pool.Rents == rents);
        using (var stop = new CancellationTokenSource())
            tests.Check("Cancelling incremental cache decoding releases the input without a rental",
                await TestRun.FailsWithAsync<OperationCanceledException>(() => pooledCache.Read(noisy, stop.Token, (_, _) => stop.Cancel()))
                && TestFixtures.CanOpenExclusively(noisyPath) && pool.Rents == rents);
        Seed(cacheDir, tiny.Md5, new byte[1024 * 1024], true);
        tests.Check("A large corrupt cache for a tiny block falls back to raw data without a large allocation",
            (await pooledCache.Read(tiny, default))!.SequenceEqual(tinyBytes) && pool.Rents == rents);
        string localPath = Path.Combine(root, "source.bin"); File.WriteAllBytes(localPath, localBytes);
        var parts = Enumerable.Range(0, 256).Select(i => TestFixtures.ChunkAt(localBytes, i * 4096, 4096, "part" + i)).ToList();
        var index = parts.ToDictionary(x => x.Key, x => new List<LocalChunk> { new(localPath, x.Offset) });
        var plans = TaskReadPlan.Create(index, LocalReadPlan.MaxBytes);
        var reversed = TaskReadPlan.Create(index.Reverse().ToDictionary(), LocalReadPlan.MaxBytes);
        tests.Check("Unordered index hits produce identical bounded windows",
            plans.Count == reversed.Count && plans.All(p => reversed[p.Key] == p.Value));
        var ordered = parts.Select(part => new Entry { Chunks = [part] }).ToArray();
        var readPlan = new TaskReadPlan { Index = index };
        tests.Check("Ordered source reads reuse the file list and shuffled reads retain the same order",
            ReferenceEquals(ordered, readPlan.Order(ordered)) && readPlan.Order(ordered.Reverse().ToArray()).SequenceEqual(ordered));
        var cancelledPlan = new CancellationToken(true);
        tests.Check("Cancellation stops both local grouping and file ordering",
            TestRun.FailsWith<OperationCanceledException>(() => TaskReadPlan.Create(index, LocalReadPlan.MaxBytes, cancelledPlan)) &&
            TestRun.FailsWith<OperationCanceledException>(() => readPlan.Order(ordered, cancelledPlan)));
        int calls = 0;
        using (var reader = new LocalChunkReader { ReadIssued = (_, _) => calls++ })
        {
            foreach (var part in parts)
                if (Hashes.DigestMemory(await reader.Read(localPath, part.Offset, part.Size, default, plans[part.Key])) != part.Md5) throw new Exception("Wrong coalesced bytes");
            tests.Check("Adjacent planned blocks share bounded reads while every block keeps its own checksum", calls == (localBytes.Length + LocalReadPlan.MaxBytes - 1) / LocalReadPlan.MaxBytes && plans.Count == parts.Count && plans.Values.All(x => x.Size <= LocalReadPlan.MaxBytes));
            reader.Clear();
            tests.Check("Releasing local read windows allows the source to be reopened exclusively", TestFixtures.CanOpenExclusively(localPath));
        }
        var gaps = parts.Take(3).ToDictionary(x => x.Key, x => new List<LocalChunk> { new(localPath, x.Offset * 2) });
        tests.Check("Non-adjacent source ranges are not merged or read ahead", TaskReadPlan.Create(gaps, LocalReadPlan.MaxBytes).Count == 0);
        using (var firstCancelled = new CancellationTokenSource())
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var release = new ManualResetEventSlim())
        {
            var entered = TestRun.Signal();
            int reads = 0;
            using var reader = new LocalChunkReader { ReadIssued = (_, _) =>
            {
                Interlocked.Increment(ref reads); entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Read fixture timed out");
            } };
            var plan = new LocalReadPlan(localPath, 0, 8192);
            var first = Task.Run(() => reader.Read(localPath, 0, 4096, firstCancelled.Token, plan));
            await entered.Task.WaitAsync(timeout.Token);
            var second = reader.Read(localPath, 4096, 4096, timeout.Token, plan);
            firstCancelled.Cancel(); release.Set();
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => first);
            tests.Check("Cancelling one block keeps a shared adjacent read alive for its other consumer", stopped
                && (await second).Span.SequenceEqual(localBytes[4096..8192]) && reads == 1);
        }
        string shortPath = Path.Combine(root, "short.bin"); File.WriteAllBytes(shortPath, localBytes[..6000]);
        using (var reader = new LocalChunkReader())
        {
            var plan = new LocalReadPlan(shortPath, 0, 12288);
            ReadOnlyMemory<byte> first = await reader.Read(shortPath, 0, 4096, default, plan);
            bool rejected = await TestRun.FailsWithAsync<EndOfStreamException>(() => reader.Read(shortPath, 8192, 4096, default, plan));
            tests.Check("A truncated batch still provides valid prefix blocks and rejects missing ranges", first.Span.SequenceEqual(localBytes[..4096]) && rejected);
        }

        var resume = TestFixtures.Workspace(Path.Combine(root, "Resume"), "genshin", "cn");
        using (var local = new Engine(resume, _ => { }, source: new MultiGameOfficial(resume.Game, [], [])))
        {
            using (var metrics = OperationMetrics.Start())
            {
                var file = new Entry { Name = "windows.bin", Size = localBytes.Length, Md5 = Hashes.Digest(localBytes), Chunks = parts };
                await local.RebuildStandalone(file, Path.Combine(root, file.Name), index);
                tests.Check("The active payload budget covers a coalesced local window and releases it after writing",
                    metrics.PeakPayload >= local.Resources.Scheduler.Policy.WindowBytes && local.Resources.Scheduler.ReservedBytes == 0);
            }
        }
        MultiGameOfficial CompressedSource() => new(resume.Game, [], new() { [chunk.Id] = encoded });
        var resource = new Entry { Name = "resumed.bin", Size = bytes.Length, Md5 = chunk.Md5, Chunks = [chunk], Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
        string output = Path.Combine(resume.Root, "output.bin");
        FixtureBytes.Write(output, "original");
        using (var cancel = new CancellationTokenSource())
        using (var engine = new Engine(resume, message => { if (message.Contains("正在将重建文件写入磁盘")) cancel.Cancel(); }, cancel.Token, CompressedSource()))
        {
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => engine.RebuildStandalone(resource, output, []));
            tests.Check("Cancellation keeps the original target and verified partial without a second block-cache write", stopped && File.ReadAllText(output) == "original"
                && Paths.Files(Path.Combine(resume.CacheDir, "rebuild")).Any(path => path.EndsWith(".data"))
                && !File.Exists(Paths.Safe(resume.CacheDir, "chunks/" + chunk.Md5 + ".zchunk")) && !File.Exists(output + ".hoyo-part"));
        }
        var resumeSource = CompressedSource();
        using (var engine = new Engine(resume, _ => { }, source: resumeSource))
        {
            await engine.RebuildStandalone(resource, output, []);
            tests.Check("Cancelled reconstruction resumes from its verified partial without another download", resumeSource.Requests.Count == 0 && Hashes.Digest(output) == resource.Md5);
        }
        string damaged = Path.Combine(root, "damaged-source.bin");
        byte[] damagedBytes = localBytes.ToArray(); damagedBytes[0] ^= 1; File.WriteAllBytes(damaged, damagedBytes);
        var rebuilt = new Entry { Name = "fallback.bin", Size = 8192, Md5 = Hashes.DigestMemory(localBytes.AsMemory(0, 8192)), Chunks = parts[..2] };
        var fallback = rebuilt.Chunks.ToDictionary(x => x.Key, x => new List<LocalChunk> { new(damaged, x.Offset), new(localPath, x.Offset) });
        using (var source = CompressedSource())
        using (var resolver = new ChunkResolver(new(resume, _ => { }, default, source)))
        {
            resolver.Reuse.Plan([]);
            var plan = new TaskReadPlan { Index = fallback };
            var part = parts[0];
            var bad = fallback[part.Key][0];
            await resolver.Buffered(rebuilt, part, plan, null, default);
            resolver.LocalChunks.Clear();
            var child = new TaskReadPlan(plan) { Index = fallback };
            await resolver.Buffered(rebuilt, part, child, null, default);
            tests.Check("Only the damaged range is skipped across repair batches of this task",
                child.Rejected(bad, part) && !child.Rejected(bad, parts[1]) && !new TaskReadPlan().Rejected(bad, part)
                && TestFixtures.CanOpenExclusively(damaged) && !TestFixtures.CanOpenExclusively(localPath));
        }
        var fallbackSource = CompressedSource();
        using (var engine = new Engine(resume, _ => { }, source: fallbackSource))
        {
            string target = Path.Combine(root, "fallback.bin");
            await engine.RebuildStandalone(rebuilt, target, fallback);
            tests.Check("A corrupt member of a batched read falls back independently without discarding valid members", fallbackSource.Requests.Count == 0 && Hashes.Digest(target) == rebuilt.Md5);
        }
        var rangeSource = CompressedSource();
        using (var engine = new Engine(resume, _ => { }, source: rangeSource))
        using (var writer = File.Open(damaged, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            var resolver = engine.Resources.Resolver;
            resolver.Reuse.Register(damaged, rebuilt.Chunks);
            var sources = new TaskReadPlan();
            sources.Index[parts[0].Key] = [new(localPath, 0)];
            var second = await resolver.Buffered(rebuilt, parts[1], sources, null, default);
            var first = await resolver.Buffered(rebuilt, parts[0], sources, null, default);
            tests.Check("Writable registered ranges are checked before falling back to installed blocks",
                rangeSource.Requests.Count == 0 && first.Span.SequenceEqual(localBytes.AsSpan(0, 4096))
                && second.Span.SequenceEqual(localBytes.AsSpan(4096, 4096)) && resolver.Reuse.Hot(parts[1]) != null);
        }
        var large = FixtureBytes.Seeded(35, ChunkResolver.StreamThreshold);
        string intact = Path.Combine(root, "large-valid");
        File.WriteAllBytes(intact, large);
        var largeFile = TestFixtures.FileEntry("large.blk", large);
        foreach (bool truncated in new[] { true, false })
        {
            File.WriteAllBytes(damaged, new byte[truncated ? 1 : large.Length]);
            var official = new MultiGameOfficial(resume.Game, [], new() { [largeFile.Md5] = large });
            using var engine = new Engine(resume, _ => { }, source: official);
            string target = Path.Combine(root, "large-" + truncated);
            List<LocalChunk> locations = [new(damaged, 0)];
            if (truncated) locations.Add(new(intact, 0));
            await engine.RebuildStandalone(largeFile, target, new() { [(largeFile.Md5, large.Length)] = locations });
            tests.Check(truncated ? "A truncated stream falls back to the next local range" : "A bad streamed digest falls back to the official source",
                Hashes.Digest(target) == largeFile.Md5 && official.Requests.Count == (truncated ? 0 : 1) && engine.Resources.Scheduler.ReservedBytes == 0);
        }
    }
    sealed class ReadBufferPool : ArrayPool<byte>
    {
        byte[]? buffer;
        public int Rents, Returns, Allocations;
        public override byte[] Rent(int minimumLength)
        {
            if (Rents != Returns) throw new Exception("Buffer already leased");
            if (buffer == null || buffer.Length < minimumLength)
            { buffer = new byte[minimumLength + 37]; Allocations++; }
            Rents++;
            Array.Fill(buffer, (byte)0xa5);
            return buffer;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            if (Rents == Returns || !ReferenceEquals(array, buffer)) throw new Exception("Wrong or duplicate buffer return");
            Returns++;
            Array.Fill(array, (byte)0xdd);
        }
    }
    sealed class FormattingProbe { public int Calls; public override string ToString() { Calls++; return "probe"; } }
}
