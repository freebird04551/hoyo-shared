using System.Text;
using HoYoShared.Core;

internal static class OfficialUninstallTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check)
        {
            if (!check()) throw new Exception(name);
            Console.WriteLine("PASS " + name);
            passed++;
        }
        bool Reject(Action action)
        {
            try { action(); return false; }
            catch (Exception e) when (e is IOException or ArgumentException) { return true; }
        }
        string root = Path.Combine(temporaryRoot, "OfficialUninstall");
        string launcher = Path.Combine(root, "Launcher", "launcher.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
        File.WriteAllText(launcher, "fake executable; never run by tests");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(launcher)!, "config.ini"), "[hyp]\nchannel=1\ncps=gw_PC\n");
        var settings = Settings.Create(root, "genshin", [new("cn", Path.Combine(root, "CN"), launcher), new("global", Path.Combine(root, "Global"))]);
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings);
        byte[] resource = Encoding.UTF8.GetBytes("shared fixture preserved by official uninstall integration");
        byte[] executable = Encoding.UTF8.GetBytes("independent fixture executable");
        Entry Entry(string name, byte[] data) => new()
        {
            Name = name, Md5 = Hashes.Digest(data), Size = data.Length,
            Chunks = [new() { Id = Hashes.Digest(data), Md5 = Hashes.Digest(data), Size = data.Length, CompressedSize = data.Length }],
            Download = new() { UrlPrefix = "https://fixture.mihoyo.com" }
        };
        var manifests = settings.ConfiguredClients.ToDictionary(x => x.Info.Id, x => new Manifest
        {
            Version = "1.0.0", Entries = [Entry(x.Info.Executable, executable), Entry(x.Info.DataDirectory + "/StreamingAssets/AssetBundles/common.blk", resource)]
        });
        using var source = new UninstallOfficial(manifests, new() { [Hashes.Digest(resource)] = resource, [Hashes.Digest(executable)] = executable });
        using (var initial = new Engine(settings, _ => { }, source: source) { IdleCheck = () => { } })
            initial.Update().GetAwaiter().GetResult();
        string cnResource = Paths.Safe(settings.ConfiguredClients[0].Directory, manifests["cn"].Entries[1].Name);
        string glResource = Paths.Safe(settings.ConfiguredClients[1].Directory, manifests["global"].Entries[1].Name);
        string originalId = Native.Stat(glResource).Id;
        string configHash = Hashes.Digest(File.ReadAllBytes(Path.Combine(settings.DataDir, "settings.json")));
        bool launched = false;
        var service = new OfficialUninstall(settings)
        {
            IdleCheck = () => { },
            ProcessLauncher = info => launched = info.FileName == launcher && info.Arguments == "" && info.UseShellExecute
                && Settings.Load(root).Management.Find("cn")?.Phase == "pending"
        };
        var pending = service.Begin("cn");
        string session = pending.Management.Find("cn")!.Session;
        Test("Pause is persisted before opening the correct launcher without uninstall arguments", () => launched && pending.ClientsInOrder.Single().Info.Id == "global");
        Test("Opening official uninstall preserves game config and all hardlinks", () => configHash == Hashes.Digest(File.ReadAllBytes(Path.Combine(settings.DataDir, "settings.json"))) && Native.Stat(cnResource).Id == originalId && Native.Stat(cnResource).Links == 3);
        int calls = source.MetadataCalls.Count;
        using (var stale = new Engine(settings, _ => { }, source: source) { IdleCheck = () => { } })
            Test("An already-open stale manager cannot repair the paused client", () => Reject(() => stale.Update().GetAwaiter().GetResult()) && source.MetadataCalls.Count == calls);
        Test("A stale completion token cannot stop a different uninstall session", () => Reject(() => service.Complete("cn", Guid.NewGuid().ToString("N"))));
        Test("Pending uninstall blocks cache cleanup", () => { using var engine = new Engine(pending, _ => { }); return Reject(() => engine.ClearCache()); });
        Test("Directory suggestions cannot forget a paused client", () => Discovery.PreserveManagement(pending, []).Single().Id == "cn");
        Test("Directory suggestions cannot move a paused client", () => Reject(() => Discovery.PreserveManagement(pending, [new("cn", Path.Combine(root, "Different"))])));
        bool reopened = false;
        var reopen = new OfficialUninstall(pending) { IdleCheck = () => { }, ProcessLauncher = _ => reopened = true };
        Test("Reopening uses the same persistent uninstall session", () => reopen.Begin("cn").Management.Find("cn")!.Session == session && reopened);
        var stopped = service.Complete("cn", session);
        Test("Completion stops management without deleting any client file", () => stopped.Management.Find("cn")?.Phase == "stopped" && File.Exists(cnResource));
        Test("Stopped desktop-entry launches cannot invoke repair", () => Reject(() => ManagerActions.ExecuteAsync(stopped, "launch-cn", _ => { }).GetAwaiter().GetResult()));

        // Simulate the official uninstaller only inside this test-owned root.
        // The integration itself never deletes client files or directories.
        Paths.DeleteTree(settings.ConfiguredClients[0].Directory, root);
        source.MetadataCalls.Clear();
        using (var remaining = new Engine(Settings.Load(root), _ => { }, source: source) { IdleCheck = () => { } })
            remaining.Update().GetAwaiter().GetResult();
        Test("Updating another client never recreates a stopped client", () => !Directory.Exists(settings.ConfiguredClients[0].Directory) && File.ReadAllBytes(glResource).SequenceEqual(resource) && Native.Stat(glResource).Id == originalId);
        Test("Stopped domestic installation may still provide download metadata without local repair", () => source.MetadataCalls.Contains("cn") && source.MetadataCalls.Contains("global"));
        var resumed = service.Resume("cn", session);
        Test("Explicit resume survives reload and enables future reinstall", () => Settings.Load(root).ClientsInOrder.Count == 2 && resumed.Management.Entries.Count == 0);
        Test("An old session cannot resume or complete again", () => Reject(() => service.Resume("cn", session)) && Reject(() => service.Complete("cn", session)));
        var failure = new OfficialUninstall(resumed) { IdleCheck = () => { }, ProcessLauncher = _ => throw new IOException("simulated UAC cancellation") };
        Test("Launcher failure leaves a recoverable durable pause", () => Reject(() => failure.Begin("cn")) && Settings.Load(root).Management.Find("cn")?.Phase == "pending");
        pending = Settings.Load(root);
        resumed = service.Resume("cn", pending.Management.Find("cn")!.Session);
        Test("Cancelling official uninstall restores management without reinstalling immediately", () => resumed.ClientsInOrder.Count == 2 && !Directory.Exists(settings.ConfiguredClients[0].Directory));
        using (Engine.Lock(resumed))
            Test("Uninstall cannot start while an update owns the workspace lock", () => Reject(() => service.Begin("cn")));
        string transaction = new WorkspaceLayout(resumed).TransactionFile;
        File.WriteAllText(transaction, "{}");
        Test("An unfinished update blocks official uninstall before pausing", () => Reject(() => service.Begin("cn")) && Settings.Load(root).Management.Entries.Count == 0);
        File.Delete(transaction);

        var badLauncher = resumed with { Clients = [resumed.Clients[0] with { Launcher = Path.Combine(root, "Launcher", "uninstall.exe") }, resumed.Clients[1]] };
        File.WriteAllText(badLauncher.Clients[0].Launcher, "never execute");
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), badLauncher);
        Test("The launcher's own uninstall executable is never used", () => Reject(() => service.Begin("cn")) && Settings.Load(root).Management.Entries.Count == 0);
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), resumed);
        File.WriteAllText(Path.Combine(root, "Launcher", "config.ini"), "[hyp]\nchannel=14\ncps=bilibili\nprimary_game=hk4e_cn\n");
        Test("A launcher for a different channel is rejected before pausing", () => Reject(() => service.Begin("cn")) && Settings.Load(root).Management.Entries.Count == 0);
        File.WriteAllText(Path.Combine(root, "Launcher", "config.ini"), "[hyp]\nchannel=1\ncps=gw_PC\n");

        string singleRoot = Path.Combine(temporaryRoot, "LastClientUninstall");
        var single = Settings.Create(singleRoot, "starrail", [new("cn", Path.Combine(singleRoot, "CN"), launcher)]);
        Json.Write(Path.Combine(single.DataDir, "settings.json"), single);
        var singleService = new OfficialUninstall(single) { IdleCheck = () => { }, ProcessLauncher = _ => { } };
        var lastPending = singleService.Begin("cn");
        var lastStopped = singleService.Complete("cn", lastPending.Management.Find("cn")!.Session);
        Test("Stopping the last client retains a valid recoverable workspace", () => Settings.Load(singleRoot).ClientsInOrder.Count == 0 && lastStopped.ConfiguredClients.Count == 1);
        calls = source.MetadataCalls.Count;
        using (var empty = new Engine(lastStopped, _ => { }, source: source) { IdleCheck = () => { } })
            Test("No-active-client update and probe stop before network or game writes", () => Reject(() => empty.Update().GetAwaiter().GetResult()) && Reject(() => empty.Probe().GetAwaiter().GetResult()) && source.MetadataCalls.Count == calls && !Directory.Exists(single.Clients[0].Directory));
        string statePath = ClientManagement.FilePath(lastStopped);
        Json.Write(statePath, lastStopped.Management with { GameId = "genshin" });
        Test("Foreign-game management records fail closed", () => Reject(() => Settings.Load(singleRoot)));
        Json.Write(statePath, lastStopped.Management with { Entries = [lastStopped.Management.Entries[0] with { Directory = root }] });
        Test("Management records must stay bound to the configured client path", () => Reject(() => Settings.Load(singleRoot)));
        File.WriteAllText(statePath, "null");
        Test("An empty state file cannot silently re-enable repair", () => Reject(() => Settings.Load(singleRoot)));
        Test("Opening a damaged workspace cannot silently adopt the games into a new workspace", () => Reject(() => Discovery.Find(singleRoot, "starrail")));
        Json.Write(statePath, lastStopped.Management);
        Test("The last client can be explicitly restored", () => singleService.Resume("cn", lastStopped.Management.Entries[0].Session).ClientsInOrder.Count == 1);
        return passed;
    }

    sealed class UninstallOfficial(Dictionary<string, Manifest> manifests, Dictionary<string, byte[]> data) : Official
    {
        public List<string> MetadataCalls { get; } = [];
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        {
            MetadataCalls.Add(region);
            return Task.FromResult(manifests[region]);
        }
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) => Task.FromResult(data[url.Split('/').Last()]);
    }
}
