using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HoYoShared.Core;
using ZstdSharp;
using ZstdSharp.Unsafe;

internal static class MultiGameTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        bool Reject(Action action)
        {
            try { action(); return false; }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidDataException) { return true; }
        }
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
        tests.Check("Multi-category selection includes BH3 assets and ZZZ chapter audio", () => SophonCategories.Select(categories.RootElement, ["zh-cn"], true).SetEquals(["game", "asb", "10100", "zh-cn-10100"]));
        tests.Check("Games without separate audio select every full resource category", () => SophonCategories.Select(categories.RootElement, ["zh-cn"], false).SetEquals(["game", "asb", "10100"]));
        tests.Check("Missing audio cannot silently produce an incomplete client", () => Reject(() => SophonCategories.Select(categories.RootElement, ["ko-kr"], true)));
        using var unsafeCategory = JsonDocument.Parse("""{"categories":[{"matching_field":"../outside","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_FULL"]}]}""");
        tests.Check("Category names cannot escape the metadata cache", () => Reject(() => SophonCategories.Select(unsafeCategory.RootElement, [], false)));
        tests.Check("BH3 regional channels have distinct package identities", () => GameCatalog.Get("honkai3").Clients.Select(x => x.GameId).Distinct().Count() == 6);
        using (var compressor = new Compressor())
        {
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            byte[] tiny = Enumerable.Repeat((byte)42, 252).ToArray(), packed = compressor.Wrap(tiny).ToArray();
            tests.Check("Tiny Zstandard manifests without a frame size decode into the declared buffer", () => Official.Decode(packed, new() { Compression = 1 }, tiny.Length).SequenceEqual(tiny));
            tests.Check("Unknown frame sizes cannot overflow the declared output buffer", () => Reject(() => Official.Decode(packed, new() { Compression = 1 }, tiny.Length - 1)));
        }
        tests.Check("Other-game official CDNs remain subject to strict host boundaries", () =>
        {
            Official.ValidateUrl(new Uri("https://autopatchcn.bhsr.com/manifest"));
            Official.ValidateUrl(new Uri("https://autopatchos.zenlesszonezero.com/manifest"));
            return Reject(() => Official.ValidateUrl(new Uri("https://autopatchcn.bhsr.com.attacker.invalid/manifest")));
        });

        string selectionRoot = Path.Combine(temporaryRoot, "Selections");
        var zzz = GameCatalog.Get("zzz"); var zzzCn = zzz.Client("cn");
        Directory.CreateDirectory(Path.Combine(selectionRoot, zzzCn.DataDirectory, "Persistent"));
        var selection = new Manifest
        {
            Entries = [new() { Name = "ZenlessZoneZero.exe", Category = "game" }, new() { Name = "ZenlessZoneZero_Data/StreamingAssets/chapter.usm", Category = "10100" }],
            FullOnlyCategories = ["10100"]
        };
        string scenarioPath = Paths.Safe(selectionRoot, "ZenlessZoneZero_Data/Persistent/KBasePackage");
        File.WriteAllText(scenarioPath, """{"packageType":"BASE"}""");
        tests.Check("A ZZZ base package does not re-download full-only chapters", () => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection).Files.Single().Name == "ZenlessZoneZero.exe");
        File.WriteAllText(scenarioPath, """{"packageType":"FULL"}""");
        string categoryPath = Paths.Safe(selectionRoot, "ZenlessZoneZero_Data/Persistent/res_category_launcher");
        File.WriteAllText(categoryPath, """{"category":"10100","is_delete":true}""");
        tests.Check("Explicit chapter deletions are preserved in the installed manifest", () => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection).ExcludedCategories.SequenceEqual(["10100"]));
        File.WriteAllText(categoryPath, """{"category":"game","is_delete":true}""");
        tests.Check("Deletion records cannot omit the game's executable", () => Reject(() => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection)));
        string railBlacklist = Paths.Safe(selectionRoot, "StarRail_Data/Persistent/DownloadBlacklist.json");
        Directory.CreateDirectory(Path.GetDirectoryName(railBlacklist)!);
        File.WriteAllText(railBlacklist, """{"fileName":"StarRail_Data/StreamingAssets/story.usm"}""");
        var railSelection = new Manifest { Entries = [new() { Name = "StarRail.exe" }, new() { Name = "StarRail_Data/StreamingAssets/story.usm" }] };
        tests.Check("Star Rail respects deleted story-resource records", () => ResourceSelection.Apply(GameCatalog.Get("starrail"), GameCatalog.Get("starrail").Client("cn"), selectionRoot, railSelection).Files.Single().Name == "StarRail.exe");
        File.WriteAllText(railBlacklist, """{"fileName":"../outside"}""");
        tests.Check("Local resource records cannot escape the client root", () => Reject(() => ResourceSelection.Apply(GameCatalog.Get("starrail"), GameCatalog.Get("starrail").Client("cn"), selectionRoot, railSelection)));

        byte[] resource = Encoding.UTF8.GetBytes("identical immutable fixture content across channels and games");
        byte[] executable = Encoding.UTF8.GetBytes("independent executable fixture");
        const string domestic = "https://fixture.mihoyo.com", overseas = "https://fixture.hoyoverse.com";
        var resourceIds = new HashSet<string>();
        foreach (var game in GameCatalog.All)
        {
            string root = Path.Combine(temporaryRoot, "Games", game.Id);
            var settings = TestFixtures.Workspace(root, game.Id, "cn", "global");
            Directory.CreateDirectory(settings.DataDir);
            foreach (var client in settings.ClientsInOrder)
            {
                Directory.CreateDirectory(client.Directory);
                File.WriteAllText(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=0.1.0\n");
            }
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            var cn = game.Client("cn"); var global = game.Client("global");
            string bundleName = "/StreamingAssets/Asb/common" + (game.Id == "starrail" ? ".block" : game.Id == "genshin" ? ".blk" : ".unity3d");
            var cnManifest = TestFixtures.ClientManifest(cn, "2.0.0", bundleName, resource, executable, domestic);
            var glManifest = TestFixtures.ClientManifest(global, game.Id is "genshin" or "honkai3" ? "1.0.0" : "2.0.0",
                bundleName, resource, executable, overseas);
            using var source = new MultiGameOfficial(game, new() { ["cn"] = cnManifest, ["global"] = glManifest }, new() { [Hashes.Digest(resource)] = resource, [Hashes.Digest(executable)] = executable });
            using var engine = new Engine(settings, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
            var result = engine.Update().GetAwaiter().GetResult();
            tests.Check(game.Id + " returns the committed version and sharing statistics", () =>
                result.Version == (cnManifest.Version == glManifest.Version ? cnManifest.Version : "mixed") &&
                result.SharedFiles == 1 && result.SharedBytes == resource.Length && result.SavedBytes == resource.Length &&
                !File.Exists(Path.Combine(settings.DataDir, "state.json")));
            var cnp = settings.ClientsInOrder.Single(x => x.Info.Id == "cn");
            var glp = settings.ClientsInOrder.Single(x => x.Info.Id == "global");
            var shared = Native.Stat(Paths.Safe(cnp.Directory, cnManifest.Entries[0].Name));
            resourceIds.Add(shared.Id);
            tests.Check(game.Id + " uses its own static-resource policy and real hardlinks", () => shared.Links == 3 && shared.Id == Native.Stat(Paths.Safe(glp.Directory, glManifest.Entries[0].Name)).Id);
            tests.Check(game.Id + " keeps executable files independent", () => Native.Stat(Path.Combine(cnp.Directory, cn.Executable)).Id != Native.Stat(Path.Combine(glp.Directory, global.Executable)).Id);
            tests.Check(game.Id + " writes each channel's own version and identity", () => Paths.Version(cnp.Directory) == cnManifest.Version && Paths.Version(glp.Directory) == glManifest.Version && Paths.ConfigValue(glp.Directory, "game_biz") == global.RecordBiz);
            tests.Check(game.Id + " downloads common data through the domestic provider", () => source.Requests.All(x => x.Contains("mihoyo.com")));
            if (game.HasAudioPackages)
                tests.Check(game.Id + " writes the declared audio marker for a new client", () => File.ReadAllText(Paths.Safe(glp.Directory, global.DataDirectory + "/" + game.AudioScanPath)).Trim() == "Chinese");
            var checkedClients = engine.CheckAsync().GetAwaiter().GetResult().Clients;
            tests.Check(game.Id + " verifies both installed client manifests", () => checkedClients.Count == 2 && checkedClients.All(x => x.VerifiedFiles > 0 && x.FailedFiles.Count == 0));
            tests.Check(game.Id + " rejects foreign-game static paths", () => !game.CanShare(cnManifest.Entries[0] with { Name = (game.Id == "genshin" ? "StarRail_Data" : "YuanShen_Data") + "/StreamingAssets/common.unity3d" }));
            tests.Check(game.Id + " maintains isolated transaction ownership", () => !File.Exists(settings.Layout.TransactionFile) && Json.Read<PoolMarker>(Path.Combine(settings.SharedDir, WorkspaceLayout.PoolMarker))?.GameId == game.Id);
            if (game.Id == "starrail")
            {
                var layout = settings.Layout;
                string transaction = Guid.NewGuid().ToString("N");
                var originalIds = settings.ClientsInOrder.ToDictionary(x => x.Info.Id, x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id);
                var items = settings.ClientsInOrder.Select(x => new SwitchItem(x.Info.Id, x.Directory, layout.Stage(x.Info.Id), layout.Backup(transaction, x.Info.Id), true)).ToList();
                foreach (var item in items)
                {
                    Directory.CreateDirectory(item.Stage);
                    Json.Write(Path.Combine(item.Stage, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, transaction, item.Region, game.Id));
                }
                Directory.Move(items[0].Root, items[0].Backup);
                Directory.Move(items[0].Stage, items[0].Root);
                Directory.Move(items[1].Root, items[1].Backup);
                Json.Write(layout.TransactionFile, new Transaction(transaction, "switching", items));
                engine.Transactions.Recover();
                tests.Check("New game-layout transactions restore original executable identities", () => settings.ClientsInOrder.All(x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == originalIds[x.Info.Id]));
                engine.Update().GetAwaiter().GetResult();
                tests.Check("New-layout interrupted transactions can resume and clean their own backups", () => !File.Exists(layout.TransactionFile) && !Directory.EnumerateFileSystemEntries(settings.BackupDir).Any());
            }
        }
        tests.Check("Identical bytes from different games remain separate objects", () => resourceIds.Count == GameCatalog.All.Count);

        var rail = GameCatalog.Get("starrail");
        string singleRoot = Path.Combine(temporaryRoot, "SingleClient");
        var single = TestFixtures.Workspace(singleRoot, rail.Id, "global");
        Directory.CreateDirectory(single.Clients[0].Directory);
        var railFile = TestFixtures.FileEntry("StarRail_Data/StreamingAssets/single.unity3d", resource, domestic);
        var singleCn = new Manifest { Version = "2.0.0", Entries = [railFile, TestFixtures.FileEntry("StarRail.exe", executable, domestic)] };
        using (var source = new MultiGameOfficial(rail, new() { ["cn"] = singleCn, ["global"] = singleCn }, new() { [Hashes.Digest(resource)] = resource, [Hashes.Digest(executable)] = executable }))
        using (var engine = new Engine(single, _ => { }, source: source) { Context = { IdleCheck = () => { } } })
        {
            engine.Update().GetAwaiter().GetResult();
            tests.Check("A single overseas client can use CN downloads without installing CN", () => single.ClientsInOrder.Count == 1 && !File.Exists(single.Layout.Manifest("cn")) && source.Requests.All(x => x.Contains("mihoyo.com")));
        }
        tests.Check("Duplicate channels are rejected before resource operations", () => Reject(() => new Workspace(single.Root, single.Config with { Clients = [single.Clients[0], single.Clients[0]] }).Validate()));
        tests.Check("Invalid operation values are rejected", () => Reject(() => ManagerActions.ExecuteAsync(single, (ManagerAction)(-1), _ => { }).GetAwaiter().GetResult()));

        byte[] login = Encoding.UTF8.GetBytes("Star Rail Bilibili channel SDK fixture");
        using var archiveStream = new MemoryStream();
        using (var zip = new ZipArchive(archiveStream, ZipArchiveMode.Create, true))
        {
            using (var output = zip.CreateEntry("StarRail_Data/Plugins/PCGameSDK.dll").Open()) output.Write(login);
            using var writer = new StreamWriter(zip.CreateEntry("sdk_pkg_version").Open());
            writer.WriteLine(JsonSerializer.Serialize(new { remoteName = "StarRail_Data/Plugins/PCGameSDK.dll", md5 = Hashes.Digest(login), fileSize = login.Length }));
        }
        byte[] archive = archiveStream.ToArray();
        var sdk = new ChannelSdk { Md5 = Hashes.Digest(archive), Size = archive.Length, Url = "https://fixture.mihoyo.com/sdk.zip", Version = "1.0.0" };
        using (var source = new MultiGameOfficial(rail, [], new() { ["sdk.zip"] = archive }))
        {
            string cache = Path.Combine(temporaryRoot, "MultiSdk");
            var resolved = new SdkPackageCache(source, cache, rail).Resolve(new() { Sdk = sdk }, _ => { }, default).GetAwaiter().GetResult();
            tests.Check("Channel SDK extraction follows the selected game's plugin roots", () => resolved.Sdk!.Files.Any(x => x.Name == "StarRail_Data/Plugins/PCGameSDK.dll"));
            tests.Check("A different game cannot adopt another game's SDK cache", () => Reject(() => new SdkPackageCache(source, cache, GameCatalog.Get("zzz")).Resolve(new() { Sdk = sdk }, _ => { }, default).GetAwaiter().GetResult()));
        }
        tests.Check("SDK static assets remain outside the sharing policy", () => !rail.CanShare(new() { Name = "StarRail_Data/StreamingAssets/MiHoYoSDKRes/login.unity3d" }));
        var duplicateWorkspace = Workspace.Create(Path.Combine(temporaryRoot, "OtherWorkspace"), "starrail", [new("cn", Path.Combine(temporaryRoot, "Games", "starrail", "CN"))]);
        tests.Check("One client cannot belong to two managed workspaces", () => Reject(() => Library.ValidateOwnership(duplicateWorkspace, [new("starrail", Path.Combine(temporaryRoot, "Games", "starrail"))])));
        return tests.Passed;
    }
}

internal sealed class MultiGameOfficial(GameDefinition game, Dictionary<string, Manifest> manifests, Dictionary<string, byte[]> data) : Official(game)
{
    public List<string> Requests { get; } = [];
    public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(manifests[region]);
    public override Task<byte[]> Get(string url, int limit, CancellationToken token)
    {
        lock (Requests) Requests.Add(url);
        return Task.FromResult(data[url.Split('/').Last()]);
    }
}
