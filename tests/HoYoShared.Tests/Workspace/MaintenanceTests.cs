using System.Text;
using HoYoShared.Core;

internal static class MaintenanceTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or OperationCanceledException;
        static bool Rejected(Action action) => TestRun.FailsWith(action, Expected);
        string root = Path.Combine(temporaryRoot, "Maintenance");
        string library = Path.Combine(root, "Usage"), external = library + "Global";
        var mixed = Workspace.Create(library, "genshin", [new("cn", Path.Combine(library, "CN")), new("global", external)]);
        string shared = Path.Combine(mixed.ClientDirectory("cn"), "shared.bin");
        Write(shared, "abc");
        Directory.CreateDirectory(external);
        Native.Link(shared, Path.Combine(external, "alias.bin"));
        using (var engine = new Engine(mixed, _ => { }))
            tests.Check("Usage counts nested and external client paths once and deduplicates their shared file",
                engine.Usage() is { Files: 2, UniqueFiles: 1, LogicalBytes: 6, UniqueBytes: 3 });

        Workspace SettingsAt(string name) => TestFixtures.Workspace(Path.Combine(root, name), "genshin", "cn", "global");
        async Task Update(Workspace settings, Source source)
        {
            using var engine = TestFixtures.CreateIdleEngine(settings, source);
            await engine.Update();
        }
        using var source = new Source();
        var guarded = SettingsAt("DirectoryMarkers");
        var pool = new SharedPool(new(guarded, _ => { }, default, source));
        string marker = Path.Combine(guarded.SharedDir, WorkspaceLayout.PoolMarker);
        string personal = Path.Combine(guarded.SharedDir, "keep.txt");
        Write(personal, "untouched");
        tests.Check("An unmarked nonempty shared directory cannot be claimed",
            Rejected(pool.Ensure) && !File.Exists(marker) && File.ReadAllText(personal) == "untouched");
        var owner = new PoolMarker("HoYoSharedPool", 1, guarded.GameId);
        foreach (var foreign in new[] { owner with { Tool = "HoYoSharedPatches" }, owner with { Schema = 2 }, owner with { GameId = "zzz" } })
        {
            Json.Write(marker, foreign);
            tests.Check("Directory ownership requires the correct tool, schema and game",
                Rejected(pool.Ensure) && Json.Read<PoolMarker>(marker) == foreign && File.ReadAllText(personal) == "untouched");
        }
        Json.Write(marker, owner);
        string digest = Hashes.Digest("orphan"u8.ToArray());
        string orphan = guarded.Layout.ObjectPath(digest);
        string nestedAsset = Path.Combine(guarded.Layout.Objects, "personal", digest[..2], digest + ".asset");
        Write(orphan, "orphan");
        Write(nestedAsset, "keep");
        pool.Collect();
        tests.Check("Pool collection only reclaims objects in the exact managed layout",
            !File.Exists(orphan) && File.ReadAllText(nestedAsset) == "keep");
        var settings = SettingsAt("Guard");
        await Update(settings, source);
        string cnAsset = Paths.Safe(settings.ClientDirectory("cn"), source.Asset("cn").Name);
        string globalAsset = Paths.Safe(settings.ClientDirectory("global"), source.Asset("global").Name);
        Native.Copy(cnAsset, globalAsset);
        string separateId = Native.Stat(globalAsset).Id;
        bool active = false;
        using (var engine = new Engine(settings, message => { if (message.StartsWith("核对本地资源与官方清单")) active = true; }, source: source)
        { Context = { IdleCheck = () => { if (active) throw new IOException("fixture game started"); } } })
            tests.Check("A game started during verification prevents same-version relinking", await TestRun.FailsWithAsync(engine.Update, Expected)
                && Native.Stat(globalAsset).Id == separateId && Native.Stat(cnAsset).Id != separateId);

        var upgrade = SettingsAt("UpgradeGuard");
        await Update(upgrade, source);
        using var newer = new Source("2.0.0");
        active = false;
        using (var engine = new Engine(upgrade, _ => { }, source: newer)
        {
            Context = {
                IdleCheck = () => { if (active) throw new IOException("fixture launcher started"); },
                TransactionBoundary = phase => { if (phase == "prepared") active = true; }
            }
        })
            tests.Check("A launcher started while preparing an update prevents directory switching", await TestRun.FailsWithAsync(engine.Update, Expected)
                && upgrade.Clients.All(x => Paths.Version(x.Directory) == "1.0.0") && File.Exists(upgrade.Layout.TransactionFile));

        var alternate = new Workspace(Path.Combine(root, "OtherWorkspace"), settings.Config);
        using (WorkspaceLease.Acquire(settings))
        {
            tests.Check("Different resource directories cannot process the same client concurrently", Rejected(() => { using var lease = WorkspaceLease.Acquire(alternate); }));
            tests.Run("Independent client directories can be processed concurrently", () => { using var lease = WorkspaceLease.Acquire(upgrade); });
        }
        tests.Run("Directory leases are released after a failed overlapping acquisition", () => { using var lease = WorkspaceLease.Acquire(alternate); });

        string index = Path.Combine(root, "Index", "library.json");
        Json.Write(index, new GameLibrary());
        var first = Workspace.Create(Path.Combine(root, "FirstSave"), "genshin", [new("cn", Path.Combine(root, "ExternalCN"))]);
        File.SetAttributes(index, FileAttributes.ReadOnly);
        try
        {
            tests.Check("Failure to register a new workspace never leaves an unregistered configuration", Rejected(() => Library.Save(first, index))
                && !File.Exists(first.Layout.ConfigFile) && Json.Read<GameLibrary>(index)!.Workspaces.Count == 0);
        }
        finally { File.SetAttributes(index, FileAttributes.Normal); }
        Library.Save(first, index);
        string config = first.Layout.ConfigFile, savedIndex = File.ReadAllText(index), savedConfig = File.ReadAllText(config);
        File.SetAttributes(config, FileAttributes.ReadOnly);
        try
        {
            tests.Check("A failed configuration replacement restores the previous index and settings", Rejected(() => Library.Save(new Workspace(first.Root, first.Config with { Languages = ["en-us"] }), index))
                && File.ReadAllText(index) == savedIndex && File.ReadAllText(config) == savedConfig);
        }
        finally { File.SetAttributes(config, FileAttributes.Normal); }
        var competing = new Workspace(Path.Combine(root, "Competing"), first.Config);
        tests.Check("A second workspace cannot register clients already owned by another workspace", Rejected(() => Library.Save(competing, index))
            && !File.Exists(competing.Layout.ConfigFile));
        File.Move(config, config + ".saved");
        foreach (string pending in new[] { first.Layout.TransactionFile, first.Layout.PatchJournal, first.Layout.PatchRecords })
        {
            Write(pending, "pending");
            tests.Check("A missing configuration cannot release clients with " + Path.GetFileName(pending),
                Rejected(() => Library.Save(competing, index)) && File.ReadAllText(index) == savedIndex
                && !File.Exists(competing.Layout.ConfigFile) && File.ReadAllText(pending) == "pending");
            File.Delete(pending);
        }
        File.Move(config + ".saved", config);

        var nested = TestFixtures.Workspace(Path.Combine(first.Root, "Nested"), first.GameId, "cn");
        tests.Check("A separate workspace cannot be created inside another registered root", Rejected(() => Library.Save(nested, index)) && !File.Exists(nested.Layout.ConfigFile) && File.ReadAllText(index) == savedIndex);

        var reuse = SettingsAt("SpaceReuse");
        source.Install(reuse, "cn");
        long estimated = -1;
        long executable = source.Manifest("global").Entries[0].Size;
        using (var engine = new Engine(reuse, _ => { }, source: source)
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, AvailableSpace = () => Preflight.Reserve + executable * 2 } })
        {
            await engine.Update();
            tests.Check("A missing client needs space only for unique files when its resources can be linked",
                estimated == executable && Native.Stat(Paths.Safe(reuse.ClientDirectory("cn"), source.Asset("cn").Name)).Id
                == Native.Stat(Paths.Safe(reuse.ClientDirectory("global"), source.Asset("global").Name)).Id);
        }
        var empty = SettingsAt("SpaceEmpty");
        using (var engine = new Engine(empty, _ => { }, source: source)
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, AvailableSpace = () => long.MaxValue } })
        {
            await engine.Update();
            long unique = source.Manifest("cn").Entries[0].Size + executable;
            tests.Check("Space estimation counts a missing common resource and downloaded chunks once",
                estimated == source.Asset("cn").Size + unique);
        }

        var resume = SettingsAt("Resume");
        source.Install(resume, "cn");
        string runtime = Path.Combine(resume.ClientDirectory("cn"), "UserData", "prefs.txt");
        Write(runtime, "old preferences");
        tests.Check("Cancelling preparation retains an owned resumable stage and the original client",
            await TestFixtures.CancelAfterPreparation(resume, newer)
            && Paths.Version(resume.ClientDirectory("cn")) == "1.0.0" && File.Exists(resume.Layout.TransactionFile));
        string stage = resume.Layout.Stage("cn");
        string stagedExecutable = Paths.Safe(stage, newer.Manifest("cn").Entries[0].Name);
        string stageId = Native.Stat(stagedExecutable).Id;
        Write(runtime, "new preferences");
        string obsolete = Path.Combine(stage, "obsolete.bin");
        Write(obsolete, "obsolete prepared file");
        File.SetAttributes(obsolete, FileAttributes.ReadOnly);
        await Update(resume, newer);
        tests.Check("Resuming reuses verified prepared files without replacing their file identities", Native.Stat(Paths.Safe(resume.ClientDirectory("cn"), newer.Manifest("cn").Entries[0].Name)).Id == stageId);
        tests.Check("Resuming refreshes runtime data and removes only obsolete owned stage files", File.ReadAllText(runtime) == "new preferences"
            && !File.Exists(Path.Combine(resume.ClientDirectory("cn"), "obsolete.bin")) && resume.Clients.All(x => Paths.Version(x.Directory) == "2.0.0"));

        var damaged = SettingsAt("DamagedStage");
        TestRun.Assert(await TestFixtures.CancelAfterPreparation(damaged, source));
        string damagedExe = Paths.Safe(damaged.Layout.Stage("cn"), source.Manifest("cn").Entries[0].Name);
        File.WriteAllBytes(damagedExe, new byte[source.Manifest("cn").Entries[0].Size]);
        File.SetAttributes(damagedExe, FileAttributes.ReadOnly);
        await Update(damaged, source);
        tests.Check("A corrupt read-only prepared file is rebuilt instead of blindly reused",
            Hashes.Digest(Paths.Safe(damaged.ClientDirectory("cn"), source.Manifest("cn").Entries[0].Name)) == source.Manifest("cn").Entries[0].Md5);

        string hashData = Path.Combine(root, "Hashes"), hashPath = Path.Combine(hashData, "verification.db");
        string liveFile = Path.Combine(root, "live.bin"), deletedFile = Path.Combine(root, "deleted.bin");
        Write(liveFile, "live fingerprint"); Write(deletedFile, "deleted fingerprint");
        Entry Of(string path) => new() { Name = Path.GetFileName(path), Size = new FileInfo(path).Length, Md5 = Hashes.Digest(path) };
        Write(hashPath, "{invalid json");
        tests.Run("Unidentifiable cache content is never deleted", () =>
        {
            using var hashes = new Hashes(hashData);
            TestRun.Assert(Rejected(() => hashes.Matches(liveFile, Of(liveFile))) && File.ReadAllText(hashPath) == "{invalid json");
        });
        File.Delete(hashPath);
        tests.Run("A missing hash cache is rebuilt from actual files", () =>
        {
            using (var hashes = new Hashes(hashData)) TestRun.Assert(hashes.Matches(liveFile, Of(liveFile)));
            TestRun.Assert(TestDatabase.PhysicalHashes(hashPath).Count == 1);
        });
        tests.Run("Hash-cache pruning retains current fingerprints and removes deleted file records", () =>
        {
            using (var hashes = new Hashes(hashData))
            {
                TestRun.Assert(hashes.Matches(deletedFile, Of(deletedFile)));
                File.Delete(deletedFile); hashes.Keep([liveFile]);
            }
            TestRun.Assert(TestDatabase.PhysicalHashes(hashPath).Keys.SequenceEqual([Native.Stat(liveFile).Fingerprint]));
        });
        // Preserve ownership and schema in the header, damage only the b-tree.
        using (var file = File.OpenWrite(hashPath)) { file.Position = 100; file.WriteByte(0xff); }
        tests.Run("A corrupted index is replaced only when actual content is verified", () =>
        {
            using (var hashes = new Hashes(hashData)) TestRun.Assert(hashes.Matches(liveFile, Of(liveFile)));
            TestRun.Assert(TestDatabase.PhysicalHashes(hashPath).Count == 1 && File.ReadAllText(liveFile) == "live fingerprint");
        });

        byte[] sdkArchive = TestFixtures.SdkArchive("YuanShen_Data/Plugins/test.dll", [1, 2, 3, 4]);
        var sdk = new ChannelSdk { Version = "1.0.0", Md5 = Hashes.Digest(sdkArchive), Size = sdkArchive.Length, Url = "https://fixture.mihoyo.com/sdk.zip" };
        source.Data["sdk.zip"] = sdkArchive;
        foreach (string change in new[] { "link", "arrival", "replacement" })
        {
            string cache = Path.Combine(root, "SdkConflict", change);
            string parent = Path.Combine(cache, "sdk"), directory = Path.Combine(parent, sdk.Md5);
            string keep = Path.Combine(cache, "personal.bin");
            Write(keep, "personal");
            if (change == "replacement") Directory.CreateDirectory(directory);
            var resolver = new SdkPackageCache(source, cache, GameCatalog.Get("genshin"));
            bool injected = false;
            bool refused = await TestRun.FailsWithAsync(() => resolver.Resolve(new() { Sdk = sdk }, message =>
            {
                if (injected) return;
                if (change == "link" && message.StartsWith("解压 B服登录组件"))
                {
                    string stage = Directory.GetDirectories(parent, "*.part").Single();
                    Native.Link(keep, Path.Combine(stage, "YuanShen_Data", "Plugins", "test.dll"));
                }
                else if (change != "link" && message.StartsWith("正在保存已校验的登录组件"))
                {
                    if (change == "replacement") Directory.Move(directory, directory + ".old");
                    Write(Path.Combine(directory, "foreign.txt"), "keep");
                }
                else return;
                injected = true;
            }, default), e => e is IOException);
            tests.Check("SDK extraction and publication preserve unrelated data after " + change,
                injected && refused && File.ReadAllText(keep) == "personal"
                && (change == "link" || File.ReadAllText(Path.Combine(directory, "foreign.txt")) == "keep"));
        }
        foreach (ChannelSdk? damagedPackage in new ChannelSdk?[] { null, sdk with { Files = null! } })
        {
            string cache = Path.Combine(root, "SdkRepair", Guid.NewGuid().ToString("N"));
            string sdkRoot = Path.Combine(cache, "sdk", sdk.Md5);
            Json.Write(Path.Combine(sdkRoot, ".hoyo-sdk-cache.json"), new SdkCacheMarker("HoYoSharedSdk", damagedPackage!, "genshin"));
            var resolved = await new SdkPackageCache(source, cache, GameCatalog.Get("genshin")).Resolve(new() { Sdk = sdk }, _ => { }, default);
            tests.Check("An owned SDK marker with a missing package or file list is safely rebuilt",
                resolved.Sdk!.Files.Count == 2 && Hashes.Digest(Path.Combine(cache, "sdk", sdk.Md5 + ".zip")) == sdk.Md5);
        }
        string sdkCacheRoot = Path.Combine(root, "IncompleteSdk");
        var sdkCache = new SdkPackageCache(source, sdkCacheRoot, GameCatalog.Get("genshin"));
        var packageManifest = new Manifest { Sdk = sdk };
        var completeSdk = (await sdkCache.Resolve(packageManifest, _ => { }, default)).Sdk!;
        string savedMarker = Path.Combine(sdkCacheRoot, "sdk", sdk.Md5, SdkPackageCache.MarkerFile);
        var versionEntry = completeSdk.Files.Single(x => x.Name == sdk.PkgVersionFileName);
        var pluginEntry = completeSdk.Files.Single(x => x != versionEntry);
        foreach (var subset in new List<Entry>[] { [versionEntry], [pluginEntry], [versionEntry, pluginEntry, pluginEntry] })
        {
            Json.Write(savedMarker, new SdkCacheMarker("HoYoSharedSdk", completeSdk with { Files = subset }, "genshin"));
            var repaired = (await sdkCache.Resolve(packageManifest, _ => { }, default)).Sdk!;
            tests.Check("A partial or duplicate SDK marker is rebuilt from the verified package",
                repaired.Files.Count == 2 && repaired.Files.Select(x => x.Name).ToHashSet().SetEquals([pluginEntry.Name, versionEntry.Name]));
        }
        string versionPath = sdkCache.FilePath(sdk, versionEntry);
        File.AppendAllText(versionPath, File.ReadAllText(versionPath).Replace("test.dll", "omitted.dll"));
        var changedVersion = versionEntry with { Size = new FileInfo(versionPath).Length, Md5 = Hashes.Digest(versionPath) };
        Json.Write(savedMarker, new SdkCacheMarker("HoYoSharedSdk", completeSdk with { Files = [changedVersion, pluginEntry] }, "genshin"));
        var restoredSdk = (await sdkCache.Resolve(packageManifest, _ => { }, default)).Sdk!;
        tests.Check("An SDK marker must cover every plugin listed in the package version file",
            restoredSdk.Files.Any(entry => entry.Md5 == versionEntry.Md5) && Hashes.Digest(versionPath) == versionEntry.Md5);
        var cacheSettings = SettingsAt("CacheCleanup");
        string packages = Path.Combine(cacheSettings.CacheDir, "sdk");
        string oldHash = Hashes.Digest(Encoding.UTF8.GetBytes("old SDK")), foreignHash = Hashes.Digest(Encoding.UTF8.GetBytes("foreign SDK"));
        void Package(string hash, string game)
        {
            Write(Path.Combine(packages, hash, "payload.bin"), "fixture package");
            Json.Write(Path.Combine(packages, hash, ".hoyo-sdk-cache.json"), new SdkCacheMarker("HoYoSharedSdk", sdk with { Md5 = hash }, game));
            Write(Path.Combine(packages, hash + ".zip"), hash == oldHash ? "old SDK" : "fixture archive");
        }
        Package(oldHash, "genshin"); Package(sdk.Md5, "genshin"); Package(foreignHash, "starrail");
        string unrelated = Hashes.Digest("missing SDK"u8.ToArray());
        Package(unrelated, "genshin");
        string manifestDir = Path.Combine(cacheSettings.DataDir, "manifests");
        string current = "manifest-cn-" + new string('a', 32) + ".json", old = "manifest-cn-" + new string('b', 32) + ".json";
        foreach (string name in new[] { current, old, "installed-cn.json", "notes.txt" }) Write(Path.Combine(manifestDir, name), name);
        string chunkPath = Path.Combine(cacheSettings.CacheDir, "chunks", new string('c', 32) + ".chunk");
        Write(chunkPath, "stale chunk");
        var installed = new Manifest { Sdk = sdk, CachedManifests = [current] };
        CacheMaintenance.Run(cacheSettings, [installed], true, default, _ => { });
        tests.Check("Cache cleanup removes obsolete owned SDK packages, archives and chunks", !Directory.Exists(Path.Combine(packages, oldHash))
            && !File.Exists(Path.Combine(packages, oldHash + ".zip")) && !File.Exists(chunkPath));
        tests.Check("An owned unpacked SDK does not authorize deletion of an unrelated archive",
            File.ReadAllText(Path.Combine(packages, unrelated + ".zip")) == "fixture archive");
        tests.Check("Cache cleanup preserves active SDK packages and files with foreign ownership", Directory.Exists(Path.Combine(packages, sdk.Md5))
            && File.Exists(Path.Combine(packages, sdk.Md5 + ".zip")) && Directory.Exists(Path.Combine(packages, foreignHash)) && File.Exists(Path.Combine(packages, foreignHash + ".zip")));
        tests.Check("Only obsolete recognized remote manifests are removed", !File.Exists(Path.Combine(manifestDir, old))
            && new[] { current, "installed-cn.json", "notes.txt" }.All(x => File.Exists(Path.Combine(manifestDir, x))));
        Write(Path.Combine(manifestDir, old), "retain without references");
        CacheMaintenance.Run(cacheSettings, [installed with { CachedManifests = [] }], true, default, _ => { });
        tests.Check("Incomplete cache references never authorize remote-manifest deletion", File.Exists(Path.Combine(manifestDir, old)));
        Package(oldHash, "genshin");
        string oldDirectory = Path.Combine(packages, oldHash);
        bool changedOwner = false;
        tests.Check("Cache cleanup rechecks SDK ownership after enumerating the package",
            Rejected(() => CacheMaintenance.Run(cacheSettings, [installed], true, default, message =>
            {
                if (changedOwner || !message.Contains(oldDirectory)) return;
                changedOwner = true;
                Json.Write(Path.Combine(oldDirectory, SdkPackageCache.MarkerFile),
                    new SdkCacheMarker(SdkPackageCache.ToolName, sdk with { Md5 = oldHash }, "starrail"));
            })) && changedOwner && File.ReadAllText(Path.Combine(oldDirectory, "payload.bin")) == "fixture package"
                && File.Exists(Path.Combine(packages, oldHash + ".zip")));
        return tests.Passed;
    }

    static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    sealed class Source : Official
    {
        readonly Dictionary<string, Manifest> manifests = [];
        public Dictionary<string, byte[]> Data { get; } = [];
        public Source(string version = "1.0.0") : base(GameCatalog.Get("genshin"))
        {
            foreach (string region in new[] { "cn", "global" })
            {
                var client = GameCatalog.Get("genshin").Client(region);
                manifests[region] = new() { Version = version, Entries = [Data.AddFile(client.Executable, Encoding.UTF8.GetBytes(region + version)),
                    Data.AddFile(client.DataDirectory + "/StreamingAssets/AssetBundles/a.blk", Enumerable.Repeat((byte)version[0], 8192).ToArray())] };
            }
        }
        public Manifest Manifest(string region) => manifests[region];
        public Entry Asset(string region) => manifests[region].Entries[1];
        public void Install(Workspace settings, string region)
        {
            string root = settings.ClientDirectory(region);
            foreach (var entry in manifests[region].Entries)
                FixtureBytes.Write(Paths.Safe(root, entry.Name), Data[entry.Md5]);
            Write(Path.Combine(root, "config.ini"), "[General]\ngame_version=" + manifests[region].Version + "\nchannel=" + settings.Game.Client(region).Channel + "\n");
        }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(manifests[region]);
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) => Task.FromResult(Data[url.Split('/').Last()]);
    }
}
