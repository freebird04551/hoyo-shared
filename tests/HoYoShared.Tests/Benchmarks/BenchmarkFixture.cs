internal sealed class BenchmarkFixture(string root, string name, bool stress)
{
    const int MiB = 1 << 20;
    int sample;
    Workspace workspace = null!;
    Dataset data = null!;
    Dataset? initial;
    Source source = null!;
    readonly string folder = Path.Combine(root, "fixture");
    readonly int clients = name switch { "three" => 3, "six" or "six-large" => 6, _ => 2 };
    string Game => clients > 2 ? "honkai3" : "genshin";
    int DelayMs => name switch { "reorder" => 1, "gap" => 20, _ => 0 };
    bool Fresh => clients > 2 || name is "install" or "adopt" or "resume" or "cancel" or "stall" || DelayMs > 0 || name.StartsWith("ram");
    bool Changed => name is "delta-linked" or "delta1" or "delta10" or "patch" or "deltaLarge" or "runtime" or "mixed";
    public bool Soak => name == "soak";
    static bool CheckOnly(string scenario) => scenario is "check" or "verify" or "verify-linked" or "fallback" or "soak";
    static bool LocalOnly(string scenario) => CheckOnly(scenario) || scenario is "unchanged" or "large" or "broken" or "independent" or "private";
    readonly List<(string Original, string Alias)> split = [];
    string? replacementId;
    string PrivatePath(string id) => Path.Combine(workspace.ClientDirectory(id), workspace.Game.Client(id).Executable);
    long? available;
    int outstanding;
    InterruptedDownload? partial;
    public void Initialize()
    {
        if (name is "kill" or "partial") return;
        if (DelayMs > 0) available = 8192L * MiB;
        if (name.StartsWith("ram")) available = (long)int.Parse(name[3..]) * MiB;
        workspace = Workspace.Create(folder, Game, GameCatalog.Get(Game).Clients.Take(clients)
            .Select(c => new ClientPath(c.Id, Path.Combine(folder, c.Id))));
        int files = name switch
        {
            "unchanged" => 5000, _ when CheckOnly(name) => 5000, "catalog" => 100000,
            "large" => 25000, "deltaLarge" => 10000, "broken" or "independent" or "private" => 1000,
            "install" or "six-large" => 64, "adopt" => 16, "patch" => 1, "delta-linked" or "delta1" or "delta10" => 100, _ => 8
        };
        data = new Dataset(workspace, files, name, false);
        if (name == "catalog" || Fresh) return;
        if (LocalOnly(name) || name == "deltaLarge") SeedClients();
        if (Changed) initial = new Dataset(workspace, files, name, true);
        Prepare();
        Execute().GetAwaiter().GetResult();
        if (name == "runtime")
        {
            string dir = Directory.CreateDirectory(Path.Combine(workspace.ClientDirectory("cn"), "UserData")).FullName;
            for (int i = 0; i < 10000; i++) File.WriteAllText(Path.Combine(dir, i + ".txt"), "settings");
        }
        if (name is "broken" or "independent")
        {
            var random = new Random(1500);
            foreach (int i in Enumerable.Range(0, files).OrderBy(_ => random.Next()).Take(name == "broken" ? files / 100 : 1))
            {
                string PathAt(string id) => Paths.Safe(workspace.ClientDirectory(id), data.Manifests[id].Entries[i].Name);
                split.Add((PathAt("cn"), PathAt("global")));
            }
        }
    }

    void SeedClients()
    {
        TestFixtures.InitializeClients(workspace, name == "adopt" ? "0.9.0" : "1.0.0");
        foreach (var client in workspace.ClientsInOrder)
        {
            var manifest = data.Manifests[client.Info.Id];
            foreach (var (i, file) in manifest.Entries.Index())
            {
                string path = Path.Combine(client.Directory, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (name == "verify-linked" && client.Info.Id != "cn" && file.Name != client.Info.Executable)
                {
                    Native.Link(Path.Combine(workspace.ClientDirectory("cn"), data.Manifests["cn"].Entries[i].Name), path);
                    continue;
                }
                using var stream = File.Create(path);
                foreach (var chunk in file.Chunks)
                {
                    var (seed, size) = data.Payloads[chunk.Md5];
                    stream.Write(FixtureBytes.Seeded(seed, size));
                }
            }
            if (name != "adopt") Json.Write(workspace.Layout.Manifest(client.Info.Id), manifest);
        }
    }

    public void Prepare()
    {
        if ((Fresh || name is "kill" or "partial") && Directory.Exists(folder)) Paths.DeleteTree(folder, root);
        if (name == "partial")
        {
            Directory.CreateDirectory(folder);
            CrashRecoveryTests.Interrupt("--partial-child", folder, 25);
            partial = new(folder);
            workspace = partial.Settings;
            return;
        }
        if (name == "kill")
        {
            workspace = CrashRecoveryTests.Prepare(folder, Game);
            CrashRecoveryTests.Interrupt(workspace, "file-verified");
            return;
        }
        foreach (var client in workspace.Clients) Directory.CreateDirectory(client.Directory);
        if (name == "catalog") return;
        if (name == "adopt") SeedClients();
        if (name == "resume" && !TestFixtures.CancelAfterPreparation(workspace, new Source(workspace.Game, data)).GetAwaiter().GetResult())
            throw new InvalidDataException("Expected interrupted preparation");
        if (name == "private")
        {
            string path = PrivatePath("global");
            if (File.Exists(path))
            {
                string old = Native.Stat(path).Id;
                File.Copy(path, path + ".replacement");
                File.Move(path + ".replacement", path, true);
                replacementId = Native.Stat(path).Id;
                if (replacementId == old) throw new IOException("Expected a fresh executable identity.");
            }
        }
        foreach (var (original, alias) in split)
        {
            Native.DeleteName(alias);
            File.Copy(original, alias);
            if (Native.Stat(original).Id == Native.Stat(alias).Id) throw new IOException("Failed to detach alias.");
        }
        source = new Source(workspace.Game, initial != null && sample++ % 2 == 1 ? initial : data, stress) { Delay = DelayMs };
    }

    public async Task Execute()
    {
        if (partial != null) { await partial.Run(); outstanding = partial.Outstanding; return; }
        if (name == "kill")
        {
            if (!await CrashRecoveryTests.Resume(workspace)) throw new IOException("Resume failed.");
            return;
        }
        if (name == "catalog")
        {
            var catalog = new ManifestCatalog(workspace, data.Manifests);
            var lookup = catalog.ByName("cn");
            if (catalog.Signatures(catalog["cn"]).Count != lookup.Count) throw new InvalidDataException();
            return;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var engine = TestFixtures.CreateIdleEngine(workspace, source, token: cancellation.Token);
        engine.Context.Journal = new Journal(name is "delta-linked" or "check" or "verify" or "verify-linked" or "unchanged" or "large" or "soak");
        var io = engine.Resources.Scheduler;
        if (available.HasValue) io.Policy = new MemoryPolicy(() => available.Value);
        if (CheckOnly(name))
        {
            var result = await engine.CheckAsync(full: name is "verify" or "verify-linked");
            if (result.Clients.Any(c => c.VerifiedFiles != 5001 || c.FailedFiles.Count > 0)) throw new InvalidDataException();
        }
        else if (name is "stall" or "cancel")
        {
            source.Interrupt = cancellation;
            source.Stall = name == "stall";
            try { await engine.Update(); throw new InvalidDataException("Cancellation was ignored"); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        else
        {
            var result = await engine.Update();
            if (result.SharedFiles == 0 || File.Exists(workspace.Layout.TransactionFile)) throw new InvalidDataException("Expected a committed shared installation");
        }
        outstanding = io.ReservedBytes;
        if (outstanding != 0)
            throw new InvalidOperationException("Payload lease leak");
    }

    public void Validate(Dictionary<string, double> row)
    {
        if (partial != null)
        {
            partial.Validate();
            if (partial.Requests != 1 || partial.Received != InterruptedDownload.Size - InterruptedDownload.Prefix)
                throw new InvalidDataException($"Unexpected resumed transfer: {partial.Requests} requests, {partial.Received} bytes");
        }
        else if (name == "kill")
        {
            if (workspace.Clients.Any(c => Paths.Version(c.Directory) != "2.0.0")) throw new InvalidDataException("Incomplete repair");
        }
        else
        {
            if (clients == 6)
            {
                if (source.Requests != data.Payloads.Count || source.Bytes != data.Payloads.Values.Sum(p => (long)p.Size)
                    || workspace.Clients.Any(c => Native.Stat(PrivatePath(c.Id)).Links != 1))
                    throw new InvalidDataException($"Unexpected six-client demand or private link: {source.Requests} requests, {source.Bytes} bytes");
                foreach (var group in data.Manifests.SelectMany(m => m.Value.Entries.SkipLast(1)
                    .Select(e => (e.Md5, File: Native.Stat(Paths.Safe(workspace.ClientDirectory(m.Key), e.Name))))).GroupBy(x => x.Md5))
                    if (group.Count() != 6 || group.Any(x => x.File.Id != group.First().File.Id || x.File.Links != 7))
                        throw new IOException("Six clients and the pool must share one resource.");
                using var engine = TestFixtures.CreateIdleEngine(workspace);
                row["allocatedDiskBytes"] = engine.Usage().AllocatedBytes;
            }
            if (name == "patch" && Directory.Exists(Path.Combine(workspace.Root, "Backups"))) throw new InvalidDataException("Unexpected backup");
            foreach (var (original, alias) in split)
                if (Native.Stat(original).Id != Native.Stat(alias).Id) throw new IOException("Alias not repaired.");
            if (name == "private")
            {
                var info = Native.Stat(PrivatePath("global"));
                if (info.Id != replacementId || info.Links != 1 || info.Id == Native.Stat(PrivatePath("cn")).Id)
                    throw new IOException("A private executable was linked or replaced.");
                row["privateReplaced"] = 1;
            }
            if (name == "runtime" && Directory.GetFiles(Path.Combine(workspace.ClientDirectory("cn"), "UserData")).Length != 10000)
                throw new IOException("Runtime data missing.");
            if (name == "mixed" && (source.Requests != 16 || row["rebuildBytes"] == 0)) throw new IOException("Unexpected mixed reuse.");
            if (name == "delta-linked" && (source.Requests != 1 || source.Bytes != 16384 || row["provenGroups"] < 99)) throw new IOException("Unexpected linked delta demand.");
            if (name == "deltaLarge" && source.Requests != 100) throw new IOException("Unexpected delta demand.");
            if (name == "install" && (source.Requests != 257 || source.Bytes != 1024 * MiB + 256))
                throw new InvalidDataException("Unexpected install demand.");
            if (name == "verify-linked" && (row["skipped"] != 0 || row["hashBytes"] < 5002 * 256 ||
                row["hashBytes"] + row["aliasBytes"] != 10002 * 256))
                throw new InvalidDataException("Full verification did not cover all physical files and client names.");
            if (name == "verify" && (row["skipped"] != 0 || row["hashBytes"] != 10002 * 256))
                throw new InvalidDataException("Full verification did not hash every client file.");
            if ((LocalOnly(name) || name is "adopt" or "resume") && source.Requests != 0) throw new InvalidDataException("Unexpected transfer");
            if (name is "adopt" or "resume" && (!row.ContainsKey("planMs") || row["rebuildBytes"] != 0))
                throw new InvalidDataException("Expected local adoption without reconstruction.");
            if (available.HasValue && row["payloadPeak"] > new MemoryPolicy(() => available.Value).PayloadBytes) throw new InvalidOperationException("Budget exceeded");
        }
        if (DelayMs > 0)
        {
            var device = Native.StorageDevice(Native.VolumeRoot(workspace.Layout.Rebuild));
            row["seekPenalty"] = device.Seeks switch { true => 1, false => 0, null => -1 };
            if (source.Requests != 513 || source.Bytes != 8 * MiB + 256) throw new InvalidDataException("Unexpected block demand");
        }
        row["outstandingAtReturn"] = outstanding;
        row["requests"] = partial?.Requests ?? source?.Requests ?? 0;
        row["downloadBytes"] = partial?.Received ?? source?.Bytes ?? 0;
        row["metadata"] = source?.MetadataCalls ?? 0;
        var db = new FileInfo(Path.Combine(workspace.DataDir, WorkspaceLayout.ResourceIndex));
        row["indexBytes"] = db.Exists ? db.Length : 0;
    }

    // Closed fixtures have no external writers. Never certify a changing dataset.
    sealed class Journal(bool enabled) : IChangeJournal
    {
        public JournalPoint? Capture(string _) => enabled ? new(1, 0, 10) : null;
        public bool Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token, Func<FileChange, bool> visit) => true;
    }

    sealed class Dataset
    {
        public readonly Dictionary<string, Manifest> Manifests = [];
        public readonly Dictionary<string, (int Seed, int Size)> Payloads = [];
        public Dataset(Workspace workspace, int count, string name, bool alternate)
        {
            Entry Make(string path, int first, int parts, int size, int changedChunks = 0)
            {
                using var hash = parts == 1 ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                var chunks = new List<Chunk>(parts);
                for (int j = 0; j < parts; j++)
                {
                    int seed = first + j;
                    if (alternate && j < changedChunks) seed += 20_000_000;
                    byte[] bytes = FixtureBytes.Seeded(seed, size);
                    string digest = Hashes.Digest(bytes);
                    Payloads[digest] = (seed, size);
                    hash?.AppendData(bytes);
                    chunks.Add(new() { Id = digest, Md5 = digest, Offset = (long)j * size, Size = size, CompressedSize = size });
                }
                return new() { Name = path, Size = (long)size * parts, Chunks = chunks,
                    Md5 = hash == null ? chunks[0].Md5 : Hashes.Finish(hash),
                    Download = new() { UrlPrefix = "https://fixture.invalid" } };
            }
            (int parts, int size) = name switch
            {
                "install" or "mixed" => (4, 4 * MiB), "adopt" => (2, 4 * MiB), "patch" => (64, 4 * MiB),
                "reorder" or "gap" => (64, 16384),
                "delta-linked" or "delta1" or "delta10" or "resume" => (4, 16384), "catalog" => (1, 16),
                "deltaLarge" => (4, 256),
                _ when LocalOnly(name) => (1, 256), _ => (8, MiB / 2)
            };
            int changedFiles = name switch { "delta10" => 10, "deltaLarge" => 100, "mixed" => count, _ => 1 };
            int changedChunks = name == "mixed" ? 2 : 1;
            var files = Enumerable.Range(0, count).Select(i => Make($"/StreamingAssets/{i}.blk", i * 100, parts,
                name == "mixed" && i % 2 == 0 ? 16384 : size, i < changedFiles ? changedChunks : 0)).ToArray();
            foreach (var (client, _) in workspace.ClientsInOrder)
            {
                var entries = files.Select(e => e with { Name = client.DataDirectory + e.Name }).ToList();
                entries.Add(Make(client.Executable, 15_000_000, 1, 256));
                Manifests[client.Id] = new() { Version = alternate ? "2.0.0" : "1.0.0", Entries = entries };
            }
        }
    }

    sealed class GeneratedStream(int seed, int remaining) : ReadOnlyStream
    {
        readonly Random random = new(seed);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(buffer.Length, remaining);
            random.NextBytes(buffer.Span[..count]);
            remaining -= count;
            return ValueTask.FromResult(count);
        }
    }

    sealed class Source(GameDefinition game, Dataset dataset, bool stress = false) : Official(game)
    {
        public long Requests, Bytes, MetadataCalls;
        public CancellationTokenSource? Interrupt;
        public bool Stall;
        public int Delay { get; init; }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken ct)
        {
            Interlocked.Increment(ref MetadataCalls);
            return Task.FromResult(dataset.Manifests[region]);
        }
        async ValueTask<(int Seed, int Size)> Request(string id, CancellationToken token)
        {
            long request = Interlocked.Increment(ref Requests);
            if (Interrupt != null && request >= 3)
            {
                Interrupt.CancelAfter(Stall ? 100 : 0);
                await Task.Delay(Timeout.Infinite, token);
            }
            var (seed, size) = dataset.Payloads[id];
            Interlocked.Add(ref Bytes, size);
            if (Delay > 0 && seed % 4 == 0) await Task.Delay(Delay, token);
            return (seed, size);
        }
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            var (seed, size) = await Request(url[(url.LastIndexOf('/') + 1)..], token);
            return FixtureBytes.Seeded(seed, size);
        }
        internal override async Task StreamChunk(Entry entry, Chunk chunk, ChunkWriter write, IoScheduler io, CancellationToken token, TaskReadPlan? fallback = null)
        {
            var (seed, size) = await Request(chunk.Id, token);
            using Stream stream = stress ? new MemoryStream(FixtureBytes.Seeded(seed, size)) : new GeneratedStream(seed, size);
            await BlockPipeline.Copy(stream, chunk, write, io, token);
        }
    }
}
