using System.Text;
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
        byte[] cm = Concat(StringField(1, "chunk-id"), StringField(2, md5), NumberField(4, (ulong)bytes.Length), NumberField(5, (ulong)bytes.Length));
        byte[] em = Concat(StringField(1, entry.Name), BytesField(2, cm), NumberField(4, (ulong)bytes.Length), StringField(5, md5));
        byte[] wire = BytesField(1, em);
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
        return tests.Passed;
    }

    sealed class CachedSource(GameDefinition game, byte[] bytes) : Official(game)
    {
        public int Downloads;
        public override Task<byte[]> Get(string url, int limit, CancellationToken ct)
        {
            if (url.EndsWith("/payload")) { Downloads++; return Task.FromResult(bytes); }
            object data = url.Contains("getGameBranches") ? new
            {
                game_branches = new[] { new { game = new { id = "1Z8W5NHUQb" }, main = new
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
            return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { retcode = 0, data }, Json.Options));
        }
    }
    static byte[] BytesField(int n, byte[] b) => Concat(Varint((ulong)(n * 8 + 2)), Varint((ulong)b.Length), b);
    static byte[] StringField(int n, string s) => BytesField(n, Encoding.UTF8.GetBytes(s));
    static byte[] NumberField(int n, ulong value) => Concat(Varint((ulong)(n * 8)), Varint(value));
}
