internal static class ReconstructionTests
{
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.PathFor("Reconstruction");
        var game = GameCatalog.Get("genshin");
        Workspace SettingsAt(string name)
        {
            var settings = TestFixtures.Workspace(Path.Combine(root, name), game.Id, "cn");
            TestFixtures.InitializeClients(settings, "0.0.0");
            File.WriteAllText(Path.Combine(settings.ClientDirectory("cn"), "keep.txt"), "original runtime data");
            return settings;
        }

        var parallel = SettingsAt("Parallel");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var source = new Source(game, 12, Mode.Parallel);
            using var engine = TestFixtures.CreateIdleEngine(parallel, source, token: timeout.Token);
            await engine.Update();
            tests.Check("Reconstruction overlaps files within adaptive file and network bounds", source.PeakFiles is >= 2 and <= 4 && source.PeakRequests is > 1 and <= 16);
            tests.Check("Concurrent reconstruction completes every file with the declared whole-file checksum", source.Manifest.Entries.All(entry => Hashes.Digest(Paths.Safe(parallel.ClientDirectory("cn"), entry.Name)) == entry.Md5));
            var cached = TestDatabase.PhysicalHashes(parallel.Layout.VerificationDatabase);
            tests.Check("Concurrent reconstruction preserves every completed fingerprint in the common hash cache", source.Manifest.Entries.All(entry => cached.ContainsKey(Native.Stat(Paths.Safe(parallel.ClientDirectory("cn"), entry.Name)).Fingerprint)));
        }

        var tight = new Source(game, 6, Mode.Parallel);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var engine = TestFixtures.CreateIdleEngine(SettingsAt("Tight"), tight, token: timeout.Token))
        {
            engine.Context.AvailableSpace = () => Preflight.Reserve + (2 << 20);
            await engine.Update();
            tests.Check("Tight disk headroom limits in-flight files without serializing downloads", tight.PeakFiles == 2);
        }

        var recovering = new Source(game, 2, Mode.Parallel, count: 2);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var engine = TestFixtures.CreateIdleEngine(SettingsAt("RecoverSpace"), recovering, token: timeout.Token))
        {
            // The first file waits for the second. No writer can finish to wake the scheduler.
            int probes = 0;
            engine.Context.AvailableSpace = () => recovering.ActiveRequests > 0 && ++probes > 1
                ? long.MaxValue : Preflight.Reserve + (128 << 10);
            await engine.Update();
            tests.Check("Returned space admits another writer before a stalled transfer completes", probes > 1 && recovering.PeakFiles == 2);
        }

        foreach (var mode in new[] { Mode.Failure, Mode.Corrupt })
        {
            var settings = SettingsAt(mode.ToString());
            string runtime = Path.Combine(settings.ClientDirectory("cn"), "keep.txt"), identity = Native.Stat(runtime).Id;
            var source = new Source(game, 4, mode);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            bool rejected;
            using (var engine = TestFixtures.CreateIdleEngine(settings, source, token: timeout.Token))
                rejected = await TestRun.FailsWithAsync(engine.Update, error => error is InvalidDataException && error.Data["ResourceFile"] is string name && name.EndsWith("/0.blk") &&
                    (mode == Mode.Failure ? error.Message == "fixture read failed" : error.Message.Contains("资源块校验失败")));
            tests.Check(mode + " preserves the first error while cancelling and draining sibling chunk reads", rejected && source.ActiveRequests == 0 && source.Cancelled > 0 && !timeout.IsCancellationRequested);
            tests.Check(mode + " leaves the live client intact and removes every partial reconstructed output", Paths.Version(settings.ClientDirectory("cn")) == "0.0.0"
                && Native.Stat(runtime).Id == identity && File.ReadAllText(runtime) == "original runtime data"
                && !Paths.Files(settings.ClientDirectory("cn")).Any(path => path.EndsWith(".hoyo-part")));
            using (var engine = TestFixtures.CreateIdleEngine(settings, new Source(game, 4, Mode.Normal))) await engine.Update();
            tests.Check(mode + " can resume after cancellation without publishing corrupt resource data", !File.Exists(settings.Layout.TransactionFile)
                && source.Manifest.Entries.All(entry => Hashes.Digest(Paths.Safe(settings.ClientDirectory("cn"), entry.Name)) == entry.Md5));
        }

        var rolling = SettingsAt("Rolling");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var source = new Source(game, 1, Mode.Rolling, 9);
            using var engine = new Engine(rolling, _ => { }, timeout.Token, source);
            string target = Path.Combine(rolling.Root, "rolling.bin");
            await engine.RebuildStandalone(source.Manifest.Entries[0], target, []);
            tests.Check("The rolling reader starts later chunks before a slow earlier batch finishes", source.RollingReadObserved && Hashes.Digest(target) == source.Manifest.Entries[0].Md5);
        }

        string data = Path.Combine(root, "ConcurrentCache");
        var files = Enumerable.Range(0, 128).Select(index => Path.Combine(root, "hash-" + index)).ToArray();
        var fileEntry = new Entry { Name = "hash.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        foreach (string file in files) File.WriteAllBytes(file, [1, 2, 3]);
        using (var hashes = new Hashes(data))
        {
            await Task.WhenAll(files.Select(file => Task.Run(() => TestRun.Assert(hashes.Matches(file, fileEntry)))));
            hashes.Save();
            tests.Check("Concurrent cache checkpoints retain all verified files", TestDatabase.PhysicalHashes(Path.Combine(data, "verification.db")).Count == files.Length);
        }
        using (var cancellation = new CancellationTokenSource())
        using (var hashes = new Hashes(Path.Combine(root, "CancelledCache"), progress: (_, bytes) => { if (bytes > 0) cancellation.Cancel(); }))
        {
            bool stopped = TestRun.FailsWith<OperationCanceledException>(
                () => hashes.Matches(files[0], fileEntry, true, cancellation.Token));
            hashes.Save();
            tests.Check("A cancelled reconstruction token interrupts hashing independently of the workspace token", stopped && !File.Exists(Path.Combine(root, "CancelledCache", "verification.db")));
        }
    }

    enum Mode { Normal, Parallel, Failure, Corrupt, Rolling }
    sealed class Source : Official
    {
        readonly Dictionary<string, (int File, int Chunk, byte[] Bytes)> chunks = [];
        readonly Dictionary<int, int> activeFiles = [];
        readonly object gate = new();
        readonly TaskCompletionSource twoFiles = TestRun.Signal(), ninthChunk = TestRun.Signal();
        public Manifest Manifest { get; }
        readonly Mode CurrentMode;
        public int ActiveRequests { get; private set; }
        public int PeakRequests { get; private set; }
        public int PeakFiles { get; private set; }
        public int Cancelled { get; private set; }
        public bool RollingReadObserved { get; private set; }
        public Source(GameDefinition game, int files, Mode mode, int count = 8) : base(game)
        {
            CurrentMode = mode;
            var entries = new List<Entry>();
            for (int file = 0; file < files; file++)
            {
                string name = files > 1 && file == files - 1 ? game.Client("cn").Executable
                    : game.Client("cn").DataDirectory + "/StreamingAssets/" + file + ".blk";
                var blocks = Enumerable.Range(0, count).Select(i => FixtureBytes.Seeded(1024 + file * 100 + i, 8192)).ToArray();
                var entry = TestFixtures.ChunkedEntry(name, blocks, $"file{file}-chunk");
                foreach (var (i, block) in blocks.Index()) chunks[entry.Chunks[i].Id] = (file, i, block);
                entries.Add(entry);
            }
            Manifest = new() { Version = "1.0.0", Entries = entries };
        }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(Manifest);
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            var chunk = chunks[url.Split('/').Last()];
            lock (gate)
            {
                ActiveRequests++;
                activeFiles[chunk.File] = activeFiles.GetValueOrDefault(chunk.File) + 1;
                PeakRequests = Math.Max(PeakRequests, ActiveRequests);
                PeakFiles = Math.Max(PeakFiles, activeFiles.Count);
                if (activeFiles.Count == 2) twoFiles.TrySetResult();
            }
            try
            {
                if (CurrentMode is Mode.Parallel or Mode.Failure or Mode.Corrupt) await twoFiles.Task.WaitAsync(token);
                if (CurrentMode is Mode.Failure or Mode.Corrupt)
                {
                    if (chunk.File == 0 && chunk.Chunk == 0)
                    {
                        if (CurrentMode == Mode.Failure) throw new InvalidDataException("fixture read failed");
                        return new byte[chunk.Bytes.Length];
                    }
                    await Task.Delay(Timeout.Infinite, token);
                }
                if (CurrentMode == Mode.Rolling)
                {
                    if (chunk.Chunk == 7) await ninthChunk.Task.WaitAsync(token);
                    if (chunk.Chunk == 8) { RollingReadObserved = true; ninthChunk.TrySetResult(); }
                }
                await Task.Delay(5, token);
                return chunk.Bytes;
            }
            catch (OperationCanceledException) { lock (gate) Cancelled++; throw; }
            finally
            {
                lock (gate)
                {
                    ActiveRequests--;
                    if (--activeFiles[chunk.File] == 0) activeFiles.Remove(chunk.File);
                }
            }
        }
    }
}
