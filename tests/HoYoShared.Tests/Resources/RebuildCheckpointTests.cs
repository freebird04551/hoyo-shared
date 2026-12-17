using System.Net;
using HoYoShared.Core;
using ZstdSharp;

internal static class RebuildCheckpointTests
{
    static readonly byte[][] blocks = Enumerable.Range(0, 4).Select(i => { byte[] value = new byte[32768]; new Random(890 + i).NextBytes(value); return value; }).ToArray();
    static Entry Resource() => new()
    {
        Name = "resume.bin",
        Size = blocks.Sum(x => x.Length),
        Md5 = Hashes.Digest(blocks.SelectMany(x => x).ToArray()),
        Chunks = blocks.Select((x, i) => new Chunk { Id = "b" + i, Md5 = Hashes.Digest(x), Size = x.Length, Offset = (long)i * x.Length, CompressedSize = x.Length }).ToList(),
        Download = new() { UrlPrefix = "https://fixture.mihoyo.com" }
    };
    static Workspace At(string root) => TestFixtures.Workspace(root, "genshin", "cn");
    public static int Child(string root, bool removeRecord)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = At(root);
        using var reuse = new BlockReuse();
        var store = new RebuildStore(settings, reuse);
        using var session = store.Open(Resource(), Path.Combine(root, "target.bin"));
        session.Write(0, blocks[0], default).GetAwaiter().GetResult();
        session.Checkpoint();
        if (removeRecord)
            File.Delete(Path.ChangeExtension(session.DataPath, ".journal"));
        Json.Write(Path.Combine(root, "ready.json"), new { ready = true }, durable: true);
        Thread.Sleep(Timeout.Infinite);
        return 1;
    }
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "RebuildCheckpoint");
        var entry = Resource();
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
                File.WriteAllBytes(inserted, blocks.SelectMany(x => x).ToArray());
                insertedId = Native.Stat(inserted).Id;
            }, source: Source(fixture.Game));
            tests.Check(swapData ? "Reconstruction refuses a byte-identical replacement of the partial file"
                    : "Reconstruction preserves a destination created during final verification",
                await TestRun.FailsWithAsync(() => engine.RebuildStandalone(entry, destination, []), e => e is IOException)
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
            string identity = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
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
            using var source = Source(settings.Game);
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
        using (var source = Source(merged.Game))
        using (var hashes = new Hashes(merged.DataDir))
        using (var engine = new Engine(merged, _ => { }, source: source))
        {
            string first = Path.Combine(merged.Root, "first.bin"), second = Path.Combine(merged.Root, "second.bin");
            var shareable = entry with { Name = merged.Game.Client("cn").DataDirectory + "/StreamingAssets/shared.blk" };
            await engine.Resources.Reconstruct(shareable, first, [], [], [], hashes, default);
            bool rejected = await TestRun.FailsWithAsync(
                () => engine.Resources.Reconstruct(shareable with { Chunks = [shareable.Chunks[0] with { Offset = 1 }] }, second, [], [], [], hashes, default),
                error => error is InvalidDataException);
            tests.Check("An existing merged file cannot bypass validation of a later manifest", rejected && !File.Exists(second) && Hashes.Digest(first) == entry.Md5);
        }
        string cancelledTarget = Path.Combine(cancelled.Root, "target.bin");
        Directory.CreateDirectory(cancelled.Root);
        File.WriteAllText(cancelledTarget, "live original");
        using (var cancel = new CancellationTokenSource())
        using (var source = Source(cancelled.Game))
        using (var engine = new Engine(cancelled, text => { if (text.StartsWith("正在将重建文件写入磁盘")) cancel.Cancel(); }, cancel.Token, source))
        {
            bool stopped = await TestRun.FailsWithAsync(
                () => engine.RebuildStandalone(entry, cancelledTarget, []),
                error => error is OperationCanceledException);
            tests.Check("Cancelling before publication preserves the live file and a durable resume checkpoint", stopped && File.ReadAllText(cancelledTarget) == "live original"
                && Directory.EnumerateFiles(Path.Combine(cancelled.CacheDir, "rebuild"), "*.data").Count() == 1);
        }
        using (var source = Source(cancelled.Game))
        using (var engine = new Engine(cancelled, _ => { }, source: source))
        {
            await engine.RebuildStandalone(entry, cancelledTarget, []);
            tests.Check("A fully written cancelled file resumes without downloading or rewriting its blocks", source.Requests.Count == 0 && Hashes.Digest(cancelledTarget) == entry.Md5);
        }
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
                await TestRun.FailsWithAsync(async () => { using var ignored = await waiting; }, error => error is OperationCanceledException));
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
                await TestRun.FailsWithAsync(() => tooLarge.WaitAsync(TimeSpan.FromSeconds(2)), e => e is IOException)
                && !fits.IsCompleted && budget.Used == 6);
        }
        using (await fits.WaitAsync(TimeSpan.FromSeconds(2)))
            tests.Check("A smaller waiter can run after the old leases drain", budget.Used == 4);
        tests.Check("A request above the current limit fails without leaking a lease",
            await TestRun.FailsWithAsync(() => budget.Acquire(5, default).WaitAsync(TimeSpan.FromSeconds(2)),
                e => e is ArgumentOutOfRangeException) && budget.Used == 0);

        int active = 0, peak = 0;
        var scheduler = new IoScheduler(_ => ("fixture-disk", true));
        async Task<int> Work()
        {
            int current = Interlocked.Increment(ref active);
            peak = Math.Max(peak, current);
            try
            { await Task.Delay(5); return current; }
            finally { Interlocked.Decrement(ref active); }
        }
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => scheduler.Run(Path.Combine(root, i + ".bin"), Work, default)));
        tests.Check("Seek-heavy storage serializes disk operations across files", peak == 1 && active == 0);

        byte[] raw = Enumerable.Range(0, 64).SelectMany(_ => blocks.SelectMany(x => x)).ToArray();
        using var compressor = new Compressor();
        byte[] encoded = compressor.Wrap(raw).ToArray();
        foreach (bool knownLength in new[] { false, true })
        {
            using var source = new StreamingOfficial(protectedSettings.Game, new Handler(encoded, knownLength));
            var chunk = new Chunk { Id = "block", Size = raw.Length, Md5 = Hashes.Digest(raw), CompressedSize = encoded.Length, CompressedMd5 = Hashes.Digest(encoded) };
            var file = new Entry { Download = new() { Compression = 1, UrlPrefix = "https://fixture.mihoyo.com" } };
            async Task<byte[]> Download(Chunk requested)
            {
                using var output = new MemoryStream();
                await source.StreamChunk(file, requested, (_, bytes, token) => output.WriteAsync(bytes, token).AsTask(), new IoScheduler(), default);
                return output.ToArray();
            }
            tests.Check("Streaming decode checks raw and compressed bytes with " + (knownLength ? "known" : "unknown") + " response length", (await Download(chunk)).SequenceEqual(raw));
            var corrupt = chunk with { CompressedMd5 = new string('0', 32) };
            tests.Check("Streaming compressed-checksum failures never return decoded payloads",
                await TestRun.FailsWithAsync(() => Download(corrupt), error => error is InvalidDataException));
            tests.Check("Bounded chunk reads decode " + (knownLength ? "known" : "unknown") + " response lengths",
                (await source.DownloadChunk(file, chunk, default)).SequenceEqual(raw));
            tests.Check("Bounded chunk reads reject corrupt compressed checksums",
                await TestRun.FailsWithAsync(() => source.DownloadChunk(file, corrupt, default), error => error is InvalidDataException));
            tests.Check("Bounded reads reject extra bytes in uncompressed responses",
                await TestRun.FailsWithAsync(() => source.DownloadChunk(file with { Download = file.Download with { Compression = 0 } },
                    chunk with { Size = encoded.Length - 1, CompressedMd5 = "" }, default), e => e is InvalidDataException));
            tests.Check("Streaming decompression refuses output larger than the declared resource",
                await TestRun.FailsWithAsync(() => Download(chunk with { Size = 4 * 1024 * 1024 }), error => error is InvalidDataException));
        }
        foreach (bool removeRecord in new[] { false, true })
        {
            string crashRoot = Path.Combine(root, removeRecord ? "ProcessKillNoRecord" : "ProcessKill");
            Directory.CreateDirectory(crashRoot);
            CrashRecoveryTests.Interrupt("--rebuild-child", crashRoot, 15, removeRecord.ToString());
            var crashSettings = At(crashRoot);
            using (var source = Source(crashSettings.Game))
            using (var engine = new Engine(crashSettings, _ => { }, source: source))
            {
                string target = Path.Combine(crashRoot, "target.bin");
                await engine.RebuildStandalone(entry, target, []);
                tests.Check("A real process kill preserves durable blocks " + (removeRecord ? "without a bitmap record" : "with a bitmap record"), source.Requests.Count == 3 && !source.Requests.Any(url => url.EndsWith("/b0", StringComparison.Ordinal)) && Hashes.Digest(target) == entry.Md5);
            }
        }
        return tests.Passed;
    }
    static MultiGameOfficial Source(GameDefinition game) => new(game, [],
        blocks.Select((bytes, i) => (Id: "b" + i, bytes)).ToDictionary(x => x.Id, x => x.bytes));
    sealed class Handler(byte[] bytes, bool knownLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Fragments(bytes)) };
            if (knownLength)
                response.Content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(response);
        }
    }
    sealed class Fragments(byte[] bytes) : ReadOnlyStream
    {
        int position;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); int count = Math.Min(113, Math.Min(buffer.Length, bytes.Length - position)); bytes.AsMemory(position, count).CopyTo(buffer); position += count; return ValueTask.FromResult(count); }
        public override long Position => position;
    }
}
