using HoYoShared.Core;

internal static class ReconstructionTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(temporaryRoot, "Reconstruction");
        var game = GameCatalog.Get("genshin");
        Settings SettingsAt(string name)
        {
            var settings = Settings.Create(Path.Combine(root, name), game.Id, [new("cn", Path.Combine(root, name, "CN"))]);
            Directory.CreateDirectory(settings.ClientDirectory("cn"));
            File.WriteAllText(Path.Combine(settings.ClientDirectory("cn"), "config.ini"), "[General]\ngame_version=0.0.0\n");
            File.WriteAllText(Path.Combine(settings.ClientDirectory("cn"), "keep.txt"), "original runtime data");
            return settings;
        }

        var parallel = SettingsAt("Parallel");
        using (var source = new Source(game, 12, Mode.Parallel))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var engine = new Engine(parallel, _ => { }, timeout.Token, source) { IdleCheck = () => { } })
        {
            engine.Update().GetAwaiter().GetResult();
            Test("Reconstruction overlaps two files while keeping at most eight chunk requests active", () => source.PeakFiles == 2 && source.PeakRequests is > 1 and <= 8);
            Test("Concurrent reconstruction completes every file with the declared whole-file checksum", () => source.Manifest.Entries.All(entry => Hashes.Digest(Paths.Safe(parallel.ClientDirectory("cn"), entry.Name)) == entry.Md5));
            var cached = Json.Read<Dictionary<string, string>>(Path.Combine(parallel.DataDir, "hashes.json"))!;
            Test("Concurrent reconstruction preserves every completed fingerprint in the common hash cache", () => source.Manifest.Entries.All(entry => cached.ContainsKey(Native.Stat(Paths.Safe(parallel.ClientDirectory("cn"), entry.Name)).Fingerprint)));
        }

        foreach (var mode in new[] { Mode.Failure, Mode.Corrupt })
        {
            var settings = SettingsAt(mode.ToString());
            string runtime = Path.Combine(settings.ClientDirectory("cn"), "keep.txt"), identity = Native.Stat(runtime).Id;
            using var source = new Source(game, 4, mode);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            bool rejected = false;
            using (var engine = new Engine(settings, _ => { }, timeout.Token, source) { IdleCheck = () => { } })
                try { engine.Update().GetAwaiter().GetResult(); }
                catch (InvalidDataException error) { rejected = mode == Mode.Failure ? error.Message == "fixture read failed" : error.Message.Contains("资源块校验失败"); }
            Test(mode + " preserves the first error while cancelling and draining sibling chunk reads", () => rejected && source.ActiveRequests == 0 && source.Cancelled > 0 && !timeout.IsCancellationRequested);
            Test(mode + " leaves the live client intact and removes every partial reconstructed output", () => Paths.Version(settings.ClientDirectory("cn")) == "0.0.0"
                && Native.Stat(runtime).Id == identity && File.ReadAllText(runtime) == "original runtime data"
                && !Paths.Files(new WorkspaceLayout(settings).Stage("cn")).Any(path => path.EndsWith(".hoyo-part")));
            source.CurrentMode = Mode.Normal;
            using (var engine = new Engine(settings, _ => { }, source: source) { IdleCheck = () => { } }) engine.Update().GetAwaiter().GetResult();
            Test(mode + " can resume after cancellation without publishing corrupt resource data", () => !File.Exists(new WorkspaceLayout(settings).TransactionFile)
                && source.Manifest.Entries.All(entry => Hashes.Digest(Paths.Safe(settings.ClientDirectory("cn"), entry.Name)) == entry.Md5));
        }

        var rolling = SettingsAt("Rolling");
        using (var source = new Source(game, 1, Mode.Rolling, 9))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var engine = new Engine(rolling, _ => { }, timeout.Token, source))
        {
            string target = Path.Combine(rolling.Root, "rolling.bin");
            engine.Reconstruct(source.Manifest.Entries[0], target, [], []).GetAwaiter().GetResult();
            Test("The rolling reader starts later chunks before a slow earlier batch finishes", () => source.RollingReadObserved && Hashes.Digest(target) == source.Manifest.Entries[0].Md5);
        }

        string data = Path.Combine(root, "ConcurrentCache");
        var files = Enumerable.Range(0, 128).Select(index => Path.Combine(root, "hash-" + index)).ToArray();
        var fileEntry = new Entry { Name = "hash.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        foreach (string file in files) File.WriteAllBytes(file, [1, 2, 3]);
        using (var hashes = new Hashes(data))
        {
            Task.WhenAll(files.Select(file => Task.Run(() => { if (!hashes.Matches(file, fileEntry)) throw new Exception("Concurrent verification failed"); }))).GetAwaiter().GetResult();
            hashes.Save();
            Test("Concurrent cache checkpoints retain all verified files", () => Json.Read<Dictionary<string, string>>(Path.Combine(data, "hashes.json"))!.Count == files.Length);
        }
        using (var cancellation = new CancellationTokenSource())
        using (var hashes = new Hashes(Path.Combine(root, "CancelledCache"), progress: (_, bytes) => { if (bytes > 0) cancellation.Cancel(); }))
        {
            bool stopped = false;
            try { hashes.Matches(files[0], fileEntry, true, cancellation.Token); }
            catch (OperationCanceledException) { stopped = true; }
            hashes.Save();
            Test("A cancelled reconstruction token interrupts hashing independently of the workspace token", () => stopped && !File.Exists(Path.Combine(root, "CancelledCache", "hashes.json")));
        }
        return passed;
    }

    enum Mode { Normal, Parallel, Failure, Corrupt, Rolling }
    sealed class Source : Official
    {
        readonly Dictionary<string, (int File, int Chunk, byte[] Bytes)> chunks = [];
        readonly Dictionary<int, int> activeFiles = [];
        readonly object gate = new();
        readonly TaskCompletionSource twoFiles = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource ninthChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Manifest Manifest { get; }
        public Mode CurrentMode { get; set; }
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
                var parts = new List<Chunk>();
                using var content = new MemoryStream();
                for (int chunk = 0; chunk < count; chunk++)
                {
                    byte[] bytes = new byte[8192];
                    new Random(1024 + file * 100 + chunk).NextBytes(bytes);
                    string id = "file" + file + "-chunk" + chunk;
                    chunks[id] = (file, chunk, bytes);
                    parts.Add(new() { Id = id, Md5 = Hashes.Digest(bytes), Offset = content.Length, Size = bytes.Length, CompressedSize = bytes.Length });
                    content.Write(bytes);
                }
                entries.Add(new() { Name = game.Client("cn").DataDirectory + "/StreamingAssets/" + file + ".blk", Size = content.Length,
                    Md5 = Hashes.Digest(content.ToArray()), Chunks = parts, Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } });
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
