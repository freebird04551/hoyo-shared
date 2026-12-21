using System.Security.Cryptography;
using HoYoShared.Core;

internal sealed class BenchmarkFixture(string root, string name, bool stress)
{
    const int MiB = 1 << 20;
    int sample;
    Workspace workspace = null!;
    Dataset data = null!;
    Dataset? initial;
    Source source = null!;
    readonly string folder = Path.Combine(root, "fixture");
    readonly string game = name is "three" or "six" ? "honkai3" : "genshin";
    int DelayMs => name switch { "reorder" => 1, "gap" => 20, _ => 0 };
    bool Fresh => name is "install" or "adopt" or "resume" or "three" or "six" or "cancel" or "stall" || DelayMs > 0 || name.StartsWith("ram");
    bool Changed => name is "delta1" or "delta10" or "patch" or "deltaLarge" or "runtime" or "mixed";
    public bool Soak => name == "soak";
    static bool CheckOnly(string scenario) => scenario is "check" or "verify" or "fallback" or "soak";
    static bool LocalOnly(string scenario) => CheckOnly(scenario) || scenario is "unchanged" or "large" or "broken" or "independent" or "private";
    readonly List<(string Original, string Alias)> split = [];
    string? replacementId;
    string PrivatePath(string id) => Path.Combine(workspace.ClientDirectory(id), workspace.Game.Client(id).Executable);
    long? available;
    int outstanding;
    public void Initialize()
    {
        if (name == "kill") return;
        if (DelayMs > 0) available = 8192L * MiB;
        if (name.StartsWith("ram")) available = (long)int.Parse(name[3..]) * MiB;
        int clients = name switch { "three" => 3, "six" => 6, _ => 2 };
        string[] ids = GameCatalog.Get(game).Clients.Take(clients).Select(c => c.Id).ToArray();
        workspace = Workspace.Create(folder, game, ids.Select(id => new ClientPath(id, Path.Combine(folder, id))));
        int files = name switch
        {
            "unchanged" => 5000, _ when CheckOnly(name) => 5000, "catalog" => 100000,
            "large" => 25000, "deltaLarge" => 10000, "broken" or "independent" or "private" => 1000,
            "install" => 64, "adopt" => 16, "patch" => 1, "delta1" or "delta10" => 100, _ => 8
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
        foreach (var client in workspace.ClientsInOrder)
        {
            var manifest = data.Manifests[client.Info.Id];
            foreach (var file in manifest.Entries)
            {
                string path = Path.Combine(client.Directory, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = File.Create(path);
                foreach (var chunk in file.Chunks)
                {
                    var (seed, size) = data.Payloads[chunk.Md5];
                    stream.Write(Dataset.Generate(seed, size));
                }
            }
            string version = name == "adopt" ? "0.9.0" : "1.0.0";
            File.WriteAllText(Path.Combine(client.Directory, "config.ini"), $"[General]\ngame_version={version}\nchannel={client.Info.Channel}\n");
            if (name != "adopt") Json.Write(workspace.Layout.Manifest(client.Info.Id), manifest);
        }
    }

    public void Prepare()
    {
        if ((Fresh || name == "kill") && Directory.Exists(folder)) Paths.DeleteTree(folder, root);
        if (name == "kill")
        {
            workspace = CrashRecoveryTests.Prepare(folder, game);
            CrashRecoveryTests.Interrupt(workspace, "switched");
            return;
        }
        foreach (var client in workspace.Clients) Directory.CreateDirectory(client.Directory);
        if (name == "adopt") SeedClients();
        if (name == "resume")
        {
            using var stop = new CancellationTokenSource();
            using var seed = new Engine(workspace, _ => { }, stop.Token, new Source(workspace.Game, data))
            {
                Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == "resources-prepared") stop.Cancel(); } }
            };
            try { seed.Update().GetAwaiter().GetResult(); throw new InvalidDataException("Expected interrupted preparation"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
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
        // This fixture also builds against f98f081, which predates TestFixtures.CreateIdleEngine.
        if (name == "kill")
        {
            using var recovery = new Engine(workspace, _ => { }) { Context = { IdleCheck = () => { } } };
            recovery.Transactions.Recover();
            return;
        }
        if (name == "catalog")
        {
            using (source)
            {
                var catalog = new ManifestCatalog(workspace, data.Manifests);
                var lookup = catalog.ByName("cn");
                if (catalog.Signatures(catalog["cn"], default).Files.Length != lookup.Count) throw new InvalidDataException();
            }
            return;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var engine = new Engine(workspace, _ => { }, cancellation.Token, source) { Context = { IdleCheck = () => { } } };
        engine.Context.Journal = new Journal(name is "check" or "verify" or "unchanged" or "large" or "soak");
        var io = engine.Resources.Scheduler;
        if (available.HasValue) io.Policy = new MemoryPolicy(() => available.Value);
        if (CheckOnly(name))
        {
            var result = await engine.CheckAsync(full: name == "verify");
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
        if (name == "kill")
        {
            if (workspace.Clients.Any(c => Paths.Version(c.Directory) != "1.0.0")) throw new InvalidDataException("Incomplete rollback");
        }
        else
        {
            if (name == "patch" && row["undoBytes"] == 0) throw new InvalidDataException("Patch was not applied");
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
            if (name == "deltaLarge" && source.Requests != 100) throw new IOException("Unexpected delta demand.");
            if (name == "install" && (source.Requests != 257 || source.Bytes != 1024 * MiB + 256))
                throw new InvalidDataException("Unexpected install demand.");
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
        row["requests"] = source?.Requests ?? 0;
        row["downloadBytes"] = source?.Bytes ?? 0;
        row["metadata"] = source?.MetadataCalls ?? 0;
        var db = new FileInfo(Path.Combine(workspace.DataDir, WorkspaceLayout.ResourceIndex));
        row["indexBytes"] = db.Exists ? db.Length : 0;
    }

    // Closed fixtures have no external writers. Never certify a changing dataset.
    sealed class Journal(bool enabled) : IChangeJournal
    {
        public JournalPoint? Capture(string _) => enabled ? new(1, 0, 10) : null;
        public IReadOnlyList<FileChange>? Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token) => [];
    }

    sealed class Dataset
    {
        public readonly Dictionary<string, Manifest> Manifests = [];
        public readonly Dictionary<string, (int Seed, int Size)> Payloads = [];
        public static byte[] Generate(int seed, int size)
        {
            var bytes = new byte[size];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }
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
                    byte[] bytes = Generate(seed, size);
                    string digest = Hashes.Digest(bytes);
                    Payloads[digest] = (seed, size);
                    hash?.AppendData(bytes);
                    chunks.Add(new() { Id = digest, Md5 = digest, Offset = (long)j * size, Size = size, CompressedSize = size });
                }
                return new() { Name = path, Size = (long)size * parts, Chunks = chunks,
                    Md5 = hash == null ? chunks[0].Md5 : Convert.ToHexStringLower(hash.GetHashAndReset()),
                    Download = new() { UrlPrefix = "https://fixture.invalid" } };
            }
            (int parts, int size) = name switch
            {
                "install" or "mixed" => (4, 4 * MiB), "adopt" => (2, 4 * MiB), "patch" => (64, 4 * MiB),
                "reorder" or "gap" => (64, 16384),
                "delta1" or "delta10" or "resume" => (4, 16384), "catalog" => (1, 16),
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
            return Dataset.Generate(seed, size);
        }
        internal override async Task StreamChunk(Entry entry, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
        {
            var (seed, size) = await Request(chunk.Id, token);
            using Stream stream = stress ? new MemoryStream(Dataset.Generate(seed, size)) : new GeneratedStream(seed, size);
            await BlockPipeline.Copy(stream, chunk, write, io, token);
        }
    }
}
