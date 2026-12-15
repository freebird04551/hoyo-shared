using System.Text;
using ZstdSharp;
using static FixtureBytes;
using HoYoShared.Core;
using static TestRun;

internal static class ManifestProtocolTests
{
    public static int Run(string root)
    {
        var tests = new TestRun();
        tests.Run("Varint overflow", () => Throws(() => { int p = 0; BinaryData.Varint(Enumerable.Repeat((byte)255, 10).ToArray(), ref p); }));
        foreach (string bad in new[] { "../escape", "/root", "C:/file", "a/../b", "a/./b", "a//b", "a:ads", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b" })
            tests.Run("Reject path " + bad, () => Throws(() => Paths.Safe(root, bad)));
        tests.Check("Safe Unicode path", Paths.Inside(Paths.Safe(root, "YuanShen_Data/截图/a.blk"), root));
        tests.Check("Canonical nonexistent path", Paths.Equal(Paths.Canonical(Path.Combine(root, "new", "path")), Path.Combine(root, "new", "path")));
        foreach (string u in new[] { "http://autopatchcn.yuanshen.com/a", "https://mihoyo.com.attacker.invalid/a", "https://user@mihoyo.com/a", "https://example.org/a" })
            tests.Run("Reject URL " + u, () => Throws(() => Official.ValidateUrl(new Uri(u))));
        tests.Run("Allow official CDN", () => Official.ValidateUrl(new Uri("https://autopatchcn.yuanshen.com/a")));
        var genshin = GameCatalog.Get("genshin");
        var (bytes, entry) = TestFixtures.LocalResource();
        string md5 = entry.Md5;
        var chunk = entry.Chunks.Single();
        byte[] cm = Concat(StringField(1, "chunk-id"), StringField(2, md5), NumberField(4, (ulong)bytes.Length), NumberField(5, (ulong)bytes.Length));
        byte[] em = Concat(StringField(1, entry.Name), BytesField(2, cm), NumberField(4, (ulong)bytes.Length), StringField(5, md5));
        tests.Run("Parse real protobuf field layout", () => { var e = ManifestParser.Parse(BytesField(1, em)).Single(); Assert(e.Name == entry.Name && e.Chunks[0].Id == "chunk-id" && e.Chunks[0].Md5 == md5 && e.Size == bytes.Length); });
        string cache = Path.Combine(root, "ProtocolCache");
        byte[] wire = BytesField(1, em);
        using (var source = new CachedSource(genshin, wire))
        {
            Manifest Read() => source.Metadata("cn", [], cache, default).GetAwaiter().GetResult();
            string path = Path.Combine(cache, Read().CachedManifests.Single());
            tests.Check("Official bytes are revalidated and reused from disk", Read().Entries.Single().Name == entry.Name && source.Downloads == 1);
            File.WriteAllText(path, "[]");
            tests.Check("An empty category cache is replaced from the official source", Read().Entries.Count == 1 && source.Downloads == 2);
            Json.Write(path, new byte[wire.Length]);
            tests.Check("A same-length invalid cached category is redownloaded", Read().Entries.Count == 1 && source.Downloads == 3);
        }
        tests.Run("Reject incomplete protobuf", () => Throws(() => ManifestParser.Fields([10, 255])));
        tests.Run("Reject uncovered file", () => Throws(() => ManifestParser.Validate(entry with { Size = bytes.Length + 1 })));
        tests.Run("Reject overlapping chunks", () => Throws(() => ManifestParser.Validate(entry with { Chunks = [chunk, chunk] })));
        tests.Run("Reject oversized chunks", () => Throws(() => ManifestParser.Validate(entry with { Chunks = [chunk with { Size = 70 * 1024 * 1024 }] })));
        tests.Check("Static assets only", genshin.CanShare(entry) && !genshin.CanShare(entry with { Name = "GenshinImpact.exe" }) && !genshin.CanShare(entry with { Name = "GenshinImpact_Data/Persistent/a.blk" }));
        var national = entry with
        {
            Name = entry.Name.Replace("GenshinImpact_Data", "YuanShen_Data"),
            Chunks = [chunk with { Id = "cn-id" }]
        };
        var wanted = new HashSet<(string, int)> { (md5, bytes.Length) };
        var unrelated = TestFixtures.FileEntry("other.bin", [9, 8, 7], "https://fixture.mihoyo.com");
        var providers = ResourcePreparation.Providers(new() { Entries = [national, entry, unrelated] }, wanted);
        tests.Check("CN chunk provider identity", providers[(md5, bytes.Length)].Item2.Id == "cn-id");
        tests.Check("Chunk providers exclude unrequested blocks", wanted.SetEquals(providers.Keys));
        using (var compressor = new Compressor())
        {
            byte[] compressed = compressor.Wrap(bytes).ToArray();
            tests.Check("Zstandard decompression", Official.Decode(compressed, new() { Compression = 1 }, bytes.Length).SequenceEqual(bytes));
            tests.Run("Decompression size bound", () => Throws(() => Official.Decode(bytes, new() { Compression = 0 }, bytes.Length + 1)));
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
