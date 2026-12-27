using ZstdSharp.Unsafe;

internal static class MultiGameTests
{
    sealed class SlowChina(GameDefinition game, Dictionary<string, Manifest> manifests, Dictionary<string, byte[]> data)
        : MultiGameOfficial(game, manifests, data)
    {
        readonly TaskCompletionSource third = TestRun.Signal();
        int active;
        public override async Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        {
            if (Interlocked.Increment(ref active) > 2) throw new InvalidOperationException("Too many concurrent manifests");
            try
            {
                if (region == "cn") await third.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                if (region == "jp") third.SetResult();
                return this[region];
            }
            finally { Interlocked.Decrement(ref active); }
        }
    }
    sealed class OfflineChina(GameDefinition game, Manifest global, Dictionary<string, byte[]> data, bool blockGlobal = false)
        : MultiGameOfficial(game, new() { ["global"] = global }, data)
    {
        public bool Cancelled;
        readonly TaskCompletionSource started = TestRun.Signal();
        public override async Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        {
            if (region == "cn")
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                throw new HttpRequestException("offline");
            }
            started.SetResult();
            if (blockGlobal)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
                finally { Cancelled = token.IsCancellationRequested; }
            }
            return this[region];
        }
    }
    public static async Task RunAsync(TestRun tests)
    {
        static bool Expected(Exception error) => error is IOException or ArgumentException or InvalidDataException;
        static bool Reject(Action action) => TestRun.FailsWith(action, Expected);
        using var categories = JsonDocument.Parse("""
            {"categories":[
              {"matching_field":"game","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_FULL"]},
              {"matching_field":"asb","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_FULL"]},
              {"matching_field":"10100","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_FULL"]},
              {"matching_field":"zh-cn-10100","type":"CATEGORY_TYPE_AUDIO","scenarios":["CATEGORY_SCENARIO_FULL"]},
              {"matching_field":"en-us","type":"CATEGORY_TYPE_AUDIO","scenarios":["CATEGORY_SCENARIO_FULL"]},
              {"matching_field":"preview","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_BASE"]}
            ]}
            """);
        var (selected, fullOnly) = SophonCategories.Select(categories.RootElement, ["zh-cn"], true);
        tests.Check("Multi-category selection includes BH3 assets and ZZZ chapter audio", selected.SetEquals(["game", "asb", "10100", "zh-cn-10100"]));
        tests.Check("Base package exclusions also retain unselected audio categories",
            fullOnly.SequenceEqual(["game", "asb", "10100", "zh-cn-10100", "en-us"]));
        tests.Check("Games without separate audio select every full resource category", SophonCategories.Select(categories.RootElement, ["zh-cn"], false).Wanted.SetEquals(["game", "asb", "10100"]));
        tests.Check("Missing audio cannot silently produce an incomplete client", Reject(() => SophonCategories.Select(categories.RootElement, ["ko-kr"], true)));
        using var audioOnly = JsonDocument.Parse("""{"categories":[{"matching_field":"zh-cn","type":"CATEGORY_TYPE_AUDIO","scenarios":["CATEGORY_SCENARIO_FULL"]}]}""");
        tests.Check("Audio alone cannot replace the game resource category", Reject(() => SophonCategories.Select(audioOnly.RootElement, ["zh-cn"], true)));
        using var unsafeCategory = JsonDocument.Parse("""{"categories":[{"matching_field":"../outside","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_FULL"]}]}""");
        tests.Check("Category names cannot escape the metadata cache", Reject(() => SophonCategories.Select(unsafeCategory.RootElement, [], false)));
        tests.Check("BH3 regional channels have distinct package identities", GameCatalog.Get("honkai3").Clients.Select(x => x.GameId).Distinct().Count() == 6);
        using (var compressor = new Compressor())
        {
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            byte[] tiny = Enumerable.Repeat((byte)42, 252).ToArray(), packed = compressor.Wrap(tiny).ToArray();
            tests.Check("Tiny Zstandard manifests without a frame size decode into the declared buffer", Official.Decode(packed, new() { Compression = 1 }, tiny.Length).SequenceEqual(tiny));
            tests.Check("Unknown frame sizes cannot overflow the declared output buffer", Reject(() => Official.Decode(packed, new() { Compression = 1 }, tiny.Length - 1)));
        }
        Official.ValidateUrl(new Uri("https://autopatchcn.bhsr.com/manifest"));
        Official.ValidateUrl(new Uri("https://autopatchos.zenlesszonezero.com/manifest"));
        tests.Check("Other-game official CDNs remain subject to strict host boundaries",
            Reject(() => Official.ValidateUrl(new Uri("https://autopatchcn.bhsr.com.attacker.invalid/manifest"))));

        string selectionRoot = tests.PathFor("Selections");
        var zzz = GameCatalog.Get("zzz"); var zzzCn = zzz.Client("cn");
        Directory.CreateDirectory(Path.Combine(selectionRoot, zzzCn.DataDirectory, "Persistent"));
        var selection = new Manifest
        {
            Entries = [new() { Name = "ZenlessZoneZero.exe", Category = "game" }, new() { Name = "ZenlessZoneZero_Data/StreamingAssets/chapter.usm", Category = "10100" }],
            FullOnlyCategories = ["10100"]
        };
        string scenarioPath = Paths.Safe(selectionRoot, "ZenlessZoneZero_Data/Persistent/KBasePackage");
        File.WriteAllText(scenarioPath, """{"packageType":"BASE"}""");
        tests.Check("A ZZZ base package does not re-download full-only chapters", ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection).Files.Single().Name == "ZenlessZoneZero.exe");
        File.WriteAllText(scenarioPath, """{"packageType":"FULL"}""");
        string categoryPath = Paths.Safe(selectionRoot, "ZenlessZoneZero_Data/Persistent/res_category_launcher");
        File.WriteAllText(categoryPath, """{"category":"10100","is_delete":true}""");
        tests.Check("Explicit chapter deletions are preserved in the installed manifest", ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection).ExcludedCategories.SequenceEqual(["10100"]));
        File.WriteAllText(categoryPath, """{"category":"game","is_delete":true}""");
        tests.Check("Deletion records cannot omit the game's executable", Reject(() => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection)));
        var rail = GameCatalog.Get("starrail");
        string railBlacklist = Paths.Safe(selectionRoot, "StarRail_Data/Persistent/DownloadBlacklist.json");
        FixtureBytes.Write(railBlacklist, """{"fileName":"StarRail_Data/StreamingAssets/story.usm"}""");
        var railSelection = new Manifest { Entries = [new() { Name = "StarRail.exe" }, new() { Name = "StarRail_Data/StreamingAssets/story.usm" }] };
        tests.Check("Star Rail respects deleted story-resource records", ResourceSelection.Apply(rail, rail.Client("cn"), selectionRoot, railSelection).Files.Single().Name == "StarRail.exe");
        string line = File.ReadAllText(railBlacklist);
        foreach (string text in new[] { $"\n   [\n{line},\n{line}]", $" \n{line}\r\n   \n{line}\n" })
        {
            File.WriteAllText(railBlacklist, text, Encoding.Unicode);
            tests.Check("Multiline arrays and line records preserve encoding and deduplication",
                ResourceSelection.Apply(rail, rail.Client("cn"), selectionRoot, railSelection).ExcludedFiles.Count == 1);
        }
        File.WriteAllText(railBlacklist, line + "\n" + """{"fileName":"../outside"}""");
        tests.Check("Local resource records cannot escape the client root", Reject(() => ResourceSelection.Apply(rail, rail.Client("cn"), selectionRoot, railSelection)));

        byte[] resource = "identical immutable fixture content across channels and games"u8.ToArray();
        byte[] executable = "independent executable fixture"u8.ToArray();
        var payloads = new Dictionary<string, byte[]> { [Hashes.Digest(resource)] = resource, [Hashes.Digest(executable)] = executable };
        const string domestic = "https://fixture.mihoyo.com", overseas = "https://fixture.hoyoverse.com";
        string rollingRoot = tests.PathFor("RollingMetadata");
        var rolling = Workspace.Create(rollingRoot, "honkai3", GameCatalog.Get("honkai3").Clients.Select(c => new ClientPath(c.Id, Path.Combine(rollingRoot, c.Id))));
        var slow = new SlowChina(rolling.Game, rolling.Clients.ToDictionary(c => c.Id, c =>
            TestFixtures.ClientManifest(rolling.Game.Client(c.Id), "2.0.0", "/StreamingAssets/common.unity3d",
                resource, executable, c.Id == "cn" ? domestic : overseas)), payloads);
        using (var engine = TestFixtures.CreateIdleEngine(rolling, slow))
            tests.Check("A third region can finish before CN without changing download priority",
                (await engine.Update()).SharedFiles == 1 && slow.Requests.Count > 0 && slow.Requests.All(url => url.StartsWith(domestic)));
        var resourceIds = new HashSet<string>();
        foreach (var game in GameCatalog.All)
        {
            var settings = TestFixtures.Workspace(Path.Combine(tests.Root, "Games", game.Id), game.Id, "cn", "global");
            Directory.CreateDirectory(settings.DataDir);
            TestFixtures.InitializeClients(settings, "0.1.0");
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            var cn = game.Client("cn"); var global = game.Client("global");
            string bundleName = "/StreamingAssets/Asb/common" + (game.Id == "starrail" ? ".block" : game.Id == "genshin" ? ".blk" : ".unity3d");
            var cnManifest = TestFixtures.ClientManifest(cn, "2.0.0", bundleName, resource, executable, domestic);
            var glManifest = TestFixtures.ClientManifest(global, game.Id is "genshin" or "honkai3" ? "1.0.0" : "2.0.0",
                bundleName, resource, executable, overseas);
            var source = new MultiGameOfficial(game, new() { ["cn"] = cnManifest, ["global"] = glManifest }, payloads);
            using var engine = TestFixtures.CreateIdleEngine(settings, source);
            var result = await engine.Update();
            tests.Check(game.Id + " returns the committed version and sharing statistics",
                result.Version == (cnManifest.Version == glManifest.Version ? cnManifest.Version : "mixed") &&
                result.SharedFiles == 1 && result.SharedBytes == resource.Length && result.SavedBytes == resource.Length &&
                !File.Exists(Path.Combine(settings.DataDir, "state.json")));
            string cnRoot = settings.ClientDirectory("cn");
            string globalRoot = settings.ClientDirectory("global");
            var shared = Native.Stat(Paths.Safe(cnRoot, cnManifest.Entries[0].Name));
            resourceIds.Add(shared.Id);
            tests.Check(game.Id + " uses its own static-resource policy and real hardlinks", shared.Links == 3 && shared.Id == Native.Stat(Paths.Safe(globalRoot, glManifest.Entries[0].Name)).Id);
            tests.Check(game.Id + " keeps executable files independent", Native.Stat(Path.Combine(cnRoot, cn.Executable)).Id != Native.Stat(Path.Combine(globalRoot, global.Executable)).Id);
            var globalConfig = Paths.ReadConfig(globalRoot);
            tests.Check(game.Id + " writes each channel's own version and identity", Paths.Version(cnRoot) == cnManifest.Version
                && globalConfig["game_version"] == glManifest.Version && globalConfig["game_biz"] == global.RecordBiz);
            tests.Check(game.Id + " downloads common data through the domestic provider", source.Requests.All(x => x.Contains("mihoyo.com")));
            if (game.HasAudioPackages)
                tests.Check(game.Id + " writes the declared audio marker for a new client", File.ReadAllText(Paths.Safe(globalRoot, global.DataDirectory + "/" + game.AudioScanPath)).Trim() == "Chinese");
            var checkedClients = (await engine.CheckAsync()).Clients;
            tests.Check(game.Id + " verifies both installed client manifests", checkedClients.Count == 2 && checkedClients.All(x => x.VerifiedFiles > 0 && x.FailedFiles.Count == 0));
            tests.Check(game.Id + " rejects foreign-game static paths", !game.CanShare(cnManifest.Entries[0] with { Name = (game.Id == "genshin" ? "StarRail_Data" : "YuanShen_Data") + "/StreamingAssets/common.unity3d" }));
            tests.Check(game.Id + " maintains isolated transaction ownership", !File.Exists(settings.Layout.TransactionFile) && Json.Read<PoolMarker>(Path.Combine(settings.SharedDir, WorkspaceLayout.PoolMarker))?.GameId == game.Id);
            if (game.Id == "starrail")
            {
                var originalIds = settings.ClientsInOrder.ToDictionary(x => x.Info.Id, x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id);
                TestFixtures.MarkPending(settings);
                await engine.Update();
                tests.Check("Resume retains executable identities", settings.ClientsInOrder.All(x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == originalIds[x.Info.Id]));
                await engine.Update();
                tests.Check("Resume removes the update marker without creating backups", !File.Exists(settings.Layout.TransactionFile) && !Directory.Exists(Path.Combine(settings.Root, "Backups")));
            }
        }
        tests.Check("Identical bytes from different games remain separate objects", resourceIds.Count == GameCatalog.All.Count);

        var single = TestFixtures.Workspace(tests.PathFor("SingleClient"), rail.Id, "global");
        Directory.CreateDirectory(single.Clients[0].Directory);
        var singleCn = TestFixtures.ClientManifest(rail.Client("cn"), "2.0.0", "/StreamingAssets/single.unity3d", resource, executable, domestic);
        var overseasSource = new MultiGameOfficial(rail, new() { ["cn"] = singleCn, ["global"] = singleCn }, payloads);
        using (var engine = TestFixtures.CreateIdleEngine(single, overseasSource))
        {
            await engine.Update();
            tests.Check("A single overseas client can use CN downloads without installing CN", single.ClientsInOrder.Count == 1 && !File.Exists(single.Layout.Manifest("cn")) && overseasSource.Requests.All(x => x.Contains("mihoyo.com")));
        }
        var remote = TestFixtures.ClientManifest(rail.Client("global"), "2.0.0", "/StreamingAssets/single.unity3d", resource, executable, overseas);
        var offline = new OfflineChina(rail, remote, payloads);
        var onlyGlobal = TestFixtures.Workspace(tests.PathFor("OfflineChina"), rail.Id, "global");
        using (var engine = TestFixtures.CreateIdleEngine(onlyGlobal, offline))
            tests.Check("Parallel metadata requests allow a selected overseas client to survive CN network failure",
                (await engine.Update()).Version == remote.Version && offline.Requests.Count == 2
                && offline.Requests.All(url => url.StartsWith(overseas)) && !File.Exists(onlyGlobal.Layout.Manifest("cn")));
        var both = TestFixtures.Workspace(tests.PathFor("RequiredChina"), rail.Id, "cn", "global");
        var blocked = new OfflineChina(rail, remote, payloads, blockGlobal: true);
        using (var engine = TestFixtures.CreateIdleEngine(both, blocked))
            tests.Check("An unavailable selected client stops the update before creating a transaction",
                await TestRun.FailsWithAsync<HttpRequestException>(engine.Update) && !File.Exists(both.Layout.TransactionFile));
        tests.Check("A required failure cancels and drains the sibling before clearing the batch", blocked.Cancelled && blocked.ManifestBatch == null);
        tests.Check("Duplicate channels are rejected before resource operations", Reject(() => new Workspace(single.Root, single.Config with { Clients = [single.Clients[0], single.Clients[0]] })));
        tests.Check("Invalid operation values are rejected", await TestRun.FailsWithAsync(
                () => ManagerActions.ExecuteAsync(single, (ManagerAction)(-1), _ => { }), Expected));

        byte[] archive = TestFixtures.SdkArchive("StarRail_Data/Plugins/PCGameSDK.dll", "Star Rail Bilibili channel SDK fixture"u8.ToArray());
        var sdk = new ChannelSdk { Md5 = Hashes.Digest(archive), Size = archive.Length, Url = "https://fixture.mihoyo.com/sdk.zip", Version = "1.0.0" };
        using (var source = new MultiGameOfficial(rail, [], new() { ["sdk.zip"] = archive }))
        {
            string cache = tests.PathFor("MultiSdk");
            var resolved = await new SdkPackageCache(source, cache, rail).Resolve(new() { Sdk = sdk }, _ => { }, default);
            tests.Check("Channel SDK extraction follows the selected game's plugin roots", resolved.Sdk!.Files.Any(x => x.Name == "StarRail_Data/Plugins/PCGameSDK.dll"));
            tests.Check("A different game cannot adopt another game's SDK cache", await TestRun.FailsWithAsync(
                    () => new SdkPackageCache(source, cache, GameCatalog.Get("zzz")).Resolve(new() { Sdk = sdk }, _ => { }, default), Expected));
        }
        var upper = new Entry { Name = "StarRail_Data/StreamingAssets/audio.BLOCK" };
        tests.Check("The region-specific extension list accepts mixed case and excludes unrelated suffixes",
            rail.CanShare(upper) && !rail.CanShare(upper with { Name = upper.Name + ".bak" })
            && !rail.CanShare(upper with { Name = upper.Name + ".longer-than-the-stack-buffer" }));
        tests.Check("SDK static assets remain outside the sharing policy", !rail.CanShare(new() { Name = "StarRail_Data/StreamingAssets/MiHoYoSDKRes/login.unity3d" }));
        var duplicateWorkspace = Workspace.Create(tests.PathFor("OtherWorkspace"), "starrail", [new("cn", Path.Combine(tests.Root, "Games", "starrail", "CN"))]);
        tests.Check("One client cannot belong to two managed workspaces", Reject(() => Library.ValidateOwnership(duplicateWorkspace, [new("starrail", Path.Combine(tests.Root, "Games", "starrail"))])));
    }
}
