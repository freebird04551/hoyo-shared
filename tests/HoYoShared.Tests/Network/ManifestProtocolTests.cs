using System.IO.Compression;
using static FixtureBytes;
using static TestRun;

internal static class ManifestProtocolTests
{
    public static async Task RunAsync(TestRun tests)
    {
        tests.Check("Varint overflow", FailsWith(() => { int p = 0; BinaryData.Varint(Enumerable.Repeat((byte)255, 10).ToArray(), ref p); }));
        foreach (string bad in new[] { "../escape", "/root", "C:/file", "a/../b", "a/./b", "a//b", "a:ads", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b" })
            tests.Check("Reject path " + bad, FailsWith(() => Paths.Safe(tests.Root, bad)));
        tests.Check("Safe Unicode path", Paths.Inside(Paths.Safe(tests.Root, "YuanShen_Data/截图/a.blk"), tests.Root));
        string missing = Path.Combine(tests.Root, "new", "path");
        tests.Check("Canonical nonexistent path", Paths.Equal(Paths.Canonical(missing), missing));
        foreach (string u in new[] { "http://autopatchcn.yuanshen.com/a", "https://mihoyo.com.attacker.invalid/a", "https://user@mihoyo.com/a", "https://example.org/a" })
            tests.Check("Reject URL " + u, FailsWith(() => Official.ValidateUrl(new Uri(u))));
        tests.Run("Allow official CDN", () => Official.ValidateUrl(new Uri("https://autopatchcn.yuanshen.com/a")));
        var genshin = GameCatalog.Get("genshin");
        var (bytes, entry) = TestFixtures.LocalResource();
        string md5 = entry.Md5;
        var chunk = entry.Chunks.Single();
        byte[] wire = FileRecord(entry.Name, md5, bytes.Length);
        var rules = new Download { Compression = 1, UrlSuffix = "?lang=voice" };
        var parsed = ManifestParser.Parse(wire, "voice", rules, default).Single();
        tests.Check("Parsed entries keep the selected category and download rules", parsed.Category == "voice" && parsed.Download == rules);
        tests.Check("Manifest parsing observes cancellation", FailsWith<OperationCanceledException>(() =>
            ManifestParser.Parse(wire, "game", entry.Download, new CancellationToken(true))));
        tests.Check("Parse real protobuf field layout", parsed.Name == entry.Name && parsed.Chunks[0].Id == "chunk-id"
            && parsed.Chunks[0].Md5 == md5 && parsed.Size == bytes.Length);
        tests.Check("Equal file and block digests share one string", ReferenceEquals(parsed.Md5, parsed.Chunks[0].Md5));
        byte[] Block(int at) => BytesField(2, Concat(NumberField(5, 1), StringField(1, "part" + at),
            StringField(2, md5), NumberField(3, at), NumberField(5, 99)));
        var repeated = BytesField(1, Concat(Block(0), StringField(1, "first"), StringField(1, "../ignored"),
            NumberField(4, 2), Block(1), StringField(5, md5), NumberField(20, 42)));
        var directory = BytesField(1, Concat(NumberField(3, 0), NumberField(3, 1)));
        var records = ManifestParser.Parse(Concat(directory, repeated, wire), "game", rules, default);
        tests.Check("Manifest fields preserve first values and repeated blocks without leaking between records",
            records is [{ Name: "first", Chunks: [{ Id: "part0" }, { Id: "part1" }] }, { Chunks: [{ Offset: 0 }] }]);
        string cache = tests.PathFor("ProtocolCache");
        using (var stop = new CancellationTokenSource())
        {
            var descending = Enumerable.Range(0, 1024).Reverse().ToArray();
            tests.Check("Cancellation during sorting preserves the token and original order",
                FailsWith(() => StableOrder.By(descending, x =>
                {
                    if (x == 0) stop.Cancel();
                    return x;
                }, stop.Token), e => e is OperationCanceledException cancelled && cancelled.CancellationToken == stop.Token)
                && descending[0] == 1023);
        }
        foreach (bool race in new[] { false, true })
        {
            using var limited = new CachedSource(genshin, wire)
            {
                CacheFreeSpace = _ => race ? throw new IOException("Full", unchecked((int)0x80070070)) : Preflight.Reserve
            };
            var uncached = await limited.Metadata("cn", [], cache, default);
            tests.Check("Verified manifests survive " + (race ? "disk full" : "low space") + " without a cache write",
                uncached.Entries.Single().Name == entry.Name && !File.Exists(Path.Combine(cache, uncached.CachedManifests.Single())));
        }
        var honkai = GameCatalog.Get("honkai3");
        using (var regions = new CachedSource(honkai, wire) { CacheFreeSpace = _ => Preflight.ManifestPlanningThreshold + 1, ManifestBatch = new() })
        {
            var clients = honkai.Clients.ToArray();
            regions.Payload = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Official.ReadBatch(clients, 2, (client, ct) => regions.Metadata(client.Id, [], cache, ct), default);
            regions.Payload.SetResult(wire);
            var all = await pending;
            tests.Check("Six regions request one CN and one overseas branch list while retaining regional builds",
                regions.Branches == 2 && all.Select(m => m.Entries.Single().Download.UrlSuffix).SequenceEqual(clients.Select(c => c.Id)));
            tests.Check("Low space skips optional manifest writes while sharing the verified payload",
                regions.Downloads == 1 && !File.Exists(Path.Combine(cache, all[0].CachedManifests.Single())));
            regions.ManifestBatch = new();
            await regions.Metadata("jp", [], cache, default);
            tests.Check("A new batch refreshes the launcher list and uncached payload", regions.Branches == 3 && regions.Downloads == 2);
        }
        using (var batch = new CachedSource(genshin, wire) { CacheFreeSpace = _ => Preflight.Reserve, ManifestBatch = new() })
        {
            var first = (await batch.Metadata("cn", [], cache, default)).Entries.Single();
            var second = (await batch.Metadata("global", [], cache, default)).Entries.Single();
            tests.Check("Sequential regions reuse a verified manifest even without disk space",
                batch.Downloads == 1 && ReferenceEquals(first.Chunks.Single(), second.Chunks.Single())
                && first.Download.UrlSuffix != second.Download.UrlSuffix && first.Chunks != second.Chunks);
            batch.ManifestBatch = null;
            await batch.Metadata("cn", [], cache, default);
            tests.Check("The next update revalidates missing manifests", batch.Downloads == 2);
        }
        using (var denied = new CachedSource(genshin, wire) { CacheFreeSpace = _ => throw new UnauthorizedAccessException() })
            tests.Check("Optional manifest caching does not swallow access failures",
                await TestRun.FailsWithAsync<UnauthorizedAccessException>(() => denied.Metadata("cn", [], cache, default)));
        using (var source = new CachedSource(genshin, wire))
        {
            Task<Manifest> Read() => source.Metadata("cn", [], cache, default);
            source.Payload = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Task.WhenAll(Read(), source.Metadata("global", [], cache, default));
            source.Payload.SetResult(wire);
            var both = await pending;
            source.Payload = null;
            string path = Path.Combine(cache, both[0].CachedManifests.Single());
            tests.Check("Two regions share one binary manifest while keeping their own download rules",
                source.Downloads == 1 && path.EndsWith(".bin") && File.ReadAllBytes(path).SequenceEqual(wire)
                && both[1].CachedManifests.Single() == Path.GetFileName(path)
                && both[0].Entries.Single().Download.UrlSuffix != both[1].Entries.Single().Download.UrlSuffix);
            var left = both[0].Entries.Single().Chunks;
            var right = both[1].Entries.Single().Chunks;
            tests.Check("Concurrent categories reuse immutable chunks and keep independent lists",
                !ReferenceEquals(left, right) && ReferenceEquals(left.Single(), right.Single()));
            tests.Check("Official bytes are revalidated and reused from disk", (await Read()).Entries.Single().Name == entry.Name && source.Downloads == 1);
            File.WriteAllText(path, "[]");
            tests.Check("An empty category cache is replaced from the official source", (await Read()).Entries.Count == 1 && source.Downloads == 2);
            File.WriteAllBytes(path, new byte[wire.Length]);
            tests.Check("A same-length invalid cached category is redownloaded", (await Read()).Entries.Count == 1 && source.Downloads == 3);
        }
        tests.Check("Reject incomplete protobuf", FailsWith(() => ManifestParser.Parse([10, 255], "game", entry.Download, default)));
        tests.Check("Reject uncovered file", FailsWith(() => ManifestParser.Validate(entry with { Size = bytes.Length + 1 })));
        tests.Check("Reject overlapping chunks", FailsWith(() => ManifestParser.Validate(entry with { Chunks = [chunk, chunk] })));
        tests.Check("Reject oversized chunks", FailsWith(() => ManifestParser.Validate(entry with { Chunks = [chunk with { Size = 70 * 1024 * 1024 }] })));
        tests.Check("Static assets only", genshin.CanShare(entry) && !genshin.CanShare(entry with { Name = "GenshinImpact.exe" }) && !genshin.CanShare(entry with { Name = "GenshinImpact_Data/Persistent/a.blk" }));
        var national = TestFixtures.FileEntry(entry.Name.Replace("GenshinImpact_Data", "YuanShen_Data"), bytes, "", "cn-id");
        var other = TestFixtures.FileEntry("other.bin", [9, 8, 7]);
        var manifest = new Manifest { Entries = [national, entry, other] };
        var wanted = new HashSet<ChunkKey> { (md5, bytes.Length) };
        var providers = ResourcePreparation.Providers([manifest], wanted);
        tests.Check("CN chunk provider identity", providers[(md5, bytes.Length)].Item2.Id == "cn-id");
        tests.Check("Chunk providers exclude unrequested blocks", wanted.SetEquals(providers.Keys));
        wanted.UnionWith([(md5, bytes.Length + 1), (other.Md5, (int)other.Size)]);
        providers = ResourcePreparation.Providers([manifest], wanted);
        tests.Check("Partial matches keep the first source and find later blocks", providers.Count == 2 && providers[(md5, bytes.Length)].Item2.Id == "cn-id");
        using (var compressor = new Compressor())
        {
            byte[] compressed = compressor.Wrap(bytes).ToArray();
            tests.Check("Zstandard decompression", Official.Decode(compressed, new() { Compression = 1 }, bytes.Length).SequenceEqual(bytes));
            tests.Check("Decompression size bound", FailsWith(() => Official.Decode(bytes, new() { Compression = 0 }, bytes.Length + 1)));
        }
        await LauncherPlugins(tests);
    }

    static async Task LauncherPlugins(TestRun tests)
    {
        var ws = TestFixtures.Workspace(tests.PathFor("LauncherPlugin"), "zzz", "cn");
        TestFixtures.InitializeClients(ws, "1");
        var (cn, client) = ws.ClientsInOrder.Single();
        string dll = Path.Combine(client, "UnityPlayer.dll"), ini = Path.Combine(client, "config.ini");
        byte[] baseline = [1, 2, 3], plugin = [4, 5, 6];
        string baseMd5 = Hashes.Digest(baseline), pluginMd5 = Hashes.Digest(plugin);
        string[] names = [cn.Executable, cn.DataDirectory + "/asset", "UnityPlayer.dll"];
        foreach (var name in names) File.WriteAllBytes(Paths.Safe(client, name), name == "UnityPlayer.dll" ? plugin : baseline);
        File.AppendAllText(ini, "plugin_Test1_version=1.0\n");
        var wire = Concat(names.Select(name => FileRecord(name, baseMd5, baseline.Length)));
        var source = new CachedSource(ws.Game with { HasAudioPackages = false }, wire);
        using var engine = TestFixtures.CreateIdleEngine(ws, source);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (var output = zip.CreateEntry("UnityPlayer.dll").Open()) output.Write(plugin);
        source.Archive = buffer.ToArray();
        string archiveMd5 = Hashes.Digest(source.Archive);
        var pair = TestFixtures.Workspace(tests.PathFor("SharedPlugin"), "zzz", "cn", "global");
        var batchPair = TestFixtures.Workspace(tests.PathFor("SharedManifest"), "zzz", "cn", "global");
        TestFixtures.InitializeClients(batchPair, "1");
        using (var reader = new CachedSource(batchPair.Game with { HasAudioPackages = false }, wire) { CacheFreeSpace = _ => Preflight.Reserve })
        using (var probe = TestFixtures.CreateIdleEngine(batchPair, reader))
        {
            foreach (var dir in batchPair.ClientDirectories)
                foreach (var name in names) File.WriteAllBytes(Paths.Safe(dir, name), baseline);
            await probe.Update();
            tests.Check("A two-region update parses one response and releases the batch before reuse",
                reader.Downloads == 1 && reader.ManifestBatch == null);
            await probe.Update();
            tests.Check("Batch reuse never survives an update", reader.Downloads == 2 && reader.ManifestBatch == null);
        }
        var library = new Entry { Name = "UnityPlayer.dll", Size = plugin.Length, Md5 = pluginMd5, Category = "launcher-plugin" };
        var package = new ChannelSdk { Url = "https://fixture.mihoyo.com/plugin.zip", Size = source.Archive.Length,
            Md5 = archiveMd5, Version = "1.0", Files = [library] };
        tests.Check("Plugin reuse requires the same version and validated file list",
            !package.SamePlugin(package with { Version = "1.1" }) && !package.SamePlugin(package with { Files = [library with { Md5 = baseMd5 }] }));
        var shared = new MultiGameOfficial(pair.Game, pair.Game.Clients.Where(c => c.Id is "cn" or "global").ToDictionary(c => c.Id,
            c => TestFixtures.ClientManifest(c, "1", "/asset", baseline, baseline, "https://fixture.mihoyo.com")),
            new() { ["plugin.zip"] = source.Archive, [baseMd5] = baseline });
        foreach (var region in pair.Clients)
        {
            shared[region.Id].Entries.Add(library);
            shared[region.Id].Plugins.Add("Test1", package with { Files = [library with { }] });
        }
        var log = new List<string>();
        string stale = Path.Combine(pair.CacheDir, "chunks", archiveMd5 + ".chunk");
        FixtureBytes.Write(stale, source.Archive);
        FixtureBytes.Write(Path.Combine(pair.CacheDir, "sdk", archiveMd5 + ".zip"), source.Archive);
        using (var update = TestFixtures.CreateIdleEngine(pair, shared, report: log.Add))
        {
            update.Context.AvailableSpace = () => File.Exists(stale) ? Preflight.Reserve : long.MaxValue;
            await update.Update();
        }
        tests.Check("A cached plugin can reclaim space before extraction without another download",
            !File.Exists(stale) && !shared.Requests.Any(url => url.EndsWith("plugin.zip")));
        tests.Check("Two regions resolve a common plugin once and install independent verified files",
            log.Count(s => s.Contains("校验官方插件缓存")) == 1 && pair.Clients.All(c =>
                Hashes.Digest(Path.Combine(c.Directory, library.Name)) == pluginMd5 && Native.Stat(Path.Combine(c.Directory, library.Name)).Links == 1));
        object Package(string path = "UnityPlayer.dll", string? hash = null, string? command = "", string id = "Test1", string version = "1.0") => new
        {
            plugin_id = id, version, plugin_pkg = new
            {
                command, url = "https://fixture.mihoyo.com/plugin.zip", size = source.Archive.Length.ToString(), md5 = archiveMd5,
                validation = JsonSerializer.Serialize(new[] { new { path, size = plugin.Length.ToString(), md5 = hash ?? pluginMd5 } })
            }
        };
        source.Plugins = [Package(), Package("setup.exe", command: "setup.exe", id: "Setup")];
        string original = Native.Stat(dll).Id;
        await engine.Update();
        tests.Check("Official file plugin overrides the base digest only for its channel",
            Manifest.ReadInstalled(ws, "cn")!.Files.Single(e => e.Name == "UnityPlayer.dll").Md5 == pluginMd5);
        tests.Check("An installed plugin needs no archive or client replacement",
            Native.Stat(dll).Id == original && source.Archives == 0);
        tests.Check("Offline full verification uses the saved plugin digest",
            (await engine.CheckAsync(true)).Clients.Single().VerifiedFiles == names.Length);
        source.Plugins = [Package(version: "1.1")];
        await engine.Update();
        tests.Check("A plugin-only version change keeps the verified DLL without downloading",
            Paths.ConfigValue(client, "plugin_Test1_version") == "1.1" && Native.Stat(dll).Id == original && source.Archives == 0);
        async Task<bool> PluginRejected() => await FailsWithAsync<InvalidDataException>(engine.Update)
            && !File.Exists(ws.Layout.TransactionFile) && Native.Stat(dll).Id == original;
        foreach (var channel in new[] { cn with { Biz = "nap_global" }, ws.Game.Client("global") })
        {
            source.PluginChannel = channel;
            tests.Check("An unrelated plugin response cannot revert an installed channel file", await PluginRejected());
        }
        source.PluginChannel = cn;
        source.Plugins = [Package(command: null)];
        tests.Check("A malformed plugin command cannot silently select the base file", await PluginRejected());
        source.Plugins = [Package()];
        File.WriteAllBytes(dll, baseline);
        tests.Check("A reverted plugin fails local verification",
            (await engine.CheckAsync()).Clients.Single().FailedFiles.SequenceEqual(["UnityPlayer.dll"]));
        source.Archive[0] ^= 1;
        tests.Check("Reject a damaged plugin download without touching the client",
            await FailsWithAsync<InvalidDataException>(engine.Update) && File.ReadAllBytes(dll).SequenceEqual(baseline));
        source.Archive[0] ^= 1;
        foreach (var invalid in new object[][] { [Package("../bad")], [Package("unknown.dll")], [Package(version: "...")],
                     [Package(), Package(id: "Other")], [Package(hash: Hashes.Digest([7, 8, 9]))] })
        {
            source.Plugins = invalid;
            tests.Check("Unsafe or inconsistent plugins stop before switching clients",
                await FailsWithAsync(engine.Update) && File.ReadAllBytes(dll).SequenceEqual(baseline));
        }
        source.Plugins = [Package(cn.Executable)];
        tests.Check("An archive cannot replace files outside plugin validation",
            await FailsWithAsync(engine.Update) && File.ReadAllBytes(dll).SequenceEqual(baseline));
        source.Plugins = [Package()];
        File.WriteAllText(ini, File.ReadAllText(ini).Replace("plugin_Test1_version=1.1", "plugin_Test1_version=old"));
        await engine.Update();
        tests.Check("Repair restores the verified plugin and its version",
            File.ReadAllBytes(dll).SequenceEqual(plugin) && Paths.ConfigValue(client, "plugin_Test1_version") == "1.0"
            && (await engine.CheckAsync(true)).Clients.Single().FailedFiles.Count == 0);

        string archive = Path.Combine(ws.CacheDir, WorkspaceLayout.SdkFolder, archiveMd5 + ".zip");
        foreach (bool reuse in new[] { false, true })
        {
            if (reuse) File.WriteAllBytes(archive, source.Archive);
            File.WriteAllBytes(dll, baseline);
            File.WriteAllBytes(Path.Combine(ws.CacheDir, WorkspaceLayout.SdkFolder, archiveMd5, "UnityPlayer.dll"), baseline);
            int expectedDownloads = source.Archives + (reuse ? 0 : 1);
            await engine.Update();
            tests.Check(reuse ? "An interrupted extraction reuses its verified ZIP before retiring it"
                              : "A damaged plugin cache is repaired after successful archive retirement",
                source.Archives == expectedDownloads && File.ReadAllBytes(dll).SequenceEqual(plugin) && !File.Exists(archive));
        }
    }

    sealed class CachedSource(GameDefinition game, byte[] bytes) : FixtureOfficial(game)
    {
        readonly IReadOnlyList<ClientInfo> clients = game.Clients;
        public ClientInfo PluginChannel = game.Client("cn");
        public int Downloads, Archives, Branches;
        public TaskCompletionSource<byte[]>? Payload;
        public object[] Plugins = [];
        public byte[] Archive = [];
        public override Task<byte[]> Get(string url, int limit, CancellationToken ct)
        {
            if (url.EndsWith("/payload")) { Interlocked.Increment(ref Downloads); return Payload?.Task ?? Task.FromResult(bytes); }
            if (url.EndsWith("/plugin.zip")) { Archives++; return Task.FromResult(Archive); }
            var client = clients.First(c => url.Contains(c.ApiHost) || url.Contains("package_id=" + c.GameId));
            if (url.Contains("getGameBranches")) Interlocked.Increment(ref Branches);
            object data = url.Contains("getGamePlugins") ? new
            {
                plugin_releases = Plugins.Length == 0 ? [] : new[] { new { game = new { id = "other", biz = client.Biz }, plugins = Plugins },
                    new { game = new { id = PluginChannel.GameId, biz = PluginChannel.Biz }, plugins = Plugins } }
            } : url.Contains("getGameBranches") ? new
            {
                game_branches = clients.Where(c => c.LauncherId == client.LauncherId).Select(c => new { game = new { id = c.GameId }, main = new
                {
                    tag = "1", branch = "main", package_id = c.GameId, password = "fixture",
                    categories = new[] { new { matching_field = "game", type = "CATEGORY_TYPE_RESOURCE", scenarios = new[] { "CATEGORY_SCENARIO_FULL" } } }
                } })
            } : new
            {
                tag = "1", manifests = new[] { new { matching_field = "game", chunk_download = new Download { UrlSuffix = client.Id },
                    manifest_download = new Download { UrlPrefix = "https://fixture.mihoyo.com" },
                    manifest = new { checksum = Hashes.Digest(bytes), uncompressed_size = bytes.Length, id = "payload" } } }
            };
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new { retcode = 0, data }, Json.Options));
        }
    }
    static byte[] FileRecord(string name, string md5, int size)
    {
        var block = Concat(StringField(1, "chunk-id"), StringField(2, md5), NumberField(4, size), NumberField(5, size));
        return BytesField(1, Concat(StringField(1, name), BytesField(2, block), NumberField(4, size), StringField(5, md5)));
    }
    static byte[] BytesField(int n, byte[] b) => Concat(Varint((ulong)(n * 8 + 2)), LengthPrefixed(b));
    static byte[] StringField(int n, string s) => BytesField(n, Encoding.UTF8.GetBytes(s));
    static byte[] NumberField(int n, int value) => Concat(Varint((ulong)(n * 8)), Varint((ulong)value));
}
