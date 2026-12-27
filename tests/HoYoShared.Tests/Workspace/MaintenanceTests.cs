using static FixtureBytes;

internal static class MaintenanceTests
{
    internal static async Task<int> SdkChild(string root)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = TestFixtures.Workspace(root, "genshin", "cn");
        var data = TestFixtures.SdkArchive("YuanShen_Data/Plugins/test.dll", [1, 2, 3, 4]);
        using var source = new MultiGameOfficial(settings.Game, [], new() { ["sdk.zip"] = data });
        var sdk = new ChannelSdk { Size = data.Length, Md5 = Hashes.Digest(data), Url = "https://fixture.mihoyo.com/sdk.zip" };
        await new SdkPackageCache(source, settings.CacheDir, settings.Game).ResolvePackage(sdk, message =>
        {
            if (!message.StartsWith("正在保存已校验的登录组件")) return;
            File.WriteAllText(Path.Combine(root, "ready.json"), "true");
            Thread.Sleep(Timeout.Infinite);
        }, default);
        return 1;
    }

    public static async Task RunAsync(TestRun tests)
    {
        static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or OperationCanceledException;
        static bool Rejected(Action action) => TestRun.FailsWith(action, Expected);
        string root = tests.PathFor("Maintenance");
        string library = Path.Combine(root, "Usage"), external = library + "Global";
        var mixed = Workspace.Create(library, "genshin", [new("cn", Path.Combine(library, "CN")), new("global", external)]);
        string shared = Path.Combine(mixed.ClientDirectory("cn"), "shared.bin");
        Write(shared, "abc");
        Directory.CreateDirectory(external);
        Native.Link(shared, Path.Combine(external, "alias.bin"));
        var seen = new HashSet<Native.Identity>();
        tests.Check("Only the first hardlink queries allocation, even for resident files",
            Native.Usage(shared, seen).Allocation == Native.Stat(shared).Allocation &&
            Native.Usage(Path.Combine(external, "alias.bin"), seen) is (3, null));
        using (var engine = new Engine(mixed, _ => { }))
        {
            tests.Check("Usage counts nested and external client paths once and deduplicates their shared file",
                engine.Usage() is { Files: 2, UniqueFiles: 1, LogicalBytes: 6, UniqueBytes: 3 });
            string hidden = Path.Combine(external, "hidden.bin");
            Write(hidden, "x");
            File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
            tests.Check("Single-link files need no entry in the hardlink identity set",
                Native.Usage(hidden, seen).Allocation != null && seen.Count == 1);
            tests.Check("Usage includes hidden and system files", engine.Usage() is { Files: 3, UniqueFiles: 2, UniqueBytes: 4 });
            var beforeLinks = engine.Usage();
            for (int i = 0; i < 260; i++) Native.Link(shared, Path.Combine(external, $"link{i}.bin"));
            tests.Check("Usage deduplicates the same allocation across batch and root boundaries",
                engine.Usage() == (beforeLinks with { Files = 263, LogicalBytes = 787 }));
            string junction = Path.Combine(external, "junction");
            TestDirectory.CreateJunction(junction, library);
            try { tests.Check("Usage refuses junctions", Rejected(() => engine.Usage())); }
            finally { Directory.Delete(junction); }
        }

        Workspace SettingsAt(string name) => TestFixtures.Workspace(Path.Combine(root, name), "genshin", "cn", "global");
        static async Task<OperationMetrics> Update(Workspace settings, Official source, long? available = null)
        {
            using var engine = TestFixtures.CreateIdleEngine(settings, source);
            if (available is long space) engine.Context.AvailableSpace = () => space;
            return await TestFixtures.MeasureUpdate(engine);
        }
        using var source = Source();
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

        var renamed = SettingsAt("Renamed");
        TestFixtures.InitializeClients(renamed, "0.0.0");
        InstallCn(renamed);
        Json.Write(renamed.Layout.Manifest("cn"), cn);
        string oldPath = Paths.Safe(renamed.ClientDirectory("cn"), cn.Entries[1].Name);
        string oldId = Native.Stat(oldPath).Id;
        var payload = source.Data[cn.Entries[1].Md5];
        var moved = cn.Entries[1] with { Name = cn.Entries[1].Name.Replace("a.blk", "new.blk"),
            Chunks = [TestFixtures.ChunkAt(payload, 0, 4096, "part1"), TestFixtures.ChunkAt(payload, 4096, 4096, "part2")] };
        var peer = global.Entries[1] with { Name = global.Entries[1].Name.Replace("a.blk", "peer.blk") };
        using var versions = new MultiGameOfficial(renamed.Game, new() {
            ["cn"] = cn with { Version = "2.0.0", Entries = [program, moved] },
            ["global"] = global with { Entries = [global.Entries[0], peer] } }, source.Data);
        await Update(renamed, versions);
        tests.Check("Renamed and rechunked assets survive upgrades and share across different regional versions",
            !File.Exists(oldPath) && Native.Stat(Paths.Safe(renamed.ClientDirectory("cn"), moved.Name)).Id == oldId
            && Native.Stat(Paths.Safe(renamed.ClientDirectory("global"), peer.Name)).Id == oldId
            && versions.Requests.All(url => url.EndsWith(global.Entries[0].Md5)));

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
        Write(orphan, "orphan");
        string linked = Path.Combine(root, "linked.blk");
        Native.Link(orphan, linked);
        bool retained = false;
        pool.Collect(retain: (path, _) => retained |= path == orphan);
        File.Delete(linked);
        pool.Collect(retain: (_, _) => { });
        tests.Check("Maintenance retains live links and reclaims only the last managed link",
            retained && !File.Exists(orphan) && File.ReadAllText(nestedAsset) == "keep");
        var settings = SettingsAt("Guard");
        await Update(settings, Source());
        string cnAsset = Paths.Safe(settings.ClientDirectory("cn"), cn.Entries[1].Name);
        string globalAsset = Paths.Safe(settings.ClientDirectory("global"), global.Entries[1].Name);
        Native.Copy(cnAsset, globalAsset);
        string separateId = Native.Stat(globalAsset).Id;
        bool active = false;
        using (var engine = new Engine(settings, message => { if (message.StartsWith("核对本地资源与官方清单")) active = true; }, source: Source())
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
        await Update(settings, Source());
        tests.Check("An existing pool relinks an independent first client as well as its peer",
            Native.Stat(cnAsset).Id == Native.Stat(globalAsset).Id && Native.Stat(cnAsset).Links == 3);

        var journal = new TestJournal();
        string obj = settings.Layout.ObjectPath(cn.Entries[1].Md5);
        Task JournalUpdate(Action? beforeSharing = null) => journal.Update(settings, Source(), beforeSharing);
        bool SavedLinksMatch(JournalPoint start)
        {
            using var index = new ResourceIndex(settings.DataDir);
            return settings.Clients.All(client =>
                index.Snapshot<JournalPoint>(client.Directory + "|cursor") == start &&
                index.Snapshot<ScanSnapshot>(client.Directory + "|files")?.Files[source[client.Id].Entries[1].Name].Id == Native.Stat(obj).Id);
        }
        Native.Copy(cnAsset, globalAsset);
        var start = journal.Point;
        await JournalUpdate(() => journal.Point = start with { Next = start.Next + 1 });
        tests.Check("First sharing saves the published identities with the pre-verification cursor", SavedLinksMatch(start));
        Native.Copy(cnAsset, obj);
        await JournalUpdate();
        tests.Check("Relinking a replaced pool updates both client snapshots", SavedLinksMatch(journal.Point));
        tests.Check("A replaced pool name cannot inherit a client's journal proof",
            Native.Stat(obj).Links == 3 && Native.Stat(cnAsset).Id == Native.Stat(obj).Id);
        await JournalUpdate(() =>
        {
            Native.Copy(cnAsset, globalAsset);
            journal.Lost = true;
        });
        tests.Check("Lost journal coverage during sharing rechecks every client name",
            Native.Stat(obj).Links == 3 && Native.Stat(globalAsset).Id == Native.Stat(obj).Id);
        journal.Lost = false;
        Native.DeleteName(obj);
        await JournalUpdate();
        tests.Check("A missing pool object is recreated even with stable client snapshots", Native.Stat(obj).Links == 3);

        var upgrade = SettingsAt("UpgradeGuard");
        await Update(upgrade, Source());
        active = false;
        using (var engine = TestFixtures.CreateIdleEngine(upgrade, Source("2.0.0"), phase => { if (phase == "prepared") active = true; }))
        {
            engine.Context.IdleCheck = () => { if (active) throw new IOException("fixture launcher started"); };
            tests.Check("A launcher started while preparing an update prevents directory switching", await TestRun.FailsWithAsync(engine.Update, Expected)
                && upgrade.Clients.All(x => Paths.Version(x.Directory) == "1.0.0") && File.Exists(upgrade.Layout.TransactionFile));
        }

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
        {
            string pending = first.Layout.TransactionFile;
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
        long executable = global.Entries[0].Size;
        long unit = Native.AllocationUnit(reuse.CacheDir);
        var tightCache = SettingsAt("TightCache");
        InstallCn(tightCache);
        byte[] unused = Seeded(973, 8192), other = Seeded(974, 8192);
        string Block(byte[] data) => Path.Combine(tightCache.CacheDir, WorkspaceLayout.ChunksFolder, Hashes.Digest(data) + ".chunk");
        string staleBlock = Block(unused);
        string[] staleBlocks = [staleBlock, Block(other)];
        Write(staleBlock, unused);
        Write(staleBlocks[1], other);
        using (var reclaim = TestFixtures.CreateIdleEngine(tightCache, Source()))
        {
            int? keptBlocks = null;
            reclaim.Context.AvailableSpace = () => Preflight.Reserve + (staleBlocks.All(File.Exists) ? 0 : unit);
            reclaim.Context.TransactionBoundary = phase => { if (phase == "file-verified") keptBlocks ??= staleBlocks.Count(File.Exists); };
            await reclaim.Update();
            tests.Check("A tight installation stops reclaiming once the first block funds the write", keptBlocks == 1);
            tests.Check("A tight installation finishes normal cache cleanup after updating",
                !staleBlocks.Any(File.Exists) && Paths.Version(tightCache.ClientDirectory("global")) == global.Version);
        }
        using (var startup = TestFixtures.CreateIdleEngine(tightCache, Source()))
        {
            string installedBlock = Path.Combine(tightCache.CacheDir, "chunks", cn.Entries[1].Md5 + ".chunk");
            Write(installedBlock, source.Data[cn.Entries[1].Md5]);
            Write(staleBlock, unused);
            startup.Context.AvailableSpace = () => File.Exists(staleBlock) ? Preflight.Reserve - 1 : long.MaxValue;
            await startup.Update();
            tests.Check("Startup frees only obsolete verified blocks to reach the reserve", !File.Exists(staleBlock) && File.Exists(installedBlock));
            TestFixtures.MarkPending(tightCache);
            Write(staleBlock, unused);
            tests.Check("Startup never reclaims blocks from an interrupted transaction",
                await TestRun.FailsWithAsync<Preflight.Shortage>(startup.Update) && File.Exists(staleBlock) && File.Exists(tightCache.Layout.TransactionFile));
        }
        var shortageLog = new List<string>();
        using (var low = TestFixtures.CreateIdleEngine(reuse, Source(), report: shortageLog.Add))
        {
            string kept = Path.Combine(reuse.CacheDir, "chunks", cn.Entries[1].Md5 + ".chunk");
            Write(kept, source.Data[cn.Entries[1].Md5]);
            low.Context.AvailableSpace = () => Preflight.Reserve + unit - 1;
            // A readable change journal can already have saved scan snapshots in the same database.
            string resourceDb = Path.Combine(reuse.DataDir, WorkspaceLayout.ResourceIndex);
            tests.Check("An unfunded first write stops before building the block index",
                await TestRun.FailsWithAsync(low.Update, e => e is IOException && e.Message.Contains("磁盘空间不足")
                    && e.Message.Contains("还需腾出 1 MiB") && e.Message.Contains("清理下载缓存"))
                && File.Exists(kept) && (!File.Exists(resourceDb) || new TestDatabase(resourceDb)
                    .Read("SELECT 1 FROM catalogs UNION ALL SELECT 1 FROM blocks LIMIT 1") == ""));
            tests.Check("The shortfall is reported before cache inspection finishes",
                shortageLog.Any(line => line.Contains("还需腾出 1 MiB") && line.Contains("核对可清理")));
        }
        var estimate = await Update(reuse, Source(), Preflight.Reserve + unit);
        tests.Check("A missing client needs space only for unique files when its resources can be linked",
            estimate.PlannedBytes == unit && estimate.RebuildBytes == executable
            && Native.Stat(Paths.Safe(reuse.ClientDirectory("cn"), cn.Entries[1].Name)).Id
            == Native.Stat(Paths.Safe(reuse.ClientDirectory("global"), global.Entries[1].Name)).Id);
        var empty = await Update(SettingsAt("SpaceEmpty"), Source(), long.MaxValue);
        tests.Check("Space estimation counts a missing common resource and downloaded chunks once",
            empty.PlannedBytes == 2 * unit + Preflight.Allocated(cn.Entries[1].Size, unit)
            && empty.RebuildBytes == cn.Entries[1].Size + program.Size + executable);

        var fresh = SettingsAt("FreshShortfall");
        List<string> warnings = [];
        using (var install = Source())
        using (var engine = TestFixtures.CreateIdleEngine(fresh, install, report: warnings.Add))
        {
            foreach (var client in fresh.Clients)
                install[client.Id].Entries.Add(install.Data.AddFile("extra.bin", Seeded(client.Id.Length, 2 << 20)));
            engine.Context.AvailableSpace = () => Preflight.Reserve + (3 << 20);
            tests.Check("Combined fresh files stop before the first download when only one fits",
                await TestRun.FailsWithAsync<Preflight.Shortage>(engine.Update) && install.Requests.Count == 0
                && fresh.Clients.All(x => !File.Exists(Path.Combine(x.Directory, "extra.bin"))));
            tests.Check("Repeating a short installation still warns before any payload is written",
                await TestRun.FailsWithAsync<Preflight.Shortage>(engine.Update) && install.Requests.Count == 0
                && warnings.Count(x => x.StartsWith("空间预警：")) == 2);
            engine.Context.AvailableSpace = () => long.MaxValue;
            await engine.Update();
            tests.Check("Freeing space resumes the same installation without another setup",
                !File.Exists(fresh.Layout.TransactionFile) && fresh.Clients.All(x => File.Exists(Path.Combine(x.Directory, "extra.bin"))));
        }

        var sequential = SettingsAt("SequentialReplacements");
        TestFixtures.InitializeClients(sequential, "0.0.0");
        var replacements = Source();
        foreach (var client in sequential.Clients)
        {
            var files = replacements[client.Id].Entries;
            Write(Paths.Safe(client.Directory, files[0].Name), new byte[1 << 20]);
            Write(Paths.Safe(client.Directory, files[1].Name), replacements.Data[files[1].Md5]);
            files[0] = replacements.Data.AddFile(files[0].Name, Enumerable.Repeat((byte)client.Id.Length, 1 << 20).ToArray());
        }
        var orphanPath = sequential.Layout.ObjectPath(digest);
        new SharedPool(new(sequential, _ => { }, default, replacements)).Ensure();
        Write(orphanPath, "orphan");
        static async Task SimulateSpace(Workspace settings, Official source, long free, long changePerFile, Action<string>? report = null)
        {
            using var engine = TestFixtures.CreateIdleEngine(settings, source, report: report);
            engine.Context.AvailableSpace = () => free;
            engine.Context.TransactionBoundary = phase => { if (phase == "file-verified") free += changePerFile; };
            await engine.Update();
        }
        var peaks = new List<string>();
        await SimulateSpace(sequential, replacements, 128L << 20, -(1 << 20), peaks.Add);
        tests.Check("A roomy update collects unused pool objects once during final cleanup",
            !File.Exists(orphanPath) && peaks.Count(x => x.StartsWith("检查可清理的共享资源")) == 1);
        double serialPeak = 1 + ResumeJournal.PeakAllocation(1, Native.AllocationUnit(sequential.CacheDir)) / 1048576.0;
        tests.Check("Serial replacements need one new file and one journal budget before releasing the old one",
            peaks.Any(s => s.Contains("待新增 2.0 MiB") && s.Contains($"额外占用峰值 {serialPeak:F1} MiB")));
        tests.Check("An update reports its space budget without a disk sampling notice",
            !peaks.Any(s => s.StartsWith("磁盘采样：")));

        var constrained = SettingsAt("PaidRelease");
        TestFixtures.InitializeClients(constrained, "0.0.0");
        var paid = Source();
        foreach (var client in constrained.Clients)
        {
            var files = paid[client.Id].Entries;
            Write(Paths.Safe(client.Directory, files[1].Name), paid.Data[files[1].Md5]);
            if (client.Id == "global") Write(Paths.Safe(client.Directory, files[0].Name), new byte[4 << 20]);
            files[0] = paid.Data.AddFile(files[0].Name, new byte[(client.Id == "cn" ? 2 : 1) << 20]);
        }
        await SimulateSpace(constrained, paid, Preflight.Reserve + (1 << 20), 3 << 20);
        tests.Check("A smaller replacement can fund a larger installation in another region",
            Hashes.Digest(Paths.Safe(constrained.ClientDirectory("cn"), program.Name)) == paid["cn"].Entries[0].Md5);

        var tight = SettingsAt("ReleaseFirst");
        TestFixtures.InitializeClients(tight, "0.0.0");
        InstallCn(tight);
        Write(Paths.Safe(tight.ClientDirectory("cn"), program.Name), "damaged");
        string replace = Paths.Safe(tight.ClientDirectory("global"), global.Entries[1].Name);
        Write(replace, new byte[1 << 20]);
        new SharedPool(new(tight, _ => { }, default, source)).Ensure();
        Write(tight.Layout.ObjectPath(digest), "orphan");
        var notices = new List<string>();
        using (var engine = TestFixtures.CreateIdleEngine(tight, Source(), report: notices.Add))
        {
            engine.Context.AvailableSpace = () => Preflight.Reserve + (Native.Stat(replace).Links > 1 ? unit * 2 : 0);
            await engine.Update();
        }
        tests.Check("Tight space still triggers early collection", notices.Count(x => x.StartsWith("检查可清理的共享资源")) == 2);
        tests.Check("A verified link releases space before either client's executable needs it",
            notices.Any(x => x.StartsWith("空间估算完成") && x.Contains("预计可完成") && x.Contains("可回收 1.0 MiB")) && Native.Stat(replace).Links == 3);

        var resume = SettingsAt("Resume");
        InstallCn(resume);
        string runtime = Path.Combine(resume.ClientDirectory("cn"), "UserData", "prefs.txt");
        Write(runtime, "old preferences");
        tests.Check("Cancellation records pending work without advancing the version",
            await TestFixtures.CancelAfterPreparation(resume, Source("2.0.0"))
            && Paths.Version(resume.ClientDirectory("cn")) == "1.0.0" && File.Exists(resume.Layout.TransactionFile));
        string stage = resume.ClientDirectory("cn");
        string stageId = Native.Stat(Paths.Safe(stage, program.Name)).Id;
        Write(runtime, "new preferences");
        string obsolete = Path.Combine(stage, "obsolete.bin");
        Write(obsolete, "obsolete prepared file");
        File.SetAttributes(obsolete, FileAttributes.ReadOnly);
        await Update(resume, Source("2.0.0"));
        tests.Check("Resuming reuses verified prepared files without replacing their file identities", Native.Stat(Paths.Safe(resume.ClientDirectory("cn"), program.Name)).Id == stageId);
        tests.Check("Resume leaves runtime data and unrelated files untouched", File.ReadAllText(runtime) == "new preferences"
            && File.ReadAllText(obsolete) == "obsolete prepared file" && resume.Clients.All(x => Paths.Version(x.Directory) == "2.0.0"));

        var damaged = SettingsAt("DamagedStage");
        TestRun.Assert(await TestFixtures.CancelAfterPreparation(damaged, Source()));
        string damagedExe = Paths.Safe(damaged.ClientDirectory("cn"), program.Name);
        File.WriteAllBytes(damagedExe, new byte[program.Size]);
        File.SetAttributes(damagedExe, FileAttributes.ReadOnly);
        await Update(damaged, Source());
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
        var interrupted = SettingsAt("SdkKill");
        Directory.CreateDirectory(interrupted.Root);
        CrashRecoveryTests.Interrupt("--sdk-child", interrupted.Root, 20);
        string sdkFolder = Path.Combine(interrupted.CacheDir, "sdk");
        string interruptedStage = Directory.GetDirectories(sdkFolder, "*.part").Single();
        string stagePersonal = Path.Combine(interruptedStage, "stagePersonal.txt");
        Write(stagePersonal, "keep");
        tests.Check("Unknown files prevent automatic component staging cleanup",
            SdkPackageCache.ClearInterrupted(interrupted, default, _ => { }) == 0 && File.ReadAllText(stagePersonal) == "keep");
        File.Delete(stagePersonal);
        tests.Check("Identified component staging survives a kill and is safely reclaimed",
            SdkPackageCache.ClearInterrupted(interrupted, default, _ => { }) > 0 && !Directory.Exists(interruptedStage));
        int calls = source.Requests.Count;
        long sdkFree = Preflight.Reserve;
        string limitedCache = Path.Combine(root, "SdkLow");
        var limited = new SdkPackageCache(source, limitedCache, interrupted.Game) { FreeSpace = () => sdkFree };
        Task<ChannelSdk> ResolveLimited() => limited.ResolvePackage(sdk, _ => { }, default);
        tests.Check("Component download respects the disk reserve", await TestRun.FailsWithAsync<IOException>(ResolveLimited) && source.Requests.Count == calls);
        sdkFree += Preflight.Allocated(sdk.Size, unit);
        var plugin = sdk with { Files = [new() { Name = "test.dll", Size = 4 }] };
        tests.Check("Plugin preflight includes unpacked files before download", await TestRun.FailsWithAsync<IOException>(
            () => limited.ResolvePackage(plugin, _ => { }, default, plugin: true)) && source.Requests.Count == calls);
        string cachedArchive = Path.Combine(limitedCache, "sdk", sdk.Md5 + ".zip");
        Write(cachedArchive, sdkArchive);
        sdkFree = Preflight.Reserve;
        tests.Check("Low space before extraction preserves the verified archive", await TestRun.FailsWithAsync<IOException>(ResolveLimited) && File.Exists(cachedArchive));
        sdkFree += 1024 * 1024;
        tests.Check("Space recovery reuses the archive without downloading", (await ResolveLimited()).Files.Count == 2 && source.Requests.Count == calls);
        using (var verified = new Hashes(interrupted.DataDir))
        {
            using (var metrics = OperationMetrics.Start())
            {
                var warm = await limited.ResolvePackage(sdk, _ => { }, default, hashes: verified);
                tests.Check("The SDK cache is verified once and reused when resolving installation sources",
                    warm.Files.All(file => verified.Matches(limited.FilePath(warm, file), file))
                    && metrics.HashBytes == warm.Files.Sum(file => file.Size));
            }
        }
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
                resolved.Sdk!.Files.Count == 2 && !File.Exists(Path.Combine(cache, "sdk", sdk.Md5 + ".zip"))
                && resolved.Sdk.Files.All(f => Hashes.Digest(Path.Combine(sdkRoot, f.Name)) == f.Md5));
        }
        string sdkCacheRoot = Path.Combine(root, "IncompleteSdk");
        var sdkCache = new SdkPackageCache(source, sdkCacheRoot, GameCatalog.Get("genshin"));
        var packageManifest = new Manifest { Sdk = sdk };
        var completeSdk = (await sdkCache.Resolve(packageManifest, _ => { }, default)).Sdk!;
        string zip = Path.Combine(sdkCacheRoot, "sdk", sdk.Md5 + ".zip"), alias = Path.Combine(sdkCacheRoot, "personal.zip");
        Write(alias, sdkArchive);
        Native.Link(alias, zip);
        await sdkCache.Resolve(packageManifest, _ => { }, default);
        tests.Check("Retiring a cached component preserves a hard-linked archive", File.Exists(zip) && File.ReadAllBytes(alias).SequenceEqual(sdkArchive));
        File.Delete(zip);
        Write(zip, sdkArchive);
        await sdkCache.Resolve(packageManifest, _ => { }, default);
        tests.Check("A verified SDK cache retires a leftover private archive", !File.Exists(zip));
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
        Write(chunkPath, FixtureBytes.Seeded(444, 8193));
        string survivorLink = Path.Combine(packages, "keep.bin");
        Native.Link(chunkPath, survivorLink);
        string sparsePath = Path.Combine(cacheSettings.CacheDir, "chunks", new string('d', 32) + ".chunk");
        using (var sparse = File.Create(sparsePath))
        {
            if (!Native.MakeSparse(sparse.SafeFileHandle)) throw new IOException("Cannot create sparse fixture.");
            sparse.SetLength(8 << 20);
            sparse.WriteByte(1);
        }
        tests.Check("Sparse estimates keep the actual allocation", Native.TryStat(sparsePath, true) == Native.Stat(sparsePath));
        string binary = Path.Combine(manifestDir, $"manifest-{Hashes.Digest(sdkArchive)}.bin");
        string unknown = Path.Combine(manifestDir, $"manifest-{oldHash}.bin");
        Write(binary, sdkArchive);
        Write(unknown, "keep");
        var installed = new Manifest { Sdk = sdk, CachedManifests = [current] };
        var early = SettingsAt("EarlyArchive");
        string Archive(string text)
        {
            string path = Path.Combine(early.CacheDir, "sdk", Hashes.Digest(Encoding.UTF8.GetBytes(text)) + ".zip");
            Write(path, text);
            return path;
        }
        string stale = Archive("obsolete"), activeArchive = Archive("activeArchive"), occupied = Archive("linked");
        string foreignArchive = Archive("other game"), invalid = Archive("invalid");
        Native.Link(occupied, occupied + ".link");
        Write(invalid, "wrong");
        Json.Write(Path.Combine(Path.ChangeExtension(foreignArchive, null)!, SdkPackageCache.MarkerFile),
            new SdkCacheMarker(SdkPackageCache.ToolName, sdk with { Md5 = Path.GetFileNameWithoutExtension(foreignArchive) }, "starrail"));
        var pluginArchive = new Manifest { CachedManifests = [current] };
        pluginArchive.Plugins.Add("activeArchive", sdk with { Md5 = Path.GetFileNameWithoutExtension(activeArchive) });
        string CacheManifest(string text)
        {
            string path = Path.Combine(early.Layout.Manifests, $"manifest-{Hashes.Digest(Encoding.UTF8.GetBytes(text))}.bin");
            Write(path, text);
            return path;
        }
        string firstBin = CacheManifest("one"), secondBin = CacheManifest("two");
        void Relieve() => CacheMaintenance.Run(early, [installed, pluginArchive], false, default, _ => { }, [], () => true);
        Relieve();
        tests.Check("Early archive cleanup protects other regions, foreign owners, hardlinks and mismatched bytes",
            !File.Exists(stale) && new[] { activeArchive, occupied, foreignArchive, invalid, firstBin, secondBin }.All(File.Exists));
        Relieve();
        tests.Check("Obsolete manifest cleanup stops after the first sufficient release", File.Exists(firstBin) != File.Exists(secondBin));
        long CacheBytes() => Paths.Files(cacheSettings.CacheDir).Concat(Paths.Files(manifestDir)).Sum(path => Native.Stat(path).Allocation);
        long beforeCleanup = CacheBytes() - Native.Stat(survivorLink).Allocation;
        long removed = CacheMaintenance.Run(cacheSettings, [installed], true, default, _ => { });
        tests.Check("Cleanup counts sparse allocation and skips a surviving hardlink", File.Exists(survivorLink) && removed == beforeCleanup - CacheBytes());
        tests.Check("Only unreferenced binary manifests matching their own digest are removed", !File.Exists(binary) && File.ReadAllText(unknown) == "keep");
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
        CacheMaintenance.Run(cacheSettings, [installed, installed with { }, installed with { CachedManifests = [old] }], true, default, _ => { });
        tests.Check("Shared and separately loaded manifest references both protect cached names",
            File.Exists(Path.Combine(manifestDir, old)) && File.Exists(Path.Combine(manifestDir, current)));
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
    }

    static MultiGameOfficial Source(string version = "1.0.0")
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
