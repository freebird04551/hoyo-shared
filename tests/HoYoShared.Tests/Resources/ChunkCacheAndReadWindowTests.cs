using System.Buffers;
using HoYoShared.Core;
using ZstdSharp;

internal static class ChunkCacheAndReadWindowTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        void Seed(string directory, string md5, byte[] content, bool compressed = false)
        { string path = Paths.Safe(directory, WorkspaceLayout.ChunksFolder + "/" + md5 + (compressed ? ".zchunk" : ".chunk")); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, content); }
        string root = Path.Combine(temporaryRoot, "ChunkCacheAndReadWindow"); Directory.CreateDirectory(root);
        var messages = new List<string>();
        var progress = new StageProgress(messages.Add);
        var probe = new FormattingProbe();
        progress.StartCount("核对", 10000, "项");
        progress.Report($"跳过 {probe}"); progress.Bytes($"跳过 {probe}", 1, 2);
        tests.Check("Throttled progress skips interpolation and phase formatting", probe.Calls == 0);
        progress.Report($"强制 {probe}", true);
        tests.Check("Forced progress still renders its complete message", probe.Calls == 1 && messages[^1].Contains("probe"));
        progress.StartCount("完成", 2, "项");
        progress.Advance($"first {probe}"); progress.Advance($"last {probe}");
        tests.Check("Skipped progress formatting never skips item counts or the final message", probe.Calls == 2 && messages[^1].Contains("2/2 项") && messages[^1].Contains("100.0%") && messages[^1].Contains("last probe"));

        byte[] bytes = new byte[65536]; new Random(49).NextBytes(bytes.AsSpan(0, 1024));
        for (int i = 1024; i < bytes.Length; i += 1024) bytes.AsSpan(0, 1024).CopyTo(bytes.AsSpan(i, 1024));
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(bytes).ToArray();
        var chunk = new Chunk { Id = "compressed", Md5 = Hashes.Digest(bytes), Size = bytes.Length, CompressedSize = encoded.Length, CompressedMd5 = Hashes.Digest(encoded) };
        var cache = new ChunkCache(Path.Combine(root, "Cache"));
        string compressedPath = Paths.Safe(Path.Combine(root, "Cache"), "chunks/" + chunk.Md5 + ".zchunk");
        Seed(Path.Combine(root, "Cache"), chunk.Md5, encoded, true);
        tests.Check("Compressed cached blocks are decoded and checked against the raw checksum", (await cache.Read(chunk, default))!.SequenceEqual(bytes));
        var pool = new ReadBufferPool();
        var pooledCache = new ChunkCache(Path.Combine(root, "Cache")) { Buffers = pool };
        byte[] decoded = (await pooledCache.Read(chunk, default))!;
        tests.Check("Compressed reads decode only the file bytes and return an independent checked result", decoded.SequenceEqual(bytes) && pool.Rents == 1 && pool.Returns == 1);
        tests.Check("Later compressed reads reuse temporary buffers without changing earlier results", (await pooledCache.Read(chunk, default))!.SequenceEqual(bytes)
            && decoded.SequenceEqual(bytes) && pool.Rents == 2 && pool.Returns == 2 && pool.Allocations == 1);
        using (var cancelRead = new CancellationTokenSource())
        {
            string identity = Native.Stat(compressedPath).Fingerprint;
            bool stopped = await TestRun.FailsWithAsync(() => pooledCache.Read(chunk, cancelRead.Token,
                (read, _) => { if (read > 0) cancelRead.Cancel(); }), error => error is OperationCanceledException);
            tests.Check("Cancelling a pooled read returns its buffer and preserves the cache", stopped && pool.Rents == pool.Returns && Native.Stat(compressedPath).Fingerprint == identity);
        }
        bool callbackFailed = await TestRun.FailsWithAsync(() => pooledCache.Read(chunk, default,
            (_, _) => throw new IOException("Injected progress failure")), error => error is IOException { Message: "Injected progress failure" });
        tests.Check("Read callback failures also return rented compression buffers", callbackFailed && pool.Rents == pool.Returns);
        File.WriteAllBytes(compressedPath, [1, 2, 3]);
        tests.Check("Damaged compressed caches are rejected and their rented buffers returned", await pooledCache.Read(chunk, default) == null && pool.Rents == pool.Returns);
        File.WriteAllBytes(compressedPath, compressor.Wrap(bytes.Reverse().ToArray()).ToArray());
        tests.Check("Decodable compressed blocks with the wrong raw checksum release their buffers", await pooledCache.Read(chunk, default) == null && pool.Rents == pool.Returns);
        Seed(Path.Combine(root, "Cache"), chunk.Md5, bytes);
        tests.Check("Valid raw cache blocks remain usable after a compressed cache is damaged", (await cache.Read(chunk, default))!.SequenceEqual(bytes));
        var tiny = new Chunk { Id = "tiny", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        Seed(Path.Combine(root, "Cache"), tiny.Md5, [1, 2, 3]);
        int rents = pool.Rents;
        tests.Check("Raw cache reads return owned data without renting a compression buffer", (await pooledCache.Read(tiny, default))!.SequenceEqual(new byte[] { 1, 2, 3 }) && pool.Rents == rents);
        using (var cancel = new CancellationTokenSource())
        {
            bool stopped = await TestRun.FailsWithAsync(() => cache.Read(chunk, cancel.Token,
                (read, _) => { if (read > 0) cancel.Cancel(); }), error => error is OperationCanceledException);
            tests.Check("Cancelling cached block reads leaves resumable cache files intact", stopped && File.Exists(Path.ChangeExtension(compressedPath, ".chunk")));
        }

        var settings = TestFixtures.Workspace(Path.Combine(root, "Maintenance"), "genshin", "cn");
        Seed(settings.CacheDir, chunk.Md5, encoded, true);
        Seed(settings.CacheDir, tiny.Md5, [1, 2, 3]);
        string current = Paths.Safe(settings.CacheDir, "chunks/" + chunk.Md5 + ".zchunk");
        string unknown = Paths.Safe(settings.CacheDir, "chunks/notes.zchunk"); File.WriteAllText(unknown, "keep");
        CacheMaintenance.Run(settings, [new() { Entries = [new() { Chunks = [chunk] }] }], false, default, _ => { });
        tests.Check("Automatic cleanup retains referenced compressed blocks and removes obsolete raw blocks", File.Exists(current) && !File.Exists(Paths.Safe(settings.CacheDir, "chunks/" + tiny.Md5 + ".chunk")));
        CacheMaintenance.Run(settings, [], true, default, _ => { });
        tests.Check("Manual cache cleaning handles compressed blocks while preserving unknown names", !File.Exists(current) && File.ReadAllText(unknown) == "keep");

        byte[] localBytes = new byte[1024 * 1024]; new Random(95).NextBytes(localBytes);
        var noisy = TestFixtures.FileEntry("noisy", localBytes[..65536]).Chunks.Single();
        byte[] oversized = compressor.Wrap(localBytes.AsSpan(0, noisy.Size)).ToArray();
        Seed(Path.Combine(root, "Cache"), noisy.Md5, oversized, true);
        tests.Check("Compressed input larger than the raw block decodes without an oversized pool rental",
            oversized.Length > noisy.InputBytes && (await pooledCache.Read(noisy, default))!.SequenceEqual(localBytes[..noisy.Size])
            && pool.Rents == rents);
        using (var stop = new CancellationTokenSource())
            tests.Check("Cancelling incremental cache decoding releases the input without a rental",
                await TestRun.FailsWithAsync(() => pooledCache.Read(noisy, stop.Token, (_, _) => stop.Cancel()),
                    error => error is OperationCanceledException)
                && CanOpenExclusively(Path.Combine(root, "Cache", "chunks", noisy.Md5 + ".zchunk")) && pool.Rents == rents);
        Seed(Path.Combine(root, "Cache"), tiny.Md5, new byte[1024 * 1024], true);
        tests.Check("A large corrupt cache for a tiny block falls back to raw data without a large allocation",
            (await pooledCache.Read(tiny, default))!.SequenceEqual(new byte[] { 1, 2, 3 }) && pool.Rents == rents);
        string localPath = Path.Combine(root, "source.bin"); File.WriteAllBytes(localPath, localBytes);
        var parts = Enumerable.Range(0, 256).Select(i => new Chunk { Id = "part" + i, Offset = i * 4096, Size = 4096, Md5 = Hashes.DigestMemory(localBytes.AsMemory(i * 4096, 4096)) }).ToList();
        var index = parts.ToDictionary(x => (x.Md5, x.Size), x => new List<LocalChunk> { new(localPath, x.Offset) });
        var plans = TaskReadPlan.Create(index.Keys.ToHashSet(), index, LocalReadPlan.MaxBytes);
        int calls = 0;
        using (var reader = new LocalChunkReader { ReadIssued = (_, _) => calls++ })
        {
            foreach (var part in parts)
                if (Hashes.DigestMemory(await reader.Read(localPath, part.Offset, part.Size, default, plans[(part.Md5, part.Size)])) != part.Md5) throw new Exception("Wrong coalesced bytes");
            tests.Check("Adjacent planned blocks share bounded reads while every block keeps its own checksum", calls == (localBytes.Length + LocalReadPlan.MaxBytes - 1) / LocalReadPlan.MaxBytes && plans.Count == parts.Count && plans.Values.All(x => x.Size <= LocalReadPlan.MaxBytes));
            reader.Clear();
            tests.Check("Releasing local read windows allows the source to be reopened exclusively", CanOpenExclusively(localPath));
        }
        var gaps = parts.Take(3).ToDictionary(x => (x.Md5, x.Size), x => new List<LocalChunk> { new(localPath, x.Offset * 2) });
        tests.Check("Non-adjacent source ranges are not merged or read ahead", TaskReadPlan.Create(gaps.Keys.ToHashSet(), gaps, LocalReadPlan.MaxBytes).Count == 0);
        using (var firstCancelled = new CancellationTokenSource())
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var release = new ManualResetEventSlim())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            bool stopped = await TestRun.FailsWithAsync(() => first, error => error is OperationCanceledException);
            tests.Check("Cancelling one block keeps a shared adjacent read alive for its other consumer", stopped
                && (await second).Span.SequenceEqual(localBytes[4096..8192]) && reads == 1);
        }
        string shortPath = Path.Combine(root, "short.bin"); File.WriteAllBytes(shortPath, localBytes[..6000]);
        using (var reader = new LocalChunkReader())
        {
            var plan = new LocalReadPlan(shortPath, 0, 12288);
            ReadOnlyMemory<byte> first = await reader.Read(shortPath, 0, 4096, default, plan);
            bool rejected = await TestRun.FailsWithAsync(() => reader.Read(shortPath, 8192, 4096, default, plan), error => error is EndOfStreamException);
            tests.Check("A truncated batch still provides valid prefix blocks and rejects missing ranges", first.Span.SequenceEqual(localBytes[..4096]) && rejected);
        }

        var resume = TestFixtures.Workspace(Path.Combine(root, "Resume"), "genshin", "cn");
        using (var local = new Engine(resume, _ => { }, source: new MultiGameOfficial(resume.Game, [], [])))
        {
            var metrics = OperationMetrics.Active.Value = new OperationMetrics();
            try
            {
                var file = new Entry { Name = "windows.bin", Size = localBytes.Length, Md5 = Hashes.Digest(localBytes), Chunks = parts };
                await local.RebuildStandalone(file, Path.Combine(root, file.Name), index);
                tests.Check("The active payload budget covers a coalesced local window and releases it after writing",
                    metrics.PeakPayload >= local.Resources.Scheduler.Policy.WindowBytes && local.Resources.Scheduler.ReservedBytes == 0);
            }
            finally { OperationMetrics.Active.Value = null; }
        }
        MultiGameOfficial CompressedSource() => new(resume.Game, [], new() { [chunk.Id] = encoded });
        var resource = new Entry { Name = "resumed.bin", Size = bytes.Length, Md5 = chunk.Md5, Chunks = [chunk], Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
        string output = Path.Combine(resume.Root, "output.bin"); Directory.CreateDirectory(resume.Root); File.WriteAllText(output, "original");
        using (var cancel = new CancellationTokenSource())
        using (var source = CompressedSource())
        using (var engine = new Engine(resume, message => { if (message.Contains("正在将重建文件写入磁盘")) cancel.Cancel(); }, cancel.Token, source))
        {
            bool stopped = await TestRun.FailsWithAsync(() => engine.RebuildStandalone(resource, output, []), error => error is OperationCanceledException);
            tests.Check("Cancellation keeps the original target and verified partial without a second block-cache write", stopped && File.ReadAllText(output) == "original"
                && Paths.Files(Path.Combine(resume.CacheDir, "rebuild")).Any(path => path.EndsWith(".data"))
                && !File.Exists(Paths.Safe(resume.CacheDir, "chunks/" + chunk.Md5 + ".zchunk")) && !File.Exists(output + ".hoyo-part"));
        }
        using (var source = CompressedSource())
        using (var engine = new Engine(resume, _ => { }, source: source))
        {
            await engine.RebuildStandalone(resource, output, []);
            tests.Check("Cancelled reconstruction resumes from its verified partial without another download", source.Requests.Count == 0 && Hashes.Digest(output) == resource.Md5);
        }
        string damaged = Path.Combine(root, "damaged-source.bin");
        byte[] damagedBytes = localBytes.ToArray(); damagedBytes[0] ^= 1; File.WriteAllBytes(damaged, damagedBytes);
        var fallback = parts.Take(2).ToDictionary(x => (x.Md5, x.Size), x => new List<LocalChunk> { new(damaged, x.Offset), new(localPath, x.Offset) });
        var rebuilt = new Entry { Name = "fallback.bin", Size = 8192, Md5 = Hashes.Digest(localBytes[..8192]), Chunks = parts.Take(2).ToList() };
        using (var source = CompressedSource())
        using (var engine = new Engine(resume, _ => { }, source: source))
        {
            string target = Path.Combine(root, "fallback.bin");
            await engine.RebuildStandalone(rebuilt, target, fallback);
            tests.Check("A corrupt member of a batched read falls back independently without discarding valid members", source.Requests.Count == 0 && Hashes.Digest(target) == rebuilt.Md5);
        }
        using (var source = CompressedSource())
        using (var engine = new Engine(resume, _ => { }, source: source))
        using (var writer = File.Open(damaged, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            var resolver = engine.Resources.Resolver;
            resolver.Reuse.Register(damaged, rebuilt.Chunks);
            var second = await resolver.Buffered(rebuilt, parts[1], [], [], null, default);
            var first = await resolver.Buffered(rebuilt, parts[0], new() { [(parts[0].Md5, parts[0].Size)] = [new(localPath, 0)] }, [], null, default);
            tests.Check("Writable registered ranges are checked before falling back to installed blocks",
                source.Requests.Count == 0 && first.Span.SequenceEqual(localBytes.AsSpan(0, 4096))
                && second.Span.SequenceEqual(localBytes.AsSpan(4096, 4096)) && resolver.Reuse.Hot(parts[1]) != null);
        }
        byte[] large = new byte[ChunkResolver.StreamThreshold];
        new Random(35).NextBytes(large);
        string intact = Path.Combine(root, "large-valid");
        File.WriteAllBytes(intact, large);
        var largeFile = TestFixtures.FileEntry("large.blk", large);
        foreach (bool truncated in new[] { true, false })
        {
            File.WriteAllBytes(damaged, new byte[truncated ? 1 : large.Length]);
            using var official = new MultiGameOfficial(resume.Game, [], new() { [largeFile.Md5] = large });
            using var engine = new Engine(resume, _ => { }, source: official);
            string target = Path.Combine(root, "large-" + truncated);
            List<LocalChunk> locations = [new(damaged, 0)];
            if (truncated) locations.Add(new(intact, 0));
            await engine.RebuildStandalone(largeFile, target, new() { [(largeFile.Md5, large.Length)] = locations });
            tests.Check(truncated ? "A truncated stream falls back to the next local range" : "A bad streamed digest falls back to the official source",
                Hashes.Digest(target) == largeFile.Md5 && official.Requests.Count == (truncated ? 0 : 1) && engine.Resources.Scheduler.ReservedBytes == 0);
        }
        return tests.Passed;
    }
    static bool CanOpenExclusively(string path) { using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
    sealed class ReadBufferPool : ArrayPool<byte>
    {
        byte[]? available, leased;
        public int Rents, Returns, Allocations;
        public override byte[] Rent(int minimumLength)
        {
            if (leased != null) throw new Exception("Buffer already leased");
            Rents++;
            if (available == null || available.Length < minimumLength)
            { available = new byte[minimumLength + 37]; Allocations++; }
            leased = available;
            available = null;
            Array.Fill(leased, (byte)0xa5);
            return leased;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!ReferenceEquals(array, leased)) throw new Exception("Wrong or duplicate buffer return");
            Returns++;
            Array.Fill(array, (byte)0xdd);
            available = array;
            leased = null;
        }
    }
    sealed class FormattingProbe { public int Calls; public override string ToString() { Calls++; return "probe"; } }
}
