using System.Text;
using HoYoShared.Core;
using static FixtureBytes;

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
        static async Task Update(Workspace settings, Official source)
        {
            using var engine = TestFixtures.CreateIdleEngine(settings, source);
            await engine.Update();
        }
        using var source = Source("1.0.0");
        var cn = source["cn"];
        var global = source["global"];
        var program = cn.Entries[0];
        void InstallCn(Workspace workspace)
        {
            string directory = workspace.ClientDirectory("cn");
            foreach (var entry in cn.Entries)
                Write(Paths.Safe(directory, entry.Name), source.Data[entry.Md5]);
            Write(Path.Combine(directory, "config.ini"), $"[General]\ngame_version={cn.Version}\nchannel={workspace.Game.Client("cn").Channel}\n");
        }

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
        string cnAsset = Paths.Safe(settings.ClientDirectory("cn"), cn.Entries[1].Name);
        string globalAsset = Paths.Safe(settings.ClientDirectory("global"), global.Entries[1].Name);
        Native.Copy(cnAsset, globalAsset);
        string separateId = Native.Stat(globalAsset).Id;
        bool active = false;
        using (var engine = new Engine(settings, message => { if (message.StartsWith("核对本地资源与官方清单")) active = true; }, source: source)
        { Context = { IdleCheck = () => { if (active) throw new IOException("fixture game started"); } } })
            tests.Check("A game started during verification prevents same-version relinking", await TestRun.FailsWithAsync(engine.Update, Expected)
                && Native.Stat(globalAsset).Id == separateId && Native.Stat(cnAsset).Id != separateId);
        Native.Copy(globalAsset, cnAsset);
        var catalog = new ManifestCatalog(settings, new Dictionary<string, Manifest> { ["cn"] = cn, ["global"] = global });
        var repair = new SharedPool(new(settings, _ => { }, default, source));
        using (var hashes = new Hashes(Path.Combine(root, "ColdRepair"), progress: (file, read) =>
        {
            if (file != global.Entries[1] || read != 0) return;
            File.Move(cnAsset, cnAsset + ".original");
            Write(cnAsset, "late data");
        }))
            tests.Check("Relinking preserves a first client replaced while checking its peer",
                Rejected(() => repair.Share(catalog, hashes, cn.Version)) && File.ReadAllText(cnAsset) == "late data");
        File.Move(cnAsset + ".original", cnAsset, true);
        await Update(settings, source);
        tests.Check("An existing pool relinks an independent first client as well as its peer",
            Native.Stat(cnAsset).Id == Native.Stat(globalAsset).Id && Native.Stat(cnAsset).Links == 3);

        var upgrade = SettingsAt("UpgradeGuard");
        await Update(upgrade, source);
        using var newer = Source("2.0.0");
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
        InstallCn(reuse);
        long estimated = -1;
        long executable = global.Entries[0].Size;
        using (var engine = new Engine(reuse, _ => { }, source: source)
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, AvailableSpace = () => Preflight.Reserve + executable * 2 } })
        {
            await engine.Update();
            tests.Check("A missing client needs space only for unique files when its resources can be linked",
                estimated == executable && Native.Stat(Paths.Safe(reuse.ClientDirectory("cn"), cn.Entries[1].Name)).Id
                == Native.Stat(Paths.Safe(reuse.ClientDirectory("global"), global.Entries[1].Name)).Id);
        }
        var empty = SettingsAt("SpaceEmpty");
        using (var engine = new Engine(empty, _ => { }, source: source)
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, AvailableSpace = () => long.MaxValue } })
        {
            await engine.Update();
            long unique = program.Size + executable;
            tests.Check("Space estimation counts a missing common resource and downloaded chunks once",
                estimated == cn.Entries[1].Size + unique);
        }

        var resume = SettingsAt("Resume");
        InstallCn(resume);
        string runtime = Path.Combine(resume.ClientDirectory("cn"), "UserData", "prefs.txt");
        Write(runtime, "old preferences");
        tests.Check("Cancelling preparation retains an owned resumable stage and the original client",
            await TestFixtures.CancelAfterPreparation(resume, newer)
            && Paths.Version(resume.ClientDirectory("cn")) == "1.0.0" && File.Exists(resume.Layout.TransactionFile));
        string stage = resume.Layout.Stage("cn");
        string executableName = newer["cn"].Entries[0].Name;
        string stageId = Native.Stat(Paths.Safe(stage, executableName)).Id;
        Write(runtime, "new preferences");
        string obsolete = Path.Combine(stage, "obsolete.bin");
        Write(obsolete, "obsolete prepared file");
        File.SetAttributes(obsolete, FileAttributes.ReadOnly);
        await Update(resume, newer);
        tests.Check("Resuming reuses verified prepared files without replacing their file identities", Native.Stat(Paths.Safe(resume.ClientDirectory("cn"), executableName)).Id == stageId);
        tests.Check("Resuming refreshes runtime data and removes only obsolete owned stage files", File.ReadAllText(runtime) == "new preferences"
            && !File.Exists(Path.Combine(resume.ClientDirectory("cn"), "obsolete.bin")) && resume.Clients.All(x => Paths.Version(x.Directory) == "2.0.0"));

        var damaged = SettingsAt("DamagedStage");
        TestRun.Assert(await TestFixtures.CancelAfterPreparation(damaged, source));
        string damagedExe = Paths.Safe(damaged.Layout.Stage("cn"), program.Name);
        File.WriteAllBytes(damagedExe, new byte[program.Size]);
        File.SetAttributes(damagedExe, FileAttributes.ReadOnly);
        await Update(damaged, source);
        tests.Check("A corrupt read-only prepared file is rebuilt instead of blindly reused",
            Hashes.Digest(Paths.Safe(damaged.ClientDirectory("cn"), program.Name)) == program.Md5);

        string hashData = Path.Combine(root, "Hashes"), hashPath = Path.Combine(hashData, "verification.db");
        string liveFile = Path.Combine(root, "live.bin"), deletedFile = Path.Combine(root, "deleted.bin");
        Write(liveFile, "live fingerprint"); Write(deletedFile, "deleted fingerprint");
        Entry Of(string path) => new() { Name = Path.GetFileName(path), Size = new FileInfo(path).Length, Md5 = Hashes.Digest(path) };
        Write(hashPath, "{invalid json");
        using (var hashes = new Hashes(hashData))
            tests.Check("Unidentifiable cache content is never deleted",
                Rejected(() => hashes.Matches(liveFile, Of(liveFile))) && File.ReadAllText(hashPath) == "{invalid json");
        File.Delete(hashPath);
        using (var hashes = new Hashes(hashData)) TestRun.Assert(hashes.Matches(liveFile, Of(liveFile)));
        tests.Check("A missing hash cache is rebuilt from actual files", TestDatabase.PhysicalHashes(hashPath).Count == 1);
        using (var hashes = new Hashes(hashData))
        {
            TestRun.Assert(hashes.Matches(deletedFile, Of(deletedFile)));
            File.Delete(deletedFile);
            hashes.Keep([liveFile]);
        }
        tests.Check("Hash-cache pruning retains current fingerprints and removes deleted file records",
            TestDatabase.PhysicalHashes(hashPath).Keys.SequenceEqual([Native.Stat(liveFile).Fingerprint]));
        // Preserve ownership and schema in the header, damage only the b-tree.
        using (var file = File.OpenWrite(hashPath)) { file.Position = 100; file.WriteByte(0xff); }
        using (var hashes = new Hashes(hashData)) TestRun.Assert(hashes.Matches(liveFile, Of(liveFile)));
        tests.Check("A corrupted index is replaced only when actual content is verified",
            TestDatabase.PhysicalHashes(hashPath).Count == 1 && File.ReadAllText(liveFile) == "live fingerprint");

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
            bool refused = await TestRun.FailsWithAsync<IOException>(() => resolver.Resolve(new() { Sdk = sdk }, message =>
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
            }, default));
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

    static MultiGameOfficial Source(string version)
    {
        var game = GameCatalog.Get("genshin");
        var data = new Dictionary<string, byte[]>();
        var manifests = new Dictionary<string, Manifest>();
        byte[] shared = Enumerable.Repeat((byte)version[0], 8192).ToArray();
        foreach (string region in new[] { "cn", "global" })
        {
            var client = game.Client(region);
            manifests[region] = new() { Version = version, Entries = [
                data.AddFile(client.Executable, Encoding.UTF8.GetBytes(region + version)),
                data.AddFile(client.DataDirectory + "/StreamingAssets/AssetBundles/a.blk", shared)] };
        }
        return new(game, manifests, data);
    }
}
