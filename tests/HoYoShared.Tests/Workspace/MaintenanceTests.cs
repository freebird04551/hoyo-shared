using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HoYoShared.Core;

internal static class MaintenanceTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Action check) { check(); passed++; Console.WriteLine("PASS " + name); }
        static void Assert(bool condition) { if (!condition) throw new Exception("Maintenance assertion failed"); }
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { return true; }
        }
        string root = Path.Combine(temporaryRoot, "Maintenance");
        Workspace SettingsAt(string name) => Workspace.Create(Path.Combine(root, name), "genshin",
            [new("cn", Path.Combine(root, name, "CN")), new("global", Path.Combine(root, name, "Global"))]);
        void Update(Workspace settings, Source source)
        {
            using var engine = new Engine(settings, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
            engine.Update().GetAwaiter().GetResult();
        }
        using var source = new Source();
        var settings = SettingsAt("Guard");
        Update(settings, source);
        string cnAsset = Paths.Safe(settings.ClientDirectory("cn"), source.Asset("cn").Name);
        string globalAsset = Paths.Safe(settings.ClientDirectory("global"), source.Asset("global").Name);
        Native.Copy(cnAsset, globalAsset);
        string separateId = Native.Stat(globalAsset).Id;
        bool active = false;
        using (var engine = new Engine(settings, message => { if (message.StartsWith("核对本地资源与官方清单")) active = true; }, source: source)
        { Context = { IdleCheck = () => { if (active) throw new IOException("fixture game started"); } } })
            Test("A game started during verification prevents same-version relinking", () => Assert(Rejected(() => engine.Update().GetAwaiter().GetResult())
                && Native.Stat(globalAsset).Id == separateId && Native.Stat(cnAsset).Id != separateId));

        var upgrade = SettingsAt("UpgradeGuard");
        Update(upgrade, source);
        using var newer = new Source("2.0.0");
        active = false;
        using (var engine = new Engine(upgrade, _ => { }, source: newer)
        {
            Context = {
                IdleCheck = () => { if (active) throw new IOException("fixture launcher started"); },
                TransactionBoundary = phase => { if (phase == "prepared") active = true; }
            }
        })
            Test("A launcher started while preparing an update prevents directory switching", () => Assert(Rejected(() => engine.Update().GetAwaiter().GetResult())
                && upgrade.Clients.All(x => Paths.Version(x.Directory) == "1.0.0") && File.Exists(upgrade.Layout.TransactionFile)));

        var alternate = new Workspace(Path.Combine(root, "OtherWorkspace"), settings.Config);
        using (WorkspaceLease.Acquire(settings))
        {
            Test("Different resource directories cannot process the same client concurrently", () => Assert(Rejected(() => { using var lease = WorkspaceLease.Acquire(alternate); })));
            Test("Independent client directories can be processed concurrently", () => { using var lease = WorkspaceLease.Acquire(upgrade); });
        }
        Test("Directory leases are released after a failed overlapping acquisition", () => { using var lease = WorkspaceLease.Acquire(alternate); });

        string index = Path.Combine(root, "Index", "library.json");
        Json.Write(index, new GameLibrary());
        var first = SettingsAt("FirstSave");
        File.SetAttributes(index, FileAttributes.ReadOnly);
        try
        {
            Test("Failure to register a new workspace never leaves an unregistered configuration", () => Assert(Rejected(() => Library.Save(first, index))
                && !File.Exists(first.Layout.ConfigFile) && Json.Read<GameLibrary>(index)!.Workspaces.Count == 0));
        }
        finally { File.SetAttributes(index, FileAttributes.Normal); }
        Library.Save(first, index);
        string config = first.Layout.ConfigFile, savedIndex = File.ReadAllText(index), savedConfig = File.ReadAllText(config);
        File.SetAttributes(config, FileAttributes.ReadOnly);
        try
        {
            Test("A failed configuration replacement restores the previous index and settings", () => Assert(Rejected(() => Library.Save(new Workspace(first.Root, first.Config with { Languages = ["en-us"] }), index))
                && File.ReadAllText(index) == savedIndex && File.ReadAllText(config) == savedConfig));
        }
        finally { File.SetAttributes(config, FileAttributes.Normal); }
        var competing = new Workspace(Path.Combine(root, "Competing"), first.Config);
        Test("A second workspace cannot register clients already owned by another workspace", () => Assert(Rejected(() => Library.Save(competing, index))
            && !File.Exists(competing.Layout.ConfigFile)));

        var nested = TestFixtures.Workspace(Path.Combine(first.Root, "Nested"), first.GameId, "cn");
        Test("A separate workspace cannot be created inside another registered root", () =>
            Assert(Rejected(() => Library.Save(nested, index)) && !File.Exists(nested.Layout.ConfigFile) && File.ReadAllText(index) == savedIndex));

        var reuse = SettingsAt("SpaceReuse");
        source.Install(reuse, "cn");
        long estimated = -1;
        long executable = source.Manifest("global").Entries[0].Size;
        using (var engine = new Engine(reuse, _ => { }, source: source)
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, AvailableSpace = () => Preflight.Reserve + executable * 2 } })
            Test("A missing client needs space only for unique files when its resources can be linked", () =>
            {
                engine.Update().GetAwaiter().GetResult();
                Assert(estimated == executable && Native.Stat(Paths.Safe(reuse.ClientDirectory("cn"), source.Asset("cn").Name)).Id
                    == Native.Stat(Paths.Safe(reuse.ClientDirectory("global"), source.Asset("global").Name)).Id);
            });
        var empty = SettingsAt("SpaceEmpty");
        using (var engine = new Engine(empty, _ => { }, source: source)
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, AvailableSpace = () => long.MaxValue } })
            Test("Space estimation counts a missing common resource and downloaded chunks once", () =>
            {
                engine.Update().GetAwaiter().GetResult();
                long unique = source.Manifest("cn").Entries[0].Size + executable;
                Assert(estimated == source.Asset("cn").Size + unique);
            });

        var resume = SettingsAt("Resume");
        source.Install(resume, "cn");
        string runtime = Path.Combine(resume.ClientDirectory("cn"), "UserData", "prefs.txt");
        Write(runtime, "old preferences");
        using (var cancellation = new CancellationTokenSource())
        using (var engine = new Engine(resume, _ => { }, cancellation.Token, newer)
        { Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == "prepared") cancellation.Cancel(); } } })
            Test("Cancelling preparation retains an owned resumable stage and the original client", () => Assert(Rejected(() => engine.Update().GetAwaiter().GetResult())
                && Paths.Version(resume.ClientDirectory("cn")) == "1.0.0" && File.Exists(resume.Layout.TransactionFile)));
        string stage = resume.Layout.Stage("cn");
        string stagedExecutable = Paths.Safe(stage, newer.Manifest("cn").Entries[0].Name);
        string stageId = Native.Stat(stagedExecutable).Id;
        Write(runtime, "new preferences");
        string obsolete = Path.Combine(stage, "obsolete.bin");
        Write(obsolete, "obsolete prepared file");
        File.SetAttributes(obsolete, FileAttributes.ReadOnly);
        Update(resume, newer);
        Test("Resuming reuses verified prepared files without replacing their file identities", () => Assert(Native.Stat(Paths.Safe(resume.ClientDirectory("cn"), newer.Manifest("cn").Entries[0].Name)).Id == stageId));
        Test("Resuming refreshes runtime data and removes only obsolete owned stage files", () => Assert(File.ReadAllText(runtime) == "new preferences"
            && !File.Exists(Path.Combine(resume.ClientDirectory("cn"), "obsolete.bin")) && resume.Clients.All(x => Paths.Version(x.Directory) == "2.0.0")));

        var damaged = SettingsAt("DamagedStage");
        using (var cancellation = new CancellationTokenSource())
        using (var engine = new Engine(damaged, _ => { }, cancellation.Token, source)
        { Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == "prepared") cancellation.Cancel(); } } })
            Assert(Rejected(() => engine.Update().GetAwaiter().GetResult()));
        string damagedExe = Paths.Safe(damaged.Layout.Stage("cn"), source.Manifest("cn").Entries[0].Name);
        File.WriteAllBytes(damagedExe, new byte[source.Manifest("cn").Entries[0].Size]);
        File.SetAttributes(damagedExe, FileAttributes.ReadOnly);
        Test("A corrupt read-only prepared file is rebuilt instead of blindly reused", () =>
        {
            Update(damaged, source);
            Assert(Hashes.Digest(Paths.Safe(damaged.ClientDirectory("cn"), source.Manifest("cn").Entries[0].Name)) == source.Manifest("cn").Entries[0].Md5);
        });

        string hashData = Path.Combine(root, "Hashes"), hashPath = Path.Combine(hashData, "verification.db");
        string liveFile = Path.Combine(root, "live.bin"), deletedFile = Path.Combine(root, "deleted.bin");
        Write(liveFile, "live fingerprint"); Write(deletedFile, "deleted fingerprint");
        Entry Of(string path) => new() { Name = Path.GetFileName(path), Size = new FileInfo(path).Length, Md5 = Hashes.Digest(path) };
        Write(hashPath, "{invalid json");
        Test("Unidentifiable cache content is never deleted", () =>
        {
            using var hashes = new Hashes(hashData);
            Assert(Rejected(() => hashes.Matches(liveFile, Of(liveFile))) && File.ReadAllText(hashPath) == "{invalid json");
        });
        File.Delete(hashPath);
        Test("A missing hash cache is rebuilt from actual files", () =>
        {
            using (var hashes = new Hashes(hashData)) Assert(hashes.Matches(liveFile, Of(liveFile)));
            Assert(PhysicalHashes.Read(hashPath).Count == 1);
        });
        Test("Hash-cache pruning retains current fingerprints and removes deleted file records", () =>
        {
            using (var hashes = new Hashes(hashData))
            {
                Assert(hashes.Matches(deletedFile, Of(deletedFile)));
                File.Delete(deletedFile); hashes.Keep([liveFile]);
            }
            Assert(PhysicalHashes.Read(hashPath).Keys.SequenceEqual([Native.Stat(liveFile).Fingerprint]));
        });
        // Preserve ownership and schema in the header, damage only the b-tree.
        using (var file = File.OpenWrite(hashPath)) { file.Position = 100; file.WriteByte(0xff); }
        Test("A corrupted index is replaced only when actual content is verified", () =>
        {
            using (var hashes = new Hashes(hashData)) Assert(hashes.Matches(liveFile, Of(liveFile)));
            Assert(PhysicalHashes.Read(hashPath).Count == 1 && File.ReadAllText(liveFile) == "live fingerprint");
        });

        byte[] sdkArchive = SdkArchive();
        var sdk = new ChannelSdk { Version = "1.0.0", Md5 = Hashes.Digest(sdkArchive), Size = sdkArchive.Length, Url = "https://fixture.mihoyo.com/sdk.zip" };
        source.Data["sdk.zip"] = sdkArchive;
        foreach (ChannelSdk? damagedPackage in new ChannelSdk?[] { null, sdk with { Files = null! } })
        {
            string cache = Path.Combine(root, "SdkRepair", Guid.NewGuid().ToString("N"));
            string sdkRoot = Path.Combine(cache, "sdk", sdk.Md5);
            Json.Write(Path.Combine(sdkRoot, ".hoyo-sdk-cache.json"), new SdkCacheMarker("HoYoSharedSdk", damagedPackage!, "genshin"));
            Test("An owned SDK marker with a missing package or file list is safely rebuilt", () =>
            {
                var resolved = new SdkPackageCache(source, cache, GameCatalog.Get("genshin")).Resolve(new() { Sdk = sdk }, _ => { }, default).GetAwaiter().GetResult();
                Assert(resolved.Sdk!.Files.Count == 2 && Hashes.Digest(Path.Combine(cache, "sdk", sdk.Md5 + ".zip")) == sdk.Md5);
            });
        }
        var cacheSettings = SettingsAt("CacheCleanup");
        string packages = Path.Combine(cacheSettings.CacheDir, "sdk");
        string oldHash = Hashes.Digest(Encoding.UTF8.GetBytes("old SDK")), foreignHash = Hashes.Digest(Encoding.UTF8.GetBytes("foreign SDK"));
        void Package(string hash, string game)
        {
            Write(Path.Combine(packages, hash, "payload.bin"), "fixture package");
            Json.Write(Path.Combine(packages, hash, ".hoyo-sdk-cache.json"), new SdkCacheMarker("HoYoSharedSdk", sdk with { Md5 = hash }, game));
            Write(Path.Combine(packages, hash + ".zip"), "fixture archive");
        }
        Package(oldHash, "genshin"); Package(sdk.Md5, "genshin"); Package(foreignHash, "starrail");
        string manifestDir = Path.Combine(cacheSettings.DataDir, "manifests");
        string current = "manifest-cn-" + new string('a', 32) + ".json", old = "manifest-cn-" + new string('b', 32) + ".json";
        foreach (string name in new[] { current, old, "installed-cn.json", "notes.txt" }) Write(Path.Combine(manifestDir, name), name);
        string chunkPath = Path.Combine(cacheSettings.CacheDir, "chunks", new string('c', 32) + ".chunk");
        Write(chunkPath, "stale chunk");
        var installed = new Manifest { Sdk = sdk, CachedManifests = [current] };
        CacheMaintenance.Run(cacheSettings, [installed], true, default, _ => { });
        Test("Cache cleanup removes obsolete owned SDK packages, archives and chunks", () => Assert(!Directory.Exists(Path.Combine(packages, oldHash))
            && !File.Exists(Path.Combine(packages, oldHash + ".zip")) && !File.Exists(chunkPath)));
        Test("Cache cleanup preserves active SDK packages and files with foreign ownership", () => Assert(Directory.Exists(Path.Combine(packages, sdk.Md5))
            && File.Exists(Path.Combine(packages, sdk.Md5 + ".zip")) && Directory.Exists(Path.Combine(packages, foreignHash)) && File.Exists(Path.Combine(packages, foreignHash + ".zip"))));
        Test("Only obsolete recognized remote manifests are removed", () => Assert(!File.Exists(Path.Combine(manifestDir, old))
            && new[] { current, "installed-cn.json", "notes.txt" }.All(x => File.Exists(Path.Combine(manifestDir, x)))));
        Write(Path.Combine(manifestDir, old), "retain without references");
        CacheMaintenance.Run(cacheSettings, [installed with { CachedManifests = [] }], true, default, _ => { });
        Test("Incomplete cache references never authorize remote-manifest deletion", () => Assert(File.Exists(Path.Combine(manifestDir, old))));
        return passed;
    }

    static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    static byte[] SdkArchive()
    {
        const string path = "YuanShen_Data/Plugins/test.dll";
        byte[] content = [1, 2, 3, 4];
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var stream = zip.CreateEntry(path).Open()) stream.Write(content);
            using var writer = new StreamWriter(zip.CreateEntry("sdk_pkg_version").Open());
            writer.WriteLine(JsonSerializer.Serialize(new { remoteName = path, fileSize = content.Length, md5 = Hashes.Digest(content) }));
        }
        return memory.ToArray();
    }
    sealed class Source : Official
    {
        readonly Dictionary<string, Manifest> manifests = [];
        public Dictionary<string, byte[]> Data { get; } = [];
        public Source(string version = "1.0.0") : base(GameCatalog.Get("genshin"))
        {
            foreach (string region in new[] { "cn", "global" })
            {
                var client = GameCatalog.Get("genshin").Client(region);
                Entry Entry(string name, byte[] bytes)
                {
                    string md5 = Hashes.Digest(bytes); Data[md5] = bytes;
                    return new() { Name = name, Size = bytes.Length, Md5 = md5, Chunks = [new() { Id = md5, Md5 = md5, Size = bytes.Length, CompressedSize = bytes.Length }], Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
                }
                manifests[region] = new() { Version = version, Entries = [Entry(client.Executable, Encoding.UTF8.GetBytes(region + version)),
                    Entry(client.DataDirectory + "/StreamingAssets/AssetBundles/a.blk", Enumerable.Repeat((byte)version[0], 8192).ToArray())] };
            }
        }
        public Manifest Manifest(string region) => manifests[region];
        public Entry Asset(string region) => manifests[region].Entries[1];
        public void Install(Workspace settings, string region)
        {
            string root = settings.ClientDirectory(region);
            foreach (var entry in manifests[region].Entries)
            {
                string path = Paths.Safe(root, entry.Name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, Data[entry.Md5]);
            }
            Write(Path.Combine(root, "config.ini"), "[General]\ngame_version=" + manifests[region].Version + "\nchannel=" + settings.Game.Client(region).Channel + "\n");
        }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(manifests[region]);
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) => Task.FromResult(Data[url.Split('/').Last()]);
    }
}
