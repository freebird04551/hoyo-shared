using System.ComponentModel;

internal static class ManifestSaveTests
{
    public static async Task RunAsync(TestRun tests)
    {
        static bool Rejected(Action action) => TestRun.FailsWith(action, error => error is IOException or UnauthorizedAccessException);
        string root = tests.PathFor("ManifestSaving");
        string path = Path.Combine(root, "Data", "installed.json");
        var entry = TestFixtures.FileEntry("Example_Data/StreamingAssets/资源.blk", [1, 2, 3], chunkId: "original");
        var manifest = new Manifest { Version = "1.0.0", Entries = [entry] };
        var compact = new JsonSerializerOptions(Json.Options) { WriteIndented = false };
        var (staged, missingDigest) = Json.Compare(path, manifest, default);
        tests.Check("Estimating a new manifest leaves the workspace untouched", !Directory.Exists(root) && staged > 0 && missingDigest == null);
        var created = Json.WriteIfChanged(path, manifest);
        tests.Check("A missing installed manifest uses compact JSON", File.ReadAllBytes(path).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(manifest, compact)));
        tests.Check("An unchanged manifest needs no scratch space",
            staged == new FileInfo(path).Length && Json.Compare(path, manifest, default) is (0, not null));
        string fingerprint = Native.Stat(path).Fingerprint;
        tests.Check("Only a changed manifest reports a replacement", created.Replaced && Json.WriteIfChanged(path, manifest) == (created.Digest, false));
        tests.Check("Identical installed manifests keep their file identity and last-write time", Native.Stat(path).Fingerprint == fingerprint);
        var workspace = TestFixtures.Workspace(Path.Combine(root, "saving"), "genshin", "cn");
        var catalog = new ManifestCatalog(workspace, new Dictionary<string, Manifest> { ["cn"] = manifest });
        string estimatedPath = workspace.Layout.Manifest("cn");
        Directory.CreateDirectory(Path.GetDirectoryName(estimatedPath)!);
        var indentedBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options);
        File.WriteAllBytes(estimatedPath, indentedBytes);
        tests.Check("Indented manifests remain readable and the estimated size matches the compact replacement",
            Json.Read<Manifest>(estimatedPath)!.Version == manifest.Version && indentedBytes.Length > staged && catalog.PlanSaves(1) == staged);
        tests.Check("A late disk shortage preserves the old manifest without staging a replacement",
            await TestRun.FailsWithAsync<IOException>(() => catalog.SaveAsync("cn", () => staged - 1))
            && File.ReadAllBytes(estimatedPath).SequenceEqual(indentedBytes) && !Directory.EnumerateFiles(workspace.DataDir, "*.tmp", SearchOption.AllDirectories).Any());
        var saved = await catalog.SaveAsync("cn");
        tests.Check("A matching manifest needs no free space even without a save plan",
            await new ManifestCatalog(workspace, catalog.Manifests).SaveAsync("cn", () => 0) == (saved.Digest, false));
        tests.Check("An unchanged low-space estimate preserves the exact digest and skips publication",
            catalog.PlanSaves(1) == 0 && await catalog.SaveAsync("cn") == (saved.Digest, false));
        tests.Check("Recheck an estimated manifest before skipping its save", catalog.PlanSaves(1) == 0);
        File.WriteAllText(estimatedPath, File.ReadAllText(estimatedPath).Replace("1.0.0", "2.0.0"));
        tests.Check("A same-size external edit after estimation is replaced with the desired bytes",
            saved.Replaced && await catalog.SaveAsync("cn") == saved && File.ReadAllBytes(estimatedPath).SequenceEqual(File.ReadAllBytes(path)));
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
            var (bytes, digest) = Json.Compare(path, changed, default);
            Json.WriteIfChanged(path, changed);
            tests.Check("Same-version changes to complete manifest contents still replace the installed record", Native.Stat(path).Id != identity && digest == null && bytes == new FileInfo(path).Length
                && File.ReadAllBytes(path).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(changed, compact)));
        }
        var large = manifest with { Entries = Enumerable.Range(0, 200).Select(i => entry with { Name = new string('x', 80) + i }).ToList(), CachedManifests = ["tail-a"] };
        fingerprint = Native.Stat(path).Fingerprint;
        var early = large with { Version = "2.0.0", CachedManifests = [new string('z', 150000)] };
        tests.Check("An early mismatch still counts all serialized bytes without replacing the original",
            Json.Compare(path, early, default) == (JsonSerializer.SerializeToUtf8Bytes(early, compact).LongLength, (string?)null)
            && Native.Stat(path).Fingerprint == fingerprint);
        string signature = Json.WriteIfChanged(path, large).Digest;
        fingerprint = Native.Stat(path).Fingerprint;
        tests.Check("Cleanup uses the complete manifest digest on creation and identical comparison",
            signature == Json.WriteIfChanged(path, large).Digest && signature == Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));
        tests.Check("Unchanged large manifests are compared across all read buffers without rewriting", new FileInfo(path).Length > 4096 && Native.Stat(path).Fingerprint == fingerprint);
        var tailChanged = large with { CachedManifests = ["tail-b"] };
        tests.Check("Changes beyond the first buffer invalidate cleanup coverage", signature != Json.WriteIfChanged(path, tailChanged).Digest);
        tests.Check("An equal-length change beyond the first buffer cannot be skipped", Native.Stat(path).Fingerprint != fingerprint && Json.Read<Manifest>(path)!.CachedManifests[0] == "tail-b");
        var expected = JsonSerializer.SerializeToUtf8Bytes(tailChanged, compact);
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
            bool stopped = TestRun.FailsWith<OperationCanceledException>(() =>
                Json.WriteIfChanged(path, new CancelDuringSerialization(cancelled), cancelled.Token));
            tests.Check("Cancellation between serialization and publication preserves the installed manifest", stopped && File.ReadAllBytes(path).SequenceEqual(retained)
                && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any());
        }

        var cancelledRead = new CancellationToken(true);
        tests.Check("Cancellation stops installed manifest reads and chunk validation",
            TestRun.FailsWith<OperationCanceledException>(() => Manifest.ReadInstalled(workspace, "cn", cancelledRead)) &&
            TestRun.FailsWith<OperationCanceledException>(() => ManifestParser.Validate(entry, cancelledRead)));

        string deep = Path.Combine(root, "LongPath");
        for (int i = 0; i < 7; i++) deep = Path.Combine(deep, "segment-" + i + "-" + new string('x', 70));
        Directory.CreateDirectory(deep);
        string longFile = Path.Combine(deep, "资源.bin"); File.WriteAllBytes(longFile, [1]);
        tests.Check("Native path queries grow beyond the initial buffer without truncation", longFile.Length > 512 && Paths.Equal(Native.FinalPath(@"\\?\" + longFile), longFile));
        tests.Check("Small-buffer native path queries preserve short paths", Paths.Equal(Native.FinalPath(path), path));
        foreach (int length in new[] { 259, 260, 263 })
        {
            // The temporary suffix is a dot, a 32-digit GUID and ".copy".
            string target = Path.Combine(root, "index").PadRight(length - 38, 'x');
            Native.Copy(path, target);
            tests.Check($"Native copy publishes through a {length}-character temporary path",
                File.ReadAllBytes(target).SequenceEqual(retained) && !Directory.EnumerateFiles(root, "*.copy").Any());
        }
        string linked = Path.Combine(deep, "linked.bin");
        Native.Link(path, linked);
        using (var stop = new CancellationTokenSource())
            tests.Check("Cancelling a long-path copy preserves the linked destination and removes its temporary file",
                TestRun.FailsWith<OperationCanceledException>(() => Native.Copy(longFile, linked, stop.Token, (_, _) => stop.Cancel()))
                && Native.Stat(linked).Id == Native.Stat(path).Id && !Directory.EnumerateFiles(deep, "*.copy").Any());
        Native.Copy(longFile, linked);
        tests.Check("Retrying a long-path copy replaces only the requested link",
            Native.Stat(linked).Links == 1 && File.ReadAllBytes(linked).SequenceEqual(File.ReadAllBytes(longFile))
            && File.ReadAllBytes(path).SequenceEqual(retained));
        using (var buffered = Native.TryOpenReadFile(longFile))
        using (var direct = Native.OpenDirectFile(longFile))
            tests.Check("Long paths resolve to the same identity for metadata, buffered and direct reads",
                buffered != null && !Native.IsReparsePoint(longFile, out bool exists) && exists
                && Native.TryStamp(longFile, confirmPath: true) is { } stamp
                && Native.Stamp(buffered).Id == stamp.Id && Native.Stamp(direct).Id == stamp.Id);
        Paths.DeleteTree(Path.Combine(root, "LongPath"), root);
        tests.Check("Guarded cleanup supports ordinary paths longer than MAX_PATH", !Directory.Exists(Path.Combine(root, "LongPath")));
        tests.Check("Native path query failures retain their original error codes",
            TestRun.FailsWith(() => Native.FinalPath(Path.Combine(root, "absent")), e => e is Win32Exception { NativeErrorCode: 2 or 3 }));

        var settings = TestFixtures.Workspace(Path.Combine(root, "Integration"), "genshin", "cn");
        TestFixtures.InitializeClients(settings, "0.0.0");
        string runtime = Path.Combine(settings.ClientDirectory("cn"), Path.GetRelativePath(root, longFile));
        FixtureBytes.Write(runtime, "runtime");
        var client = manifest with { Entries = [entry with { Name = settings.Game.Client("cn").DataDirectory + "/StreamingAssets/common.blk" },
            TestFixtures.InstallProgram(settings)] };
        var source = new MultiGameOfficial(settings.Game, new() { ["cn"] = client }, new() { ["original"] = [1, 2, 3] });
        using var engine = TestFixtures.CreateIdleEngine(settings, source);
        await engine.Update();
        tests.Check("Untracked long paths remain in place during update",
            File.ReadAllText(runtime) == "runtime" && !File.Exists(settings.Layout.TransactionFile)
            && !Directory.Exists(Path.Combine(settings.Root, "Backups")));
        string legacy = Path.Combine(settings.DataDir, "hashes.json");
        File.WriteAllText(legacy, "legacy");
        using (var unused = new Hashes(settings.DataDir)) { }
        tests.Check("Opening the verification cache leaves unrelated historical files untouched", File.ReadAllText(legacy) == "legacy");
        string installed = settings.Layout.Manifest("cn");
        fingerprint = Native.Stat(installed).Fingerprint;
        await engine.Update();
        tests.Check("A complete no-op update leaves the installed manifest untouched", Native.Stat(installed).Fingerprint == fingerprint && source.Requests.Count == 1);
        client.Entries[0] = client.Entries[0] with { Download = new() { UrlPrefix = "https://changed.mihoyo.com" } };
        await engine.Update();
        tests.Check("A no-download update still saves changed metadata at the same game version", Native.Stat(installed).Fingerprint != fingerprint
            && Json.Read<Manifest>(installed)!.Entries[0].Download.UrlPrefix == "https://changed.mihoyo.com" && source.Requests.Count == 1);
    }
    sealed class CancelDuringSerialization(CancellationTokenSource cancellation)
    {
        public string Value { get { cancellation.Cancel(); return "changed"; } }
    }
}
