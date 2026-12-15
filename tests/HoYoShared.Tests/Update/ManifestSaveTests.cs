using System.ComponentModel;
using System.Text.Json;
using HoYoShared.Core;

internal static class ManifestSaveTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        bool Rejected(Action action) { try { action(); return false; } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; } }
        string root = Path.Combine(temporaryRoot, "ManifestSaving");
        string path = Path.Combine(root, "Data", "installed.json");
        var entry = new Entry { Name = "Example_Data/StreamingAssets/资源.blk", Size = 3, Md5 = Hashes.Digest([1, 2, 3]),
            Chunks = [new() { Id = "original", Size = 3, CompressedSize = 3, Md5 = Hashes.Digest([1, 2, 3]) }],
            Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        var manifest = new Manifest { Version = "1.0.0", Entries = [entry] };
        Json.WriteIfChanged(path, manifest);
        tests.Check("A missing installed manifest is created with the normal JSON format", File.ReadAllBytes(path).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options)));
        string fingerprint = Native.Stat(path).Fingerprint;
        Json.WriteIfChanged(path, manifest);
        tests.Check("Identical installed manifests keep their file identity and last-write time", Native.Stat(path).Fingerprint == fingerprint);
        foreach (var changed in new[]
        {
            manifest with { Entries = [entry with { Md5 = Hashes.Digest([3, 2, 1]) }] },
            manifest with { Entries = [entry with { Chunks = [entry.Chunks[0] with { Id = "new-layout" }] }] },
            manifest with { Entries = [entry with { Download = entry.Download with { UrlPrefix = "https://new.mihoyo.com" } }] },
            manifest with { Sdk = new() { Version = "2", Md5 = Hashes.Digest([4]), Files = [entry with { Category = "channel-sdk" }] } },
            manifest with { ExcludedFiles = [entry.Name] },
            manifest with { ExcludedCategories = ["voice"] },
            manifest with { CachedManifests = ["new-reference.json"] }
        })
        {
            Json.WriteIfChanged(path, manifest);
            string identity = Native.Stat(path).Id;
            Json.WriteIfChanged(path, changed);
            tests.Check("Same-version changes to complete manifest contents still replace the installed record", Native.Stat(path).Id != identity
                && File.ReadAllBytes(path).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(changed, Json.Options)));
        }
        var large = manifest with { Entries = Enumerable.Range(0, 200).Select(i => entry with { Name = new string('x', 80) + i }).ToList(), CachedManifests = ["tail-a"] };
        Json.WriteIfChanged(path, large);
        fingerprint = Native.Stat(path).Fingerprint;
        Json.WriteIfChanged(path, large);
        tests.Check("Unchanged large manifests are compared across all read buffers without rewriting", new FileInfo(path).Length > 4096 && Native.Stat(path).Fingerprint == fingerprint);
        var tailChanged = large with { CachedManifests = ["tail-b"] };
        Json.WriteIfChanged(path, tailChanged);
        tests.Check("An equal-length change beyond the first buffer cannot be skipped", Native.Stat(path).Fingerprint != fingerprint && Json.Read<Manifest>(path)!.CachedManifests[0] == "tail-b");
        var expected = JsonSerializer.SerializeToUtf8Bytes(tailChanged, Json.Options);
        tests.Check("Late divergence preserves the exact serialized prefix and suffix", File.ReadAllBytes(path).SequenceEqual(expected));
        File.AppendAllText(path, "trailing");
        Json.WriteIfChanged(path, tailChanged);
        tests.Check("Trailing bytes are removed even if the whole serialized prefix matched", File.ReadAllBytes(path).SequenceEqual(expected));
        File.WriteAllBytes(path, expected[..^1]);
        Json.WriteIfChanged(path, tailChanged);
        tests.Check("Truncated JSON is replaced with byte-identical output", File.ReadAllBytes(path).SequenceEqual(expected));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            fingerprint = Native.Stat(path).Fingerprint;
            Json.WriteIfChanged(path, tailChanged);
            tests.Check("An unchanged read-only manifest requires no replacement or attribute changes", Native.Stat(path).Fingerprint == fingerprint && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            tests.Check("A failed replacement preserves the original read-only manifest", Rejected(() => Json.WriteIfChanged(path, large)) && Native.Stat(path).Fingerprint == fingerprint);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
        byte[] retained = File.ReadAllBytes(path);
        using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            tests.Check("An unreadable existing manifest is reported instead of treated as absent", Rejected(() => Json.WriteIfChanged(path, large)));
        using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            tests.Check("A blocked atomic replacement leaves the existing manifest intact", Rejected(() => Json.WriteIfChanged(path, large)));
        tests.Check("Failed manifest writes leave the original bytes and no temporary files", File.ReadAllBytes(path).SequenceEqual(retained) && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any());
        using (var cancelled = new CancellationTokenSource())
        {
            bool stopped = false;
            try { Json.WriteIfChanged(path, new CancelDuringSerialization(cancelled), cancelled.Token); } catch (OperationCanceledException) { stopped = true; }
            tests.Check("Cancellation between serialization and publication preserves the installed manifest", stopped && File.ReadAllBytes(path).SequenceEqual(retained)
                && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any());
        }

        string deep = Path.Combine(root, "LongPath");
        for (int i = 0; i < 7; i++) deep = Path.Combine(deep, "segment-" + i + "-" + new string('x', 70));
        Directory.CreateDirectory(deep);
        string longFile = Path.Combine(deep, "资源.bin"); File.WriteAllBytes(longFile, [1]);
        tests.Check("Native path queries grow beyond the initial buffer without truncation", longFile.Length > 512 && Paths.Equal(Native.FinalPath(@"\\?\" + longFile), longFile));
        tests.Check("Small-buffer native path queries preserve short paths", Paths.Equal(Native.FinalPath(path), path));
        bool missing = false;
        try { Native.FinalPath(Path.Combine(root, "absent")); } catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { missing = true; }
        tests.Check("Native path query failures retain their original error codes", missing);

        var settings = TestFixtures.Workspace(Path.Combine(root, "Integration"), "genshin", "cn");
        Directory.CreateDirectory(settings.ClientDirectory("cn"));
        File.WriteAllText(Path.Combine(settings.ClientDirectory("cn"), "config.ini"), "[General]\ngame_version=0.0.0\n");
        using var source = new Source(settings.Game, manifest with { Entries = [entry with { Name = settings.Game.Client("cn").DataDirectory + "/StreamingAssets/common.blk" }] });
        using var engine = new Engine(settings, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
        engine.Update().GetAwaiter().GetResult();
        string legacy = Path.Combine(settings.DataDir, "hashes.json");
        File.WriteAllText(legacy, "legacy");
        using (var unused = new Hashes(settings.DataDir)) { }
        tests.Check("Opening the verification cache leaves unrelated historical files untouched", File.ReadAllText(legacy) == "legacy");
        string installed = settings.Layout.Manifest("cn");
        fingerprint = Native.Stat(installed).Fingerprint;
        engine.Update().GetAwaiter().GetResult();
        tests.Check("A complete no-op update leaves the installed manifest untouched", Native.Stat(installed).Fingerprint == fingerprint && source.Downloads == 1);
        source.Manifest = source.Manifest with { Entries = [source.Manifest.Entries[0] with { Download = new() { UrlPrefix = "https://changed.mihoyo.com" } }] };
        engine.Update().GetAwaiter().GetResult();
        tests.Check("A no-download update still saves changed metadata at the same game version", Native.Stat(installed).Fingerprint != fingerprint
            && Json.Read<Manifest>(installed)!.Entries[0].Download.UrlPrefix == "https://changed.mihoyo.com" && source.Downloads == 1);
        return tests.Passed;
    }
    sealed class CancelDuringSerialization(CancellationTokenSource cancellation)
    {
        public string Value { get { cancellation.Cancel(); return "changed"; } }
    }
    sealed class Source(GameDefinition game, Manifest manifest) : Official(game)
    {
        public Manifest Manifest { get; set; } = manifest;
        public int Downloads;
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(Manifest);
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) { Downloads++; return Task.FromResult<byte[]>([1, 2, 3]); }
    }
}
