using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ZstdSharp;
using static FixtureBytes;
using HoYoShared.Core;
using static TestRun;

internal static class ManifestProtocolTests
{
    public static async Task<int> RunAsync(string root)
    {
        var tests = new TestRun();
        tests.Check("Varint overflow", FailsWith(() => { int p = 0; BinaryData.Varint(Enumerable.Repeat((byte)255, 10).ToArray(), ref p); }));
        foreach (string bad in new[] { "../escape", "/root", "C:/file", "a/../b", "a/./b", "a//b", "a:ads", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b" })
            tests.Check("Reject path " + bad, FailsWith(() => Paths.Safe(root, bad)));
        tests.Check("Safe Unicode path", Paths.Inside(Paths.Safe(root, "YuanShen_Data/截图/a.blk"), root));
        tests.Check("Canonical nonexistent path", Paths.Equal(Paths.Canonical(Path.Combine(root, "new", "path")), Path.Combine(root, "new", "path")));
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
        string cache = Path.Combine(root, "ProtocolCache");
        using (var source = new CachedSource(genshin, wire))
        {
            Task<Manifest> Read() => source.Metadata("cn", [], cache, default);
            string path = Path.Combine(cache, (await Read()).CachedManifests.Single());
            tests.Check("Official bytes are revalidated and reused from disk", (await Read()).Entries.Single().Name == entry.Name && source.Downloads == 1);
            File.WriteAllText(path, "[]");
            tests.Check("An empty category cache is replaced from the official source", (await Read()).Entries.Count == 1 && source.Downloads == 2);
            Json.Write(path, new byte[wire.Length]);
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
        var wanted = new HashSet<(string, int)> { (md5, bytes.Length) };
        var providers = ResourcePreparation.Providers(manifest, wanted);
        tests.Check("CN chunk provider identity", providers[(md5, bytes.Length)].Item2.Id == "cn-id");
        tests.Check("Chunk providers exclude unrequested blocks", wanted.SetEquals(providers.Keys));
        wanted.UnionWith([(md5, bytes.Length + 1), (other.Md5, (int)other.Size)]);
        providers = ResourcePreparation.Providers(manifest, wanted);
        tests.Check("Partial matches keep the first source and find later blocks", providers.Count == 2 && providers[(md5, bytes.Length)].Item2.Id == "cn-id");
        using (var compressor = new Compressor())
        {
            byte[] compressed = compressor.Wrap(bytes).ToArray();
            tests.Check("Zstandard decompression", Official.Decode(compressed, new() { Compression = 1 }, bytes.Length).SequenceEqual(bytes));
            tests.Check("Decompression size bound", FailsWith(() => Official.Decode(bytes, new() { Compression = 0 }, bytes.Length + 1)));
        }
        await LauncherPlugins(root, tests);
        return tests.Passed;
    }

    static async Task LauncherPlugins(string root, TestRun tests)
    {
        var ws = TestFixtures.Workspace(Path.Combine(root, "LauncherPlugin"), "zzz", "cn");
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
        foreach (var channel in new[] { cn with { Biz = "nap_global" }, ws.Game.Client("global") })
        {
            source.PluginChannel = channel;
            tests.Check("An unrelated plugin response cannot revert an installed channel file",
                await FailsWithAsync<InvalidDataException>(engine.Update) && !File.Exists(ws.Layout.TransactionFile) && Native.Stat(dll).Id == original);
        }
        source.PluginChannel = cn;
        source.Plugins = [Package(command: null)];
        tests.Check("A malformed plugin command cannot silently select the base file",
            await FailsWithAsync<InvalidDataException>(engine.Update) && !File.Exists(ws.Layout.TransactionFile) && Native.Stat(dll).Id == original);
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
        File.WriteAllBytes(dll, baseline);
        File.WriteAllBytes(Path.Combine(ws.CacheDir, WorkspaceLayout.SdkFolder, archiveMd5, "UnityPlayer.dll"), baseline);
        int downloads = source.Archives;
        await engine.Update();
        tests.Check("A damaged plugin cache is rebuilt from the verified archive",
            source.Archives == downloads && File.ReadAllBytes(dll).SequenceEqual(plugin));
    }

    sealed class CachedSource(GameDefinition game, byte[] bytes) : Official(game)
    {
        readonly ClientInfo client = game.Client("cn");
        public ClientInfo PluginChannel = game.Client("cn");
        public int Downloads, Archives;
        public object[] Plugins = [];
        public byte[] Archive = [];
        public override Task<byte[]> Get(string url, int limit, CancellationToken ct)
        {
            if (url.EndsWith("/payload")) { Downloads++; return Task.FromResult(bytes); }
            if (url.EndsWith("/plugin.zip")) { Archives++; return Task.FromResult(Archive); }
            var target = new { id = client.GameId, biz = client.Biz };
            object data = url.Contains("getGamePlugins") ? new
            {
                plugin_releases = Plugins.Length == 0 ? [] : new[] { new { game = new { id = "other", biz = client.Biz }, plugins = Plugins },
                    new { game = new { id = PluginChannel.GameId, biz = PluginChannel.Biz }, plugins = Plugins } }
            } : url.Contains("getGameBranches") ? new
            {
                game_branches = new[] { new { game = target, main = new
                {
                    tag = "1", branch = "main", package_id = "1", password = "fixture",
                    categories = new[] { new { matching_field = "game", type = "CATEGORY_TYPE_RESOURCE", scenarios = new[] { "CATEGORY_SCENARIO_FULL" } } }
                } } }
            } : new
            {
                tag = "1", manifests = new[] { new { matching_field = "game", chunk_download = new Download(),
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
