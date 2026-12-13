using System.Security.Cryptography;
using HoYoShared.Core;

internal sealed class BenchmarkFixture(string root, string name)
{
    const int MiB = 1 << 20;
    int sample;
    Workspace workspace = null!;
    Dataset data = null!;
    Dataset? initial;
    Source source = null!;
    readonly string folder = Path.Combine(root, "fixture");
    readonly string game = name is "three" or "six" ? "honkai3" : "genshin";
    bool Fresh => name is "install" or "three" or "six" or "cancel" or "stall" || name.StartsWith("ram");
    bool Changed => name is "delta1" or "delta10" or "patch";
    long? available;
    int outstanding;
    public void Initialize()
    {
        if (name == "kill") return;
        if (name.StartsWith("ram")) available = (long)int.Parse(name[3..]) * MiB;
        int clients = name switch { "three" => 3, "six" => 6, _ => 2 };
        string[] ids = GameCatalog.Get(game).Clients.Take(clients).Select(c => c.Id).ToArray();
        workspace = Workspace.Create(folder, game, ids.Select(id => new ClientPath(id, Path.Combine(folder, id))));
        int files = name switch
        {
            "unchanged" or "check" or "fallback" => 5000, "catalog" => 100000,
            "install" => 64, "patch" => 1, "delta1" or "delta10" => 100, _ => 8
        };
        data = new Dataset(workspace, files, name, false);
        if (name == "catalog" || Fresh) return;
        if (name is "check" or "fallback" or "unchanged")
        {
            foreach (var client in workspace.ClientsInOrder)
            {
                var manifest = data.Manifests[client.Info.Id];
                foreach (var file in manifest.Entries)
                {
                    string path = Path.Combine(client.Directory, file.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var (seed, size) = data.Payloads[file.Md5];
                    File.WriteAllBytes(path, Dataset.Generate(seed, size));
                }
                File.WriteAllText(Path.Combine(client.Directory, "config.ini"), $"[General]\ngame_version=1.0.0\nchannel={client.Info.Channel}\n");
                Json.Write(workspace.Layout.Manifest(client.Info.Id), manifest);
            }
        }
        if (Changed) initial = new Dataset(workspace, files, name, true);
        Prepare();
        Execute().GetAwaiter().GetResult();
    }

    public void Prepare()
    {
        if (Fresh || name == "kill")
        {
            if (Directory.Exists(folder)) Paths.DeleteTree(folder, root);
        }
        if (name == "kill")
        {
            workspace = CrashRecoveryTests.Prepare(folder, game);
            CrashRecoveryTests.Interrupt(workspace, "switched");
            return;
        }
        foreach (var client in workspace.Clients) Directory.CreateDirectory(client.Directory);
        source = new Source(workspace.Game, initial != null && sample++ % 2 == 1 ? initial : data);
    }

    public async Task Execute()
    {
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
                var entries = data.Manifests["cn"].Files.ToArray();
                var lookup = entries.ToDictionary(e => workspace.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase);
                if (CatalogSignatures.Create(entries, default).Files.Length != lookup.Count) throw new InvalidDataException();
            }
            return;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var engine = new Engine(workspace, _ => { }, cancellation.Token, source);
        engine.Context.IdleCheck = () => { };
        engine.Context.Journal = new Journal(name is "check" or "unchanged");
        var io = engine.Resources.Scheduler;
        if (available.HasValue) io.Policy = new MemoryPolicy(() => available.Value);
        if (name is "check" or "fallback")
        {
            var result = await engine.CheckAsync();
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
        if (outstanding != 0 && !SpinWait.SpinUntil(() => io.ReservedBytes == 0, 5000))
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
            if (name is "unchanged" or "check" or "fallback" && source.Requests != 0) throw new InvalidDataException("Unexpected transfer");
            if (available.HasValue && row["payloadPeak"] > new MemoryPolicy(() => available.Value).PayloadBytes) throw new InvalidOperationException("Budget exceeded");
        }
        row["outstandingAtReturn"] = outstanding;
        row["requests"] = source?.Requests ?? 0;
        row["downloadBytes"] = source?.Bytes ?? 0;
        row["metadata"] = source?.MetadataCalls ?? 0;
        var db = new FileInfo(Path.Combine(workspace.DataDir, "resources.db"));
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
            Entry Make(string path, int first, int parts, int size)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                var chunks = new List<Chunk>();
                for (int j = 0; j < parts; j++)
                {
                    int seed = first + j;
                    if (alternate && j == 0 && first < (name == "delta10" ? 1000 : 100)) seed += 20_000_000;
                    byte[] bytes = Generate(seed, size);
                    string digest = Hashes.Digest(bytes);
                    Payloads[digest] = (seed, size);
                    hash.AppendData(bytes);
                    chunks.Add(new() { Id = digest, Md5 = digest, Offset = (long)j * size, Size = size, CompressedSize = size });
                }
                return new() { Name = path, Size = (long)size * parts, Chunks = chunks,
                    Md5 = Convert.ToHexStringLower(hash.GetHashAndReset()), Download = new() { UrlPrefix = "https://fixture.invalid" } };
            }
            (int parts, int size) = name switch
            {
                "install" => (4, 4 * MiB), "patch" => (64, 4 * MiB),
                "delta1" or "delta10" => (4, 16384), "catalog" => (1, 16),
                "unchanged" or "check" or "fallback" => (1, 256), _ => (8, MiB / 2)
            };
            var files = Enumerable.Range(0, count).Select(i => Make($"/StreamingAssets/{i}.blk", i * 100, parts, size)).ToArray();
            foreach (var (client, _) in workspace.ClientsInOrder)
            {
                var entries = files.Select(e => e with { Name = client.DataDirectory + e.Name }).ToList();
                entries.Add(Make(client.Executable, 15_000_000, 1, 256));
                Manifests[client.Id] = new() { Version = alternate ? "2.0.0" : "1.0.0", Entries = entries };
            }
        }
    }

    sealed class Source(GameDefinition game, Dataset dataset) : Official(game)
    {
        public long Requests, Bytes, MetadataCalls;
        public CancellationTokenSource? Interrupt;
        public bool Stall;
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken ct)
        {
            Interlocked.Increment(ref MetadataCalls);
            return Task.FromResult(dataset.Manifests[region]);
        }
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            long request = Interlocked.Increment(ref Requests);
            if (Interrupt != null && request >= 3)
            {
                Interrupt.CancelAfter(Stall ? 100 : 0);
                await Task.Delay(Timeout.Infinite, token);
            }
            var (seed, size) = dataset.Payloads[url.Split('/').Last()];
            Interlocked.Add(ref Bytes, size);
            return Dataset.Generate(seed, size);
        }
        internal override async Task StreamChunk(Entry entry, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, IoScheduler io, CancellationToken token)
        {
            using var stream = new MemoryStream(await Get(entry.Download.UrlPrefix + "/" + chunk.Id, chunk.Size, token));
            await BlockPipeline.Copy(stream, chunk, write, io, token);
        }
    }
}
