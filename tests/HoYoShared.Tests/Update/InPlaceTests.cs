using static TestFixtures;

internal static class InPlaceTests
{
    const int BlockSize = 8192;
    static readonly string OldDigest = Hashes.Digest(Source.Bytes(false));
    static readonly string NewDigest = Hashes.Digest(Source.Bytes(true));

    internal sealed class Source(bool updated, bool corrupt = false, bool divergent = false, bool resized = false, bool moved = false, int extras = 0) : Official(GameCatalog.Get("genshin"))
    {
        readonly byte[] executable = Encoding.UTF8.GetBytes(updated ? "new executable" : "old executable");
        readonly string executableId = updated ? "exe-new" : "exe-old";
        readonly Dictionary<string, ReadOnlyMemory<byte>> payloads = [];
        public readonly List<(bool IsResource, string Url)> Requests = [];
        public static byte[] Bytes(bool updated)
        {
            var bytes = FixtureBytes.Seeded(14531, BlockSize * 8);
            if (updated)
                bytes.AsSpan(BlockSize * 2, BlockSize).Fill(137);
            return bytes;
        }
        Chunk Register(byte[] bytes, int offset, int size)
        {
            var block = bytes.AsMemory(offset, size);
            string digest = Hashes.DigestMemory(block), id = "resource-" + digest;
            payloads[id] = block;
            return new() { Id = id, Offset = offset, Size = size, Md5 = digest, CompressedSize = size };
        }
        public Manifest Manifest(string client)
        {
            byte[] resource = Bytes(updated && !(divergent && client == "global"));
            if (updated && resized) resource = [.. resource, 123];
            var chunks = new List<Chunk>();
            int step = updated && moved ? BlockSize / 2 : BlockSize;
            for (int offset = 0; offset < resource.Length; offset += step)
                chunks.Add(Register(resource, offset, Math.Min(step, resource.Length - offset)));
            var info = GameCatalog.Get("genshin").Client(client);
            var manifest = new Manifest
            {
                Version = updated ? "2.0.0" : "1.0.0",
                Entries = [new() { Name = info.DataDirectory + "/StreamingAssets/shared.blk", Size = resource.Length, Md5 = Hashes.Digest(resource), Chunks = chunks,
                    Download = new() { UrlPrefix = "https://fixture.mihoyo.com/" + client } },
                    TestFixtures.FileEntry(info.Executable, executable, chunkId: executableId)]
            };
            for (int i = 0; i < extras; i++)
            {
                byte[] data = FixtureBytes.Seeded(1500 + i, 2 * BlockSize);
                if (updated) data[^1] ^= 1;
                manifest.Entries.Add(manifest.Entries[0] with
                {
                    Name = info.DataDirectory + $"/StreamingAssets/extra{i}.blk", Size = data.Length, Md5 = Hashes.Digest(data),
                    Chunks = [Register(data, 0, BlockSize), Register(data, BlockSize, BlockSize)]
                });
            }
            return manifest;
        }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(Manifest(region));
        public override Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            string id = url.Split('/').Last();
            lock (Requests) Requests.Add((id.StartsWith("resource-", StringComparison.Ordinal), url));
            if (id == executableId) return Task.FromResult(executable);
            if (!payloads.TryGetValue(id, out var block)) throw new IOException("Unknown fixture request " + id);
            return Task.FromResult(corrupt ? new byte[block.Length] : block.ToArray());
        }
    }
    static string Resource(Workspace settings, string client) => Paths.Safe(settings.ClientDirectory(client), settings.Game.Client(client).DataDirectory + "/StreamingAssets/shared.blk");
    static async Task<Workspace> Prepare(string root, int extras = 0)
    {
        var settings = Workspace(root, "genshin", "cn", "global");
        TestFixtures.InitializeClients(settings, "0.0.0");
        Json.Write(settings.Layout.ConfigFile, settings.Config);
        using var engine = TestFixtures.CreateIdleEngine(settings, new Source(false, extras: extras));
        await engine.Update();
        return settings;
    }
    static async Task ManifestRecovery(string root, TestRun tests)
    {
        var ws = await Prepare(root);
        string cn = ws.Layout.Manifest("cn"), global = ws.Layout.Manifest("global");
        var next = ws.Clients.ToDictionary(x => x.Id, x => Manifest.ReadInstalled(ws, x.Id)!.Data with { Version = "2.0.0" });
        string padding = new('x', 512 * 1024);
        Json.Write(global, next["global"] with { Version = "1.0.0", FullOnlyCategories = [padding] });
        next["cn"] = next["cn"] with { FullOnlyCategories = [padding] };
        long unit = Native.AllocationUnit(ws.DataDir);
        var plan = new ManifestCatalog(ws, next);
        long budget = 4 * unit;
        tests.Check("A shrinking manifest funds the larger replacement within four clusters",
            Json.Compare(cn, next["cn"], default).Bytes > budget && plan.PlanSaves(unit) <= budget && plan.SaveOrder.First().Id == "global");
        using var stop = new CancellationTokenSource();
        List<string> saves = [];
        Engine Open(CancellationToken token = default, bool consumed = false)
        {
            bool started = false;
            var engine = CreateIdleEngine(ws, new MultiGameOfficial(ws.Game, next, []), token: token, report: message =>
            {
                if (message.StartsWith("获取")) started = true;
                if (message.StartsWith("保存已安装资源清单：")) saves.Add(message);
                if (token.CanBeCanceled && message == "保存已安装资源清单：官服") stop.Cancel();
            });
            // The first replacement releases the padding before the next free-space probe.
            engine.Context.AvailableSpace = () => !started ? Preflight.Reserve : budget + (!consumed && new FileInfo(global).Length < padding.Length ? padding.Length : 0);
            return engine;
        }
        using (var first = Open(stop.Token))
            tests.Check("Cancellation between manifest saves keeps the transaction and both valid versions",
                await TestRun.FailsWithAsync<OperationCanceledException>(first.Update) && File.Exists(ws.Layout.TransactionFile)
                && Manifest.ReadInstalled(ws, "global")!.Data.Version == "2.0.0" && Manifest.ReadInstalled(ws, "cn")!.Data.Version == "1.0.0");
        string identity = Native.Stat(global).Id;
        using (var low = Open(consumed: true))
        {
            tests.Check("A shortage between regions keeps the checkpoint and both readable manifests",
                await TestRun.FailsWithAsync(low.Update, e => e is IOException && e.Message.Contains("保存资源清单"))
                && File.Exists(ws.Layout.TransactionFile) && Native.Stat(global).Id == identity
                && Manifest.ReadInstalled(ws, "cn")!.Data.Version == "1.0.0");
        }
        using var retry = Open();
        await retry.Update();
        tests.Check("Retry publishes only the missing manifest and completes recovery",
            !File.Exists(ws.Layout.TransactionFile) && Native.Stat(global).Id == identity && Manifest.ReadInstalled(ws, "cn")!.Data.Version == "2.0.0");
        saves.Clear();
        Json.Write(global, next["global"] with { FullOnlyCategories = [padding] });
        Json.Write(cn, next["cn"] with { FullOnlyCategories = [] });
        using var metadataOnly = Open();
        metadataOnly.Context.TransactionBoundary = _ => throw new InvalidOperationException("Unnecessary transaction");
        await metadataOnly.Update();
        tests.Check("Low space orders manifest-only changes without rewriting game files",
            saves is ["保存已安装资源清单：国际服", "保存已安装资源清单：官服"] &&
            Manifest.ReadInstalled(ws, "cn")!.Data.FullOnlyCategories.Single() == padding);
    }

    public static async Task RunAsync(TestRun tests)
    {
        await ManifestRecovery(tests.PathFor("ManifestRecovery"), tests);
        foreach (string mode in new[] { "normal", "pending", "corrupt", "resize", "moved", "external", "diverge", "low", "stream", "damaged", "peer" })
        {
            var settings = await Prepare(tests.PathFor("InPlace-" + mode));
            string path = Resource(settings, "cn"), other = Resource(settings, "global");
            string original = Native.Stat(path).Id;
            string extra = Path.Combine(settings.Root, "external.blk");
            string personal = Path.Combine(settings.ClientDirectory("cn"), "Screenshots", "photo.png");
            FixtureBytes.Write(personal, "keep");
            string photoId = Native.Stat(personal).Id;
            if (mode == "external") Native.Link(path, extra);
            if (mode == "stream") File.WriteAllText(path + ":notes", "keep");
            if (mode == "peer") Native.Copy(path, other);
            if (mode is "damaged" or "peer")
            {
                using var f = File.OpenWrite(path);
                f.WriteByte(42);
            }
            if (mode == "pending")
            {
                using var cancel = new CancellationTokenSource();
                using var first = CreateIdleEngine(settings, new Source(true),
                    phase => { if (phase == "building") cancel.Cancel(); }, cancel.Token);
                tests.Check("Stopping before the first patch write leaves a resumable transaction",
                    await TestRun.FailsWithAsync<OperationCanceledException>(first.Update) && File.Exists(settings.Layout.TransactionFile));
            }
            var source = new Source(true, corrupt: mode == "corrupt", divergent: mode == "diverge",
                resized: mode == "resize", moved: mode == "moved");
            using var engine = CreateIdleEngine(settings, source);
            if (mode == "low") engine.Context.AvailableSpace = () => Preflight.Reserve + Native.AllocationUnit(settings.CacheDir);
            if (mode == "stream")
            {
                tests.Check("A resource with an extra data stream is preserved",
                    await TestRun.FailsWithAsync<IOException>(engine.Update) && File.ReadAllText(path + ":notes") == "keep");
                continue;
            }
            if (mode == "corrupt")
            {
                tests.Check("Corrupt transfer keeps the resume record and old config", await TestRun.FailsWithAsync(engine.Update)
                    && File.Exists(settings.Layout.TransactionFile) && Paths.Version(settings.ClientDirectory("cn")) == "1.0.0");
                using var retry = CreateIdleEngine(settings, new Source(true));
                await retry.Update();
            }
            else if (mode is "normal" or "pending" or "resize" or "damaged")
            {
                var metrics = await MeasureUpdate(engine);
                tests.Check(mode + " indexes only changed blocks and confirmed damage",
                    metrics.IndexedKeys == (mode is "normal" or "pending" ? 2 : 3));
                tests.Check(mode + " skips download providers for untouched blocks", metrics.ProviderKeys == metrics.IndexedKeys);
                long size = source.Manifest("cn").Entries[0].Size;
                if (mode != "damaged") tests.Check(mode + " patch checks the entire result without pre-reading unchanged blocks",
                    metrics.HashBytes >= size && metrics.HashBytes < size * 2);
            }
            else await engine.Update();
            tests.Check(mode + " retains user data in place without rollback files", Native.Stat(personal).Id == photoId
                && File.ReadAllText(personal) == "keep" && !Directory.Exists(Path.Combine(settings.Root, "Backups"))
                && !Directory.Exists(Path.Combine(settings.DataDir, "patches")) && !File.Exists(settings.Layout.TransactionFile));
            tests.Check(mode + " verifies the complete resource and each regional target",
                Hashes.Digest(path) == source.Manifest("cn").Entries[0].Md5
                && Hashes.Digest(other) == source.Manifest("global").Entries[0].Md5);
            if (mode is "external" or "diverge")
                tests.Check(mode + " never modifies an unrelated hard link", Hashes.Digest(mode == "external" ? extra : other) == OldDigest);
            else
                tests.Check(mode + " updates one shared file in place", Native.Stat(path).Id == original
                    && Native.Stat(other).Id == original && Native.Stat(path).Links == 3 && !File.Exists(settings.Layout.ObjectPath(OldDigest)));
            if (mode is "normal" or "pending" or "low" or "damaged" or "peer")
                tests.Check(mode + " downloads only modified or corrupt blocks",
                    source.Requests.Count(x => x.IsResource) == (mode == "damaged" ? 2 : 1));
        }
        var multi = await Prepare(tests.PathFor("InPlace-Many"), 3);
        var repairs = new Source(true, extras: 3);
        using (var engine = CreateIdleEngine(multi, repairs))
        {
            string cn = multi.ClientDirectory("cn");
            var damaged = repairs.Manifest("cn").Entries.Skip(2).ToArray();
            foreach (var file in damaged)
            {
                using var stream = File.OpenWrite(Paths.Safe(cn, file.Name));
                stream.Write(new byte[BlockSize]);
            }
            var metrics = await MeasureUpdate(engine);
            tests.Check("Repeated repairs share a provider scan and look up only changed or damaged blocks",
                metrics.ProviderScans == 3 && metrics.IndexedKeys == 8 && repairs.Requests.Count(x => x.IsResource) == 7
                && damaged.All(file => Hashes.Digest(Paths.Safe(cn, file.Name)) == file.Md5));
        }
        var split = await Prepare(tests.PathFor("InPlace-Split"));
        foreach (var client in split.Clients)
        {
            var prior = Manifest.ReadInstalled(split, client.Id)!.Data;
            var blocks = prior.Entries[0].Chunks;
            byte[] bytes = Source.Bytes(false);
            blocks.RemoveAt(0);
            blocks.InsertRange(0, [TestFixtures.ChunkAt(bytes, 0, BlockSize / 2, "left"),
                TestFixtures.ChunkAt(bytes, BlockSize / 2, BlockSize / 2, "right")]);
            Json.Write(split.Layout.Manifest(client.Id), prior);
        }
        using (var engine = CreateIdleEngine(split, new Source(true)))
        {
            var metrics = await MeasureUpdate(engine);
            tests.Check("A merged first block still defers unchanged blocks at shifted indices",
                metrics.HashBytes < BlockSize * 12 && Hashes.Digest(Resource(split, "cn")) == NewDigest);
        }

        var partial = await Prepare(tests.PathFor("InPlace-Interrupted"));
        string asset = Resource(partial, "cn");
        using (var stream = File.OpenWrite(asset)) stream.WriteByte(42);
        string before = Native.Stat(asset).Id;
        using var stop = new CancellationTokenSource();
        using (var interrupted = CreateIdleEngine(partial, new Source(true),
            phase => { if (phase == "block-written") stop.Cancel(); }, stop.Token))
        {
            tests.Check("Stopping after the first changed block leaves no duplicate resource",
                await TestRun.FailsWithAsync<OperationCanceledException>(interrupted.Update)
                && File.Exists(partial.Layout.TransactionFile) && Native.Stat(asset).Id == before
                && !Directory.EnumerateFiles(partial.Layout.Rebuild, "*.data").Any());
        }
        var resumed = new Source(true);
        var messages = new List<string>();
        using (var retry = CreateIdleEngine(partial, resumed, report: messages.Add)) await retry.Update();
        tests.Check("Resume reports verified bytes and remaining transfer for the affected file",
            messages.Any(m => m.StartsWith("续传：") && m.Contains("待补 1 块") && m.Contains("还需下载") && m.Contains("shared.blk")));
        tests.Check("Resuming an interrupted in-place repair downloads just the remaining block",
            resumed.Requests.Count(x => x.IsResource) == 1 && Hashes.Digest(asset) == NewDigest && Native.Stat(asset).Id == before);

        var cleanup = await Prepare(tests.PathFor("InPlace-Obsolete"));
        var previous = Manifest.ReadInstalled(cleanup, "cn")!.Data;
        string folder = cleanup.Game.Client("cn").DataDirectory + "/StreamingAssets/";
        string AddOld(string name, byte value)
        {
            var entry = FileEntry(folder + name + ".blk", [3]);
            previous.Entries.Add(entry);
            string path = Paths.Safe(cleanup.ClientDirectory("cn"), entry.Name);
            FixtureBytes.Write(path, new byte[] { value });
            return path;
        }
        string obsolete = AddOld("obsolete", 3), edited = AddOld("edited", 4);
        Json.Write(cleanup.Layout.Manifest("cn"), previous);
        using (var update = CreateIdleEngine(cleanup, new Source(true))) await update.Update();
        tests.Check("Only unmodified obsolete assets from the installed manifest are removed",
            !File.Exists(obsolete) && File.ReadAllBytes(edited).Single() == 4);
        previous.Entries.Add(FileEntry("ScreenShots/photo.png", [1]));
        Json.Write(cleanup.Layout.Manifest("cn"), previous);
        tests.Check("A manifest cannot claim personal files", TestRun.FailsWith<InvalidDataException>(
            () => Manifest.ReadInstalled(cleanup, "cn")));
    }
}
