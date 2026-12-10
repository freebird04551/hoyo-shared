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
        int passed = 0;
        void Test(string name, Func<bool> check)
        {
            if (!check()) throw new Exception(name);
            passed++;
            Console.WriteLine("PASS " + name);
        }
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
        Test("Multi-category selection includes BH3 assets and ZZZ chapter audio", () => SophonCategories.Select(categories.RootElement, ["zh-cn"], true).SetEquals(["game", "asb", "10100", "zh-cn-10100"]));
        Test("Games without separate audio select every full resource category", () => SophonCategories.Select(categories.RootElement, ["zh-cn"], false).SetEquals(["game", "asb", "10100"]));
        Test("Missing audio cannot silently produce an incomplete client", () => Reject(() => SophonCategories.Select(categories.RootElement, ["ko-kr"], true)));
        using var unsafeCategory = JsonDocument.Parse("""{"categories":[{"matching_field":"../outside","type":"CATEGORY_TYPE_RESOURCE","scenarios":["CATEGORY_SCENARIO_FULL"]}]}""");
        Test("Category names cannot escape the metadata cache", () => Reject(() => SophonCategories.Select(unsafeCategory.RootElement, [], false)));
        Test("BH3 regional channels have distinct package identities", () => GameCatalog.Get("honkai3").Clients.Select(x => x.GameId).Distinct().Count() == 6);
        using (var compressor = new Compressor())
        {
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            byte[] tiny = Enumerable.Repeat((byte)42, 252).ToArray(), packed = compressor.Wrap(tiny).ToArray();
            Test("Tiny Zstandard manifests without a frame size decode into the declared buffer", () => Official.Decode(packed, new() { Compression = 1 }, tiny.Length).SequenceEqual(tiny));
            Test("Unknown frame sizes cannot overflow the declared output buffer", () => Reject(() => Official.Decode(packed, new() { Compression = 1 }, tiny.Length - 1)));
        }
        Test("Other-game official CDNs remain subject to strict host boundaries", () =>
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
        Test("A ZZZ base package does not re-download full-only chapters", () => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection).Files.Single().Name == "ZenlessZoneZero.exe");
        File.WriteAllText(scenarioPath, """{"packageType":"FULL"}""");
        string categoryPath = Paths.Safe(selectionRoot, "ZenlessZoneZero_Data/Persistent/res_category_launcher");
        File.WriteAllText(categoryPath, """{"category":"10100","is_delete":true}""");
        Test("Explicit chapter deletions are preserved in the installed manifest", () => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection).ExcludedCategories.SequenceEqual(["10100"]));
        File.WriteAllText(categoryPath, """{"category":"game","is_delete":true}""");
        Test("Deletion records cannot omit the game's executable", () => Reject(() => ResourceSelection.Apply(zzz, zzzCn, selectionRoot, selection)));
        string railBlacklist = Paths.Safe(selectionRoot, "StarRail_Data/Persistent/DownloadBlacklist.json");
        Directory.CreateDirectory(Path.GetDirectoryName(railBlacklist)!);
        File.WriteAllText(railBlacklist, """{"fileName":"StarRail_Data/StreamingAssets/story.usm"}""");
        var railSelection = new Manifest { Entries = [new() { Name = "StarRail.exe" }, new() { Name = "StarRail_Data/StreamingAssets/story.usm" }] };
        Test("Star Rail respects deleted story-resource records", () => ResourceSelection.Apply(GameCatalog.Get("starrail"), GameCatalog.Get("starrail").Client("cn"), selectionRoot, railSelection).Files.Single().Name == "StarRail.exe");
        File.WriteAllText(railBlacklist, """{"fileName":"../outside"}""");
        Test("Local resource records cannot escape the client root", () => Reject(() => ResourceSelection.Apply(GameCatalog.Get("starrail"), GameCatalog.Get("starrail").Client("cn"), selectionRoot, railSelection)));

        byte[] resource = Encoding.UTF8.GetBytes("identical immutable fixture content across channels and games");
        byte[] executable = Encoding.UTF8.GetBytes("independent executable fixture");
        Entry FileEntry(string name, byte[] data, bool china) => new()
        {
            Name = name, Md5 = Hashes.Digest(data), Size = data.Length,
            Chunks = [new() { Id = Hashes.Digest(data), Md5 = Hashes.Digest(data), Size = data.Length, CompressedSize = data.Length }],
            Download = new() { UrlPrefix = china ? "https://fixture.mihoyo.com" : "https://fixture.hoyoverse.com" }
        };
        var resourceIds = new HashSet<string>();
        foreach (var game in GameCatalog.All.Where(x => x.Id != "genshin"))
        {
            string root = Path.Combine(temporaryRoot, "Games", game.Id);
            var settings = Settings.Create(root, game.Id, [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
            Directory.CreateDirectory(settings.DataDir);
            foreach (var client in settings.ClientsInOrder)
            {
                Directory.CreateDirectory(client.Directory);
                File.WriteAllText(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=0.1.0\n");
            }
            Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings);
            var cn = game.Client("cn"); var global = game.Client("global");
            string bundleName = "/StreamingAssets/Asb/common" + (game.Id == "starrail" ? ".block" : ".unity3d");
            var cnManifest = new Manifest { Version = "2.0.0", Entries = [FileEntry(cn.DataDirectory + bundleName, resource, true), FileEntry(cn.Executable, executable, true)] };
            var glManifest = new Manifest { Version = game.Id == "honkai3" ? "1.0.0" : "2.0.0", Entries = [FileEntry(global.DataDirectory + bundleName, resource, false), FileEntry(global.Executable, executable, false)] };
            using var source = new MultiGameOfficial(game, new() { ["cn"] = cnManifest, ["global"] = glManifest }, new() { [Hashes.Digest(resource)] = resource, [Hashes.Digest(executable)] = executable });
            string? launched = null;
            using var engine = new Engine(settings, _ => { }, source: source) { IdleCheck = () => { }, ProcessLauncher = info => launched = info.FileName };
            engine.Update().GetAwaiter().GetResult();
            var cnp = settings.ClientsInOrder.Single(x => x.Info.Id == "cn");
            var glp = settings.ClientsInOrder.Single(x => x.Info.Id == "global");
            var shared = Native.Stat(Paths.Safe(cnp.Directory, cnManifest.Entries[0].Name));
            resourceIds.Add(shared.Id);
            Test(game.Id + " uses its own static-resource policy and real hardlinks", () => shared.Links == 3 && shared.Id == Native.Stat(Paths.Safe(glp.Directory, glManifest.Entries[0].Name)).Id);
            Test(game.Id + " keeps executable files independent", () => Native.Stat(Path.Combine(cnp.Directory, cn.Executable)).Id != Native.Stat(Path.Combine(glp.Directory, global.Executable)).Id);
            Test(game.Id + " writes each channel's own version and identity", () => Paths.Version(cnp.Directory) == cnManifest.Version && Paths.Version(glp.Directory) == glManifest.Version && Paths.ConfigValue(glp.Directory, "game_biz") == global.RecordBiz);
            Test(game.Id + " downloads common data through the domestic provider", () => source.Requests.All(x => x.Contains("mihoyo.com")));
            if (game.HasAudioPackages)
                Test(game.Id + " writes the declared audio marker for a new client", () => File.ReadAllText(Paths.Safe(glp.Directory, global.DataDirectory + "/" + game.AudioScanPath)).Trim() == "Chinese");
            var checkedClients = JsonSerializer.SerializeToElement(engine.Check(), Json.Options).GetProperty("clients");
            Test(game.Id + " verifies both installed client manifests", () => checkedClients.GetArrayLength() == 2 && checkedClients.EnumerateArray().All(x => x.GetProperty("failed_files").GetArrayLength() == 0));
            engine.StartGame("global");
            Test(game.Id + " launches its configured executable", () => launched == Path.Combine(glp.Directory, global.Executable));
            Test(game.Id + " rejects foreign-game static paths", () => !game.CanShare(cnManifest.Entries[0] with { Name = "YuanShen_Data/StreamingAssets/common.unity3d" }));
            Test(game.Id + " maintains isolated transaction ownership", () => !File.Exists(new WorkspaceLayout(settings).TransactionFile) && Json.Read<PoolMarker>(Path.Combine(settings.SharedDir, new WorkspaceLayout(settings).PoolMarker))?.GameId == game.Id);
            if (game.Id == "starrail")
            {
                var layout = new WorkspaceLayout(settings);
                string transaction = Guid.NewGuid().ToString("N");
                var originalIds = settings.ClientsInOrder.ToDictionary(x => x.Info.Id, x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id);
                var items = settings.ClientsInOrder.Select(x => new SwitchItem(x.Info.Id, x.Directory, layout.Stage(x.Info.Id), layout.Backup(transaction, x.Info.Id), true)).ToList();
                foreach (var item in items)
                {
                    Directory.CreateDirectory(item.Stage);
                    Json.Write(Path.Combine(item.Stage, layout.StageMarker), new StageMarker(layout.MarkerTool, transaction, item.Region, game.Id));
                }
                Directory.Move(items[0].Root, items[0].Backup);
                Directory.Move(items[0].Stage, items[0].Root);
                Directory.Move(items[1].Root, items[1].Backup);
                Json.Write(layout.TransactionFile, new Transaction(transaction, "switching", "2.0.0", items));
                engine.Recover();
                Test("New game-layout transactions restore original executable identities", () => settings.ClientsInOrder.All(x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == originalIds[x.Info.Id]));
                engine.Update().GetAwaiter().GetResult();
                Test("New-layout interrupted transactions can resume and clean their own backups", () => !File.Exists(layout.TransactionFile) && !Directory.EnumerateFileSystemEntries(settings.BackupDir).Any());
            }
        }
        Test("Identical bytes from different games remain separate objects", () => resourceIds.Count == GameCatalog.All.Count - 1);

        var rail = GameCatalog.Get("starrail");
        string singleRoot = Path.Combine(temporaryRoot, "SingleClient");
        var single = Settings.Create(singleRoot, rail.Id, [new("global", Path.Combine(singleRoot, "Global"))]);
        Directory.CreateDirectory(single.GlobalDir.Length > 0 ? single.GlobalDir : single.Clients[0].Directory);
        var railFile = FileEntry("StarRail_Data/StreamingAssets/single.unity3d", resource, true);
        var singleCn = new Manifest { Version = "2.0.0", Entries = [railFile, FileEntry("StarRail.exe", executable, true)] };
        using (var source = new MultiGameOfficial(rail, new() { ["cn"] = singleCn, ["global"] = singleCn }, new() { [Hashes.Digest(resource)] = resource, [Hashes.Digest(executable)] = executable }))
        using (var engine = new Engine(single, _ => { }, source: source) { IdleCheck = () => { } })
        {
            engine.Update().GetAwaiter().GetResult();
            Test("A single overseas client can use CN downloads without installing CN", () => single.ClientsInOrder.Count == 1 && !File.Exists(new WorkspaceLayout(single).Manifest("cn")) && source.Requests.All(x => x.Contains("mihoyo.com")));
        }
        Test("Duplicate channels are rejected before resource operations", () => Reject(() => (single with { Clients = [single.Clients[0], single.Clients[0]] }).Validate()));
        Test("An unavailable game channel cannot be launched", () => Reject(() => ManagerActions.ExecuteAsync(single, "launch-bili", _ => { }).GetAwaiter().GetResult()));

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
            Test("Channel SDK extraction follows the selected game's plugin roots", () => resolved.Sdk!.Files.Any(x => x.Name == "StarRail_Data/Plugins/PCGameSDK.dll"));
            Test("A different game cannot adopt another game's SDK cache", () => Reject(() => new SdkPackageCache(source, cache, GameCatalog.Get("zzz")).Resolve(new() { Sdk = sdk }, _ => { }, default).GetAwaiter().GetResult()));
        }
        Test("SDK static assets remain outside the sharing policy", () => !rail.CanShare(new() { Name = "StarRail_Data/StreamingAssets/MiHoYoSDKRes/login.unity3d" }));
        var duplicateWorkspace = Settings.Create(Path.Combine(temporaryRoot, "OtherWorkspace"), "starrail", [new("cn", Path.Combine(temporaryRoot, "Games", "starrail", "CN"))]);
        Test("One client cannot belong to two managed workspaces", () => Reject(() => Library.ValidateOwnership(duplicateWorkspace, [new("starrail", Path.Combine(temporaryRoot, "Games", "starrail"))])));
        return passed;
    }
}

internal sealed class MultiGameOfficial(GameDefinition game, Dictionary<string, Manifest> manifests, Dictionary<string, byte[]> data) : Official(game)
{
    public List<string> Requests { get; } = [];
    public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(manifests[region]);
    public override Task<byte[]> Get(string url, int limit, CancellationToken token)
    {
        Requests.Add(url);
        return Task.FromResult(data[url.Split('/').Last()]);
    }
}
