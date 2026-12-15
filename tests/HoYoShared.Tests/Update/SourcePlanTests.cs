using System.Diagnostics;
using HoYoShared.Core;

internal static class SourcePlanTests
{
    static Entry[] RebuildTargets(this UpdatePlan plan) => plan.Clients.SelectMany(client => client.Files)
        .Where(file => file.Preparation != FilePreparation.Reuse).Select(file => file.Entry).ToArray();

    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "SourcePlans");
        var settings = TestFixtures.Workspace(root, "genshin", "cn", "global", "bili");
        byte[] bytes = [1, 2, 3];
        Entry EntryFor(string region) => new() { Name = settings.Game.Client(region).DataDirectory + "/StreamingAssets/common.blk", Md5 = Hashes.Digest(bytes), Size = bytes.Length,
            Chunks = [new() { Id = region + "-chunk", Md5 = Hashes.Digest(bytes), Size = bytes.Length, CompressedSize = bytes.Length }],
            Download = new() { UrlPrefix = "https://" + region + ".mihoyo.com" } };
        var cn = EntryFor("cn"); var global = EntryFor("global");
        var login = new Entry { Name = "plugins/login.dll", Md5 = Hashes.Digest(bytes), Size = bytes.Length, Category = "channel-sdk" };
        var sdk = new ChannelSdk { Md5 = Hashes.Digest([4]), Files = [login] };
        var metadata = new Dictionary<string, Manifest> { ["cn"] = new() { Entries = [cn] }, ["global"] = new() { Entries = [global] }, ["bili"] = new() { Sdk = sdk } };
        var items = settings.Clients.Select(client => new SwitchItem(client.Id, client.Directory, Path.Combine(root, "Stage", client.Id), Path.Combine(root, "Backup", client.Id), false)).ToList();
        var item = items.Single(x => x.Region == "global");
        using var hashes = new Hashes(settings.DataDir);
        var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", items);
        var sources = new PreparationSources(settings, transaction, new(settings, metadata), hashes,
            entry => Paths.Safe(settings.SharedDir, entry.Md5 + ".asset"), (_, entry) => Paths.Safe(Path.Combine(root, "SDK"), entry.Name));
        void Write(string path, byte[] content) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, content); }
        using var official = new Official(settings.Game);
        var context = new WorkspaceContext(settings, _ => { }, default, official);
        using var resources = new ResourcePreparation(context);
        var clients = new ClientPreparation(context, resources, new(context));
        string sdkFile = Paths.Safe(Path.Combine(root, "SDK"), login.Name);
        Write(sdkFile, bytes);
        tests.Check("Catalog selects SDK overrides and caches one view per operation",
            sources.Catalog.Files("cn") == sources.Catalog.Files("cn")
            && sources.Catalog.ByName("global")[settings.Game.Normalize(cn.Name)] == global
            && sources.Catalog.Sdk("bili", login.Name) == sdk);
        var plan = clients.CreatePlan(transaction, sources, new HashSet<string>());
        tests.Check("A source plan records sharing eligibility without caching missing files", sources.Find(item, global) is { Path: null, Common: true });
        var verified = new HashSet<(string Client, string Name)>();
        var demand = new ChunkDemand(plan.Clients, verified, default);
        demand.Finish("cn");
        tests.Check("A shared block stays wanted until its last planned client", demand.Wanted.Contains((global.Md5, global.Chunks[0].Size)));
        demand.Finish("global");
        tests.Check("No block remains after its final planned use", demand.Wanted.Count == 0);
        var download = sources.DownloadEntry(item, global);
        tests.Check("Prepared download plans retain official-server priority and the target client name", download.Name == global.Name && download.Download.UrlPrefix == cn.Download.UrlPrefix);
        tests.Check("Prepared downloads use the real official-server chunk layout", download.Chunks.Single().Id == "cn-chunk");
        tests.Check("Whole-file download preference rejects mismatched checksums or sizes",
            sources.DownloadEntry(item, global with { Md5 = new string('0', 32) }).Download.UrlPrefix == global.Download.UrlPrefix
            && sources.DownloadEntry(item, global with { Size = global.Size + 1 }).Download.UrlPrefix == global.Download.UrlPrefix);
        string national = Paths.Safe(settings.ClientDirectory("cn"), cn.Name);
        Write(national, bytes);
        tests.Check("The preparation phase finds a peer file created after space estimation", Paths.Equal(sources.Find(item, global).Path!, national));
        tests.Check("Execution source lookups leave estimated rebuild targets unchanged", plan.RebuildTargets().Contains(global));
        var reused = clients.CreatePlan(transaction, sources, new HashSet<string>());
        tests.Check("Re-estimation returns a new reuse plan and still budgets independent SDK copies",
            reused.RebuildTargets().Length == 0 && reused.RequiredBytes == login.Size
            && plan.RebuildTargets().SequenceEqual([cn, global]) && plan.RequiredBytes == cn.Size + login.Size);
        Write(national, [4, 5, 6]); File.SetLastWriteTimeUtc(national, DateTime.UtcNow.AddSeconds(1));
        tests.Check("Reused source plans still reject changed peer contents", sources.Find(item, global).Path == null);
        var fallback = clients.CreatePlan(transaction, sources, new HashSet<string>());
        tests.Check("Fallback re-estimation restores missing targets without changing the verified plan",
            fallback.RebuildTargets().SequenceEqual([cn, global]) && reused.RebuildTargets().Length == 0
            && fallback.RequiredBytes == cn.Size + login.Size && reused.RequiredBytes == login.Size);
        var pendingPatch = clients.CreatePlan(transaction, sources, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { national, Paths.Safe(item.Root, global.Name) });
        var key = (global.Md5, global.Chunks[0].Size);
        var unverified = new ChunkDemand(pendingPatch.Clients, verified, default);
        tests.Check("Unverified patches remain conservative rebuild targets and do not charge reconstruction bytes",
            unverified.Frequency[key] == 2 && pendingPatch.RequiredBytes == login.Size);
        verified.Add((item.Region, global.Name));
        var patched = new ChunkDemand(pendingPatch.Clients, verified, default);
        tests.Check("Verified patches reduce only matching demand without changing the space plan",
            patched.Frequency[key] == 1 && patched.Wanted.Contains(key)
            && pendingPatch.RebuildTargets().SequenceEqual([cn, global]) && pendingPatch.RequiredBytes == login.Size);
        patched.Finish("cn");
        tests.Check("A verified global patch leaves no demand after the last unpatched client", patched.Wanted.Count == 0);
        tests.Check("Patch verification never excludes an ordinary rebuild of the same file",
            new ChunkDemand(fallback.Clients, verified, default).Frequency[key] == 2);
        string own = Paths.Safe(item.Root, global.Name), staged = Paths.Safe(item.Stage, global.Name);
        Write(own, bytes); Write(staged, bytes);
        tests.Check("A reused plan prefers a newly verified staged file", Paths.Equal(sources.Find(item, global).Path!, staged));
        Native.DeleteName(staged);
        tests.Check("Deleting a planned staged source falls back to the current live client", Paths.Equal(sources.Find(item, global).Path!, own));
        Write(sdkFile, bytes);
        var bili = items.Single(x => x.Region == "bili");
        tests.Check("Indexed SDK membership preserves independent component copies", Paths.Equal(sources.Find(bili, login).Path!, sdkFile) && !sources.Find(bili, login).CanLink);
        string Live(string name) => Path.Combine(item.Root, "UserData", name);
        string Stage(string name) => Path.Combine(item.Stage, "UserData", name);
        Write(Live("removed"), [0]); Write(Stage("removed"), [0]);
        Write(Live("changed"), [0]); Write(staged, bytes);
        var runtimePlan = clients.CreatePlan(transaction, sources, new HashSet<string>()).Clients.Single(x => x.Item == item);
        tests.Check("Runtime plan contains the original names and sizes", runtimePlan.RuntimeBytes == 2 && runtimePlan.Runtime.Length == 2);
        Native.DeleteName(Live("removed"));
        Write(Live("added"), bytes); Write(Live("changed"), [4, 5]);
        void Build(Action<long> guard) => clients.Build(runtimePlan, sources, hashes, [], [], guard).GetAwaiter().GetResult();
        tests.Check("Runtime growth checks space before copying", TestRun.FailsWith<IOException>(() => Build(_ => throw new IOException())) && !File.Exists(Stage("added")));
        long checkedSize = 0;
        Build(size => checkedSize = size);
        tests.Check("A resumed stage mirrors runtime additions, changes and removals", checkedSize == 5 && !File.Exists(Stage("removed"))
            && File.ReadAllBytes(Stage("changed")).SequenceEqual(new byte[] { 4, 5 }) && File.ReadAllBytes(Stage("added")).SequenceEqual(bytes));
        Write(sdkFile, [6, 5, 4]); File.SetLastWriteTimeUtc(sdkFile, DateTime.UtcNow.AddSeconds(2));
        tests.Check("A reused SDK plan rechecks the cached component before copying it", TestRun.FailsWith<IOException>(() => sources.Find(bili, login)));

        string link = Path.Combine(item.Stage, "linked"), target = Path.Combine(item.Stage, "target");
        Directory.CreateDirectory(target);
        var linked = global with { Name = "linked/common.blk" };
        sources.Find(item, linked);
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        { process.WaitForExit(); if (process.ExitCode != 0) throw new Exception(process.StandardError.ReadToEnd()); }
        try { tests.Check("A cached source plan still rejects a junction introduced between phases", TestRun.FailsWith<IOException>(() => sources.Find(item, linked))); }
        finally { Directory.Delete(link); }
        return tests.Passed;
    }
}
