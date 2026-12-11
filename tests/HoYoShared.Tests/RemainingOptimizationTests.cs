using System.Buffers;
using HoYoShared.Core;
using ZstdSharp;

internal static class RemainingOptimizationTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok) { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(temporaryRoot, "RemainingOptimizations"); Directory.CreateDirectory(root);
        var messages = new List<string>();
        var progress = new StageProgress(messages.Add);
        var probe = new FormattingProbe();
        progress.StartCount("核对", 10000, "项");
        progress.Report($"跳过 {probe}"); progress.Bytes($"跳过 {probe}", 1, 2);
        Test("Throttled progress skips interpolation and phase formatting", probe.Calls == 0);
        progress.Report($"强制 {probe}", true);
        Test("Forced progress still renders its complete message", probe.Calls == 1 && messages[^1].Contains("probe"));
        progress.StartCount("完成", 2, "项");
        progress.Advance($"first {probe}"); progress.Advance($"last {probe}");
        Test("Skipped progress formatting never skips item counts or the final message", probe.Calls == 2 && messages[^1].Contains("2/2 项") && messages[^1].Contains("100.0%") && messages[^1].Contains("last probe"));

        byte[] bytes = new byte[65536]; new Random(49).NextBytes(bytes.AsSpan(0, 1024));
        for (int i = 1024; i < bytes.Length; i += 1024) bytes.AsSpan(0, 1024).CopyTo(bytes.AsSpan(i, 1024));
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(bytes).ToArray();
        var chunk = new Chunk { Id = "compressed", Md5 = Hashes.Digest(bytes), Size = bytes.Length, CompressedSize = encoded.Length, CompressedMd5 = Hashes.Digest(encoded) };
        var cache = new ChunkCache(Path.Combine(root, "Cache"));
        string compressedPath = Paths.Safe(Path.Combine(root, "Cache"), "chunks/" + chunk.Md5 + ".zchunk");
        await cache.Store(chunk, bytes, encoded, new() { Compression = 1 }, default);
        Test("Smaller official compressed blocks stay compressed on disk", new FileInfo(compressedPath).Length == encoded.Length && encoded.Length < bytes.Length
            && !File.Exists(Path.ChangeExtension(compressedPath, ".chunk")));
        Test("Compressed cached blocks are decoded and checked against the raw checksum", (await cache.Read(chunk, default))!.SequenceEqual(bytes));
        var pool = new ReadBufferPool();
        var pooledCache = new ChunkCache(Path.Combine(root, "Cache")) { Buffers = pool };
        byte[] decoded = (await pooledCache.Read(chunk, default))!;
        Test("Compressed reads decode only the file bytes and return an independent checked result", decoded.SequenceEqual(bytes) && pool.Rents == 1 && pool.Returns == 1);
        Test("Later compressed reads reuse temporary buffers without changing earlier results", (await pooledCache.Read(chunk, default))!.SequenceEqual(bytes)
            && decoded.SequenceEqual(bytes) && pool.Rents == 2 && pool.Returns == 2 && pool.Allocations == 1);
        using (var cancelRead = new CancellationTokenSource())
        {
            bool stopped = false;
            string identity = Native.Stat(compressedPath).Fingerprint;
            try { await pooledCache.Read(chunk, cancelRead.Token, (read, _) => { if (read > 0) cancelRead.Cancel(); }); }
            catch (OperationCanceledException) { stopped = true; }
            Test("Cancelling a pooled read returns its buffer and preserves the cache", stopped && pool.Rents == pool.Returns && Native.Stat(compressedPath).Fingerprint == identity);
        }
        bool callbackFailed = false;
        try { await pooledCache.Read(chunk, default, (_, _) => throw new IOException("Injected progress failure")); }
        catch (IOException error) when (error.Message == "Injected progress failure") { callbackFailed = true; }
        Test("Read callback failures also return rented compression buffers", callbackFailed && pool.Rents == pool.Returns);
        File.WriteAllBytes(compressedPath, [1, 2, 3]);
        Test("Damaged compressed caches are rejected and their rented buffers returned", await pooledCache.Read(chunk, default) == null && pool.Rents == pool.Returns);
        File.WriteAllBytes(compressedPath, compressor.Wrap(bytes.Reverse().ToArray()).ToArray());
        Test("Decodable compressed blocks with the wrong raw checksum release their buffers", await pooledCache.Read(chunk, default) == null && pool.Rents == pool.Returns);
        await cache.Store(chunk, bytes, bytes, new(), default);
        Test("Valid raw cache blocks remain usable after a compressed cache is damaged", (await cache.Read(chunk, default))!.SequenceEqual(bytes));
        var tiny = new Chunk { Id = "tiny", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        await cache.Store(tiny, [1, 2, 3], compressor.Wrap(new byte[] { 1, 2, 3 }).ToArray(), new() { Compression = 1 }, default);
        Test("Compression without a size benefit retains the original raw cache representation", File.Exists(Paths.Safe(Path.Combine(root, "Cache"), "chunks/" + tiny.Md5 + ".chunk"))
            && (await cache.Read(tiny, default))!.SequenceEqual(new byte[] { 1, 2, 3 }));
        int rents = pool.Rents;
        Test("Raw cache reads return owned data without renting a compression buffer", (await pooledCache.Read(tiny, default))!.SequenceEqual(new byte[] { 1, 2, 3 }) && pool.Rents == rents);
        using (var cancel = new CancellationTokenSource())
        {
            bool stopped = false;
            try { await cache.Read(chunk, cancel.Token, (read, _) => { if (read > 0) cancel.Cancel(); }); } catch (OperationCanceledException) { stopped = true; }
            Test("Cancelling cached block reads leaves resumable cache files intact", stopped && File.Exists(Path.ChangeExtension(compressedPath, ".chunk")));
            string raw = Paths.Safe(Path.Combine(root, "Cache"), "chunks/" + tiny.Md5 + ".chunk");
            string identity = Native.Stat(raw).Fingerprint;
            stopped = false;
            try { await cache.Store(tiny, [1, 2, 3], [1, 2, 3], new(), cancel.Token); } catch (OperationCanceledException) { stopped = true; }
            Test("Cancelled cache publication preserves existing blocks and leaves no partial files", stopped && Native.Stat(raw).Fingerprint == identity
                && !Paths.Files(Path.Combine(root, "Cache")).Any(file => file.EndsWith(".part")));
        }

        var settings = Settings.Create(Path.Combine(root, "Maintenance"), "genshin", [new("cn", Path.Combine(root, "Maintenance", "CN"))]);
        var managed = new ChunkCache(settings.CacheDir);
        await managed.Store(chunk, bytes, encoded, new() { Compression = 1 }, default);
        await managed.Store(tiny, [1, 2, 3], [1, 2, 3], new(), default);
        string current = Paths.Safe(settings.CacheDir, "chunks/" + chunk.Md5 + ".zchunk");
        string unknown = Paths.Safe(settings.CacheDir, "chunks/notes.zchunk"); File.WriteAllText(unknown, "keep");
        CacheMaintenance.Run(settings, [new() { Entries = [new() { Chunks = [chunk] }] }], false, default, _ => { });
        Test("Automatic cleanup retains referenced compressed blocks and removes obsolete raw blocks", File.Exists(current) && !File.Exists(Paths.Safe(settings.CacheDir, "chunks/" + tiny.Md5 + ".chunk")));
        CacheMaintenance.Run(settings, [], true, default, _ => { });
        Test("Manual cache cleaning handles compressed blocks while preserving unknown names", !File.Exists(current) && File.ReadAllText(unknown) == "keep");

        byte[] localBytes = new byte[1024 * 1024]; new Random(95).NextBytes(localBytes);
        string localPath = Path.Combine(root, "source.bin"); File.WriteAllBytes(localPath, localBytes);
        var parts = Enumerable.Range(0, 256).Select(i => new Chunk { Id = "part" + i, Offset = i * 4096, Size = 4096, Md5 = Hashes.Digest(localBytes.AsSpan(i * 4096, 4096).ToArray()) }).ToList();
        var entry = new Entry { Chunks = parts };
        var index = parts.ToDictionary(x => (x.Md5, x.Size), x => new List<LocalChunk> { new(localPath, x.Offset) });
        var plans = LocalReadPlan.Create(entry, index);
        int calls = 0;
        using (var reader = new LocalChunkReader { ReadIssued = (_, _) => calls++ })
        {
            foreach (var part in parts)
                if (Hashes.Digest(await reader.Read(localPath, part.Offset, part.Size, default, plans[part])) != part.Md5) throw new Exception("Wrong coalesced bytes");
            Test("Adjacent planned blocks share bounded reads while every block keeps its own checksum", calls == 4 && plans.Count == parts.Count && plans.Values.All(x => x.Size <= LocalReadPlan.MaxBytes));
            reader.Clear();
            Test("Releasing local read windows allows the source to be reopened exclusively", CanOpenExclusively(localPath));
        }
        var gaps = parts.Take(3).ToDictionary(x => (x.Md5, x.Size), x => new List<LocalChunk> { new(localPath, x.Offset * 2) });
        Test("Non-adjacent source ranges are not merged or read ahead", LocalReadPlan.Create(new() { Chunks = parts.Take(3).ToList() }, gaps).Count == 0);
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
            bool stopped = false;
            try { await first; } catch (OperationCanceledException) { stopped = true; }
            Test("Cancelling one block keeps a shared adjacent read alive for its other consumer", stopped
                && (await second).SequenceEqual(localBytes[4096..8192]) && reads == 1);
        }
        string shortPath = Path.Combine(root, "short.bin"); File.WriteAllBytes(shortPath, localBytes[..6000]);
        using (var reader = new LocalChunkReader())
        {
            var plan = new LocalReadPlan(shortPath, 0, 12288);
            byte[] first = await reader.Read(shortPath, 0, 4096, default, plan);
            bool rejected = false;
            try { await reader.Read(shortPath, 8192, 4096, default, plan); } catch (EndOfStreamException) { rejected = true; }
            Test("A truncated batch still provides valid prefix blocks and rejects missing ranges", first.SequenceEqual(localBytes[..4096]) && rejected);
        }

        var resume = Settings.Create(Path.Combine(root, "Resume"), "genshin", [new("cn", Path.Combine(root, "Resume", "CN"))]);
        var resource = new Entry { Name = "resumed.bin", Size = bytes.Length, Md5 = chunk.Md5, Chunks = [chunk], Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
        string output = Path.Combine(resume.Root, "output.bin"); Directory.CreateDirectory(resume.Root); File.WriteAllText(output, "original");
        using (var cancel = new CancellationTokenSource())
        using (var source = new CompressedSource(resume.Game, encoded))
        using (var engine = new Engine(resume, message => { if (message.Contains("正在将重建文件写入磁盘")) cancel.Cancel(); }, cancel.Token, source))
        {
            bool stopped = false;
            try { await engine.Reconstruct(resource, output, [], []); } catch (OperationCanceledException) { stopped = true; }
            Test("Cancellation keeps the original target and the smaller reusable compressed cache", stopped && File.ReadAllText(output) == "original"
                && File.Exists(Paths.Safe(resume.CacheDir, "chunks/" + chunk.Md5 + ".zchunk")) && !File.Exists(output + ".hoyo-part"));
        }
        using (var source = new CompressedSource(resume.Game, encoded))
        using (var engine = new Engine(resume, _ => { }, source: source))
        {
            await engine.Reconstruct(resource, output, [], []);
            Test("Cancelled reconstruction resumes from compressed blocks without another download", source.Requests == 0 && Hashes.Digest(output) == resource.Md5);
        }
        string damaged = Path.Combine(root, "damaged-source.bin");
        byte[] damagedBytes = localBytes.ToArray(); damagedBytes[0] ^= 1; File.WriteAllBytes(damaged, damagedBytes);
        var fallback = parts.Take(2).ToDictionary(x => (x.Md5, x.Size), x => new List<LocalChunk> { new(damaged, x.Offset), new(localPath, x.Offset) });
        var rebuilt = new Entry { Name = "fallback.bin", Size = 8192, Md5 = Hashes.Digest(localBytes[..8192]), Chunks = parts.Take(2).ToList() };
        using (var source = new CompressedSource(resume.Game, encoded))
        using (var engine = new Engine(resume, _ => { }, source: source))
        {
            string target = Path.Combine(root, "fallback.bin");
            await engine.Reconstruct(rebuilt, target, fallback, []);
            Test("A corrupt member of a batched read falls back independently without discarding valid members", source.Requests == 0 && Hashes.Digest(target) == rebuilt.Md5);
        }
        return passed;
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
    sealed class CompressedSource(GameDefinition game, byte[] bytes) : Official(game)
    {
        public int Requests;
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) { Requests++; return Task.FromResult(bytes); }
    }
}
