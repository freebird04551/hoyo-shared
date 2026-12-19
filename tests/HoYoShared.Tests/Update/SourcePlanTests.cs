using HoYoShared.Core;
using static FixtureBytes;

internal static class SourcePlanTests
{
    static IEnumerable<Entry> RebuildTargets(this UpdatePlan plan) => plan.Clients.SelectMany(client => client.Files)
        .Where(file => file.Preparation != FilePreparation.Reuse).Select(file => file.Entry);

    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "SourcePlans");
        var settings = TestFixtures.Workspace(root, "genshin", "cn", "global", "bili");
        byte[] bytes = [1, 2, 3];
        Entry EntryFor(string region) => TestFixtures.FileEntry(settings.Game.Client(region).DataDirectory + "/StreamingAssets/common.blk",
            bytes, $"https://{region}.mihoyo.com", region + "-chunk");
        var cn = EntryFor("cn"); var global = EntryFor("global");
        var login = new Entry { Name = "plugins/login.dll", Md5 = Hashes.Digest(bytes), Size = bytes.Length, Category = "channel-sdk" };
        var sdk = new ChannelSdk { Md5 = Hashes.Digest([4]), Files = [login] };
        var metadata = new Dictionary<string, Manifest> { ["cn"] = new() { Entries = [cn] }, ["global"] = new() { Entries = [global] }, ["bili"] = new() { Sdk = sdk } };
        var items = settings.Clients.Select(client => new SwitchItem(client.Id, client.Directory, Path.Combine(root, "Stage", client.Id), Path.Combine(root, "Backup", client.Id), false)).ToList();
        var item = items.Single(x => x.Region == "global");
        using var hashes = new Hashes(settings.DataDir);
        var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", items);
        using var official = new Official(settings.Game);
        var sdkCache = new SdkPackageCache(official, settings.CacheDir, settings.Game);
        var sources = new PreparationSources(settings, transaction, new(settings, metadata), hashes, sdkCache);
        var context = new WorkspaceContext(settings, _ => { }, default, official);
        using var resources = new ResourcePreparation(context);
        var clients = new ClientPreparation(context, resources, new(context));
        string sdkFile = sdkCache.FilePath(sdk, login);
        Write(sdkFile, bytes);
        tests.Check("Catalog selects SDK overrides and caches one view per operation",
            sources.Catalog.Files("cn") == sources.Catalog.Files("cn")
            && sources.Catalog.ByName("global")[settings.Game.Normalize(cn.Name)] == global
            && sources.Catalog.Sdk("bili", login.Name) == sdk);
        var plan = await clients.CreatePlan(transaction, sources, []);
        var missing = sources.Find(item, global);
        tests.Check("A source plan records sharing eligibility without caching missing files", missing is { Path: null, Common: true });
        foreach (string fault in new[] { "link", "replace", "corrupt" })
        {
            var workspace = TestFixtures.Workspace(Path.Combine(root, "ConcurrentLink" + fault), "genshin", "cn", "global");
            var client = item with { Stage = workspace.Layout.Stage("global"), Root = workspace.ClientDirectory("global") };
            string file = Paths.Safe(client.Stage, global.Name), alias = file + ".second";
            string obj = workspace.Layout.ObjectPath(global.Md5);
            using var server = new MultiGameOfficial(settings.Game, metadata, new() { ["cn-chunk"] = bytes });
            var build = new WorkspaceContext(workspace, message =>
            {
                // Invalidate the publication cache so the staged file is actually read.
                if (!message.Contains("重建完成 ")) return;
                if (fault == "corrupt")
                {
                    File.Move(file, file + ".original");
                    File.WriteAllBytes(file, [3, 2, 1]);
                }
                File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch);
            }, default, server);
            using var jobs = new ResourcePreparation(build);
            using var check = new Hashes(workspace.DataDir, progress: (_, read) =>
            {
                if (read == 0 || !File.Exists(file) || File.Exists(alias)) return;
                if (fault != "replace") Native.Link(file, alias);
                else { File.Move(file, alias); File.Copy(alias, file); }
            });
            var preparation = new ClientPreparation(build, jobs, new(build));
            var lookup = new PreparationSources(workspace, new(transaction.Id, "building", [client]), sources.Catalog, check, sdkCache);
            var pendingBuild = preparation.Build(new(client, [new(global, FilePreparation.Rebuild, global.Size)], []), lookup, check, [], [], []);
            if (fault != "link")
                tests.Check("Staged verification blocks pool publication on " + fault,
                    await TestRun.FailsWithAsync(() => pendingBuild, e => e is IOException
                        && (fault != "corrupt" || e.Message.Contains("暂存文件校验失败")))
                    && File.Exists(alias) && !File.Exists(obj) && (fault == "replace"
                        ? Native.Stat(alias).Id != Native.Stat(file).Id : !File.ReadAllBytes(file).SequenceEqual(bytes)));
            else
            {
                await pendingBuild;
                tests.Check("Adding a sibling hard link during verification preserves shared publication",
                    Native.Stat(alias).Id == Native.Stat(file).Id && Native.Stat(obj).Id == Native.Stat(file).Id
                    && File.ReadAllBytes(file).SequenceEqual(bytes));
            }
        }
        var verified = new HashSet<(string Client, string Name)>();
        var demand = new ChunkDemand(plan.Clients, verified, default);
        demand.Finish("cn");
        tests.Check("A shared block stays wanted until its last planned client", demand.Wanted.Contains((global.Md5, global.Chunks[0].Size)));
        demand.Finish("global");
        tests.Check("No block remains after its final planned use", demand.Wanted.Count == 0);
        var download = missing.Entry;
        tests.Check("Prepared download plans retain official-server priority and the target client name", download.Name == global.Name && download.Download.UrlPrefix == cn.Download.UrlPrefix);
        tests.Check("Prepared downloads use the real official-server chunk layout", download.Chunks.Single().Id == "cn-chunk");
        tests.Check("Whole-file download preference rejects mismatched checksums or sizes",
            sources.Find(item, global with { Md5 = new string('0', 32) }).Entry.Download.UrlPrefix == global.Download.UrlPrefix
            && sources.Find(item, global with { Size = global.Size + 1 }).Entry.Download.UrlPrefix == global.Download.UrlPrefix);
        string national = Paths.Safe(settings.ClientDirectory("cn"), cn.Name);
        Write(national, bytes);
        tests.Check("The preparation phase finds a peer file created after space estimation", Paths.Equal(sources.Find(item, global).Path!, national));
        tests.Check("Execution source lookups leave estimated rebuild targets unchanged", plan.RebuildTargets().Contains(global));
        var reused = await clients.CreatePlan(transaction, sources, []);
        tests.Check("Re-estimation returns a new reuse plan and still budgets independent SDK copies",
            !reused.RebuildTargets().Any() && reused.RequiredBytes == login.Size
            && plan.RebuildTargets().SequenceEqual([cn, global]) && plan.RequiredBytes == cn.Size + login.Size);
        Write(national, [4, 5, 6]); File.SetLastWriteTimeUtc(national, DateTime.UtcNow.AddSeconds(1));
        tests.Check("Reused source plans still reject changed peer contents", sources.Find(item, global).Path == null);
        var fallback = await clients.CreatePlan(transaction, sources, []);
        tests.Check("Fallback re-estimation restores missing targets without changing the verified plan",
            fallback.RebuildTargets().SequenceEqual([cn, global]) && !reused.RebuildTargets().Any()
            && fallback.RequiredBytes == cn.Size + login.Size && reused.RequiredBytes == login.Size);
        var pendingPatch = await clients.CreatePlan(transaction, sources, [("cn", cn.Name), ("global", global.Name)]);
        var otherClient = await clients.CreatePlan(transaction, sources, [("cn", global.Name)]);
        tests.Check("A matching relative patch name on another client does not suppress reconstruction",
            otherClient.Clients.Single(x => x.Item == item).Files.Single().Preparation == FilePreparation.Rebuild);
        var repeated = Enumerable.Range(0, VerificationScan.BatchSize + 2)
            .Select(i => cn with { Name = cn.Name + i + ".blk" }).ToList();
        var batch = new Dictionary<string, Manifest>(metadata) { ["cn"] = new() { Entries = repeated } };
        var ordered = await clients.CreatePlan(transaction, new(settings, transaction, new(settings, batch), hashes, sdkCache),
            [("cn", repeated[^1].Name)]);
        var charges = ordered.Clients[0].Files;
        tests.Check("Parallel probes keep manifest order and charge duplicate rebuilds once across batch boundaries",
            charges.Select(f => f.Entry).SequenceEqual(repeated) && charges[0].WriteBytes == cn.Size
            && charges.Skip(1).All(f => f.WriteBytes == 0) && charges[^1].Preparation == FilePreparation.Patch);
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
        Write(national, bytes);
        Write(own, bytes);
        using (var stop = new CancellationTokenSource())
        {
            int reads = 0;
            using var cold = new Hashes(settings.DataDir, progress: (entry, done) =>
            {
                if (entry == login || done == 0) return;
                Interlocked.Increment(ref reads);
                if (entry == global) stop.Cancel();
            });
            var peer = new PreparationSources(settings, transaction, sources.Catalog, cold, sdkCache);
            var planner = new ClientPreparation(new(settings, _ => { }, stop.Token, official), resources, new(context));
            var shared = await planner.CreatePlan(transaction, peer, []);
            tests.Check("Space estimation hashes one verified copy of a common file without publishing it",
                reads == 1 && !shared.RebuildTargets().Any() && !File.Exists(staged));
            Native.DeleteName(national);
            tests.Check("A vanished common source triggers a fresh local check and cancellation drains the reader",
                await TestRun.FailsWithAsync(() => planner.CreatePlan(transaction, peer, [("cn", cn.Name)]), e => e is OperationCanceledException)
                && stop.IsCancellationRequested && reads == 2);
            using var released = File.Open(own, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        tests.Check("A missing stage subtree is observed without creating its directories",
            Paths.Safe(item.Stage, global.Name, out bool present) == staged && !present && !Directory.Exists(item.Stage));
        Write(staged, bytes);
        tests.Check("A later stage lookup sees the new file", Paths.Safe(item.Stage, global.Name, out present) == staged && present);
        tests.Check("A reused plan prefers a newly verified staged file", Paths.Equal(sources.Find(item, global).Path!, staged));
        Native.DeleteName(staged);
        tests.Check("Deleting a planned staged source falls back to the current live client", Paths.Equal(sources.Find(item, global).Path!, own));
        string pooled = settings.Layout.ObjectPath(global.Md5);
        Write(pooled, bytes);
        tests.Check("Planning a shared source never publishes to the stage",
            sources.Find(item, global).Path == pooled && !File.Exists(staged));
        Native.DeleteName(pooled);
        Write(pooled, [3, 2, 1]);
        tests.Check("A substituted pool source falls back without publishing the wrong link",
            sources.Find(item, global, publishShared: true).Path == own && !File.Exists(staged));
        Write(pooled, bytes);
        Write(staged, [7]);
        using (File.OpenRead(staged))
            tests.Check("A blocked stage rename preserves the old destination and removes the temporary link",
                TestRun.FailsWith(() => sources.Find(item, global, publishShared: true),
                    ex => ex is IOException or System.ComponentModel.Win32Exception)
                && File.ReadAllBytes(staged).SequenceEqual(new byte[] { 7 })
                && !Directory.EnumerateFiles(Path.GetDirectoryName(staged)!, "*.link").Any());
        File.SetAttributes(staged, FileAttributes.ReadOnly);
        tests.Check("Shared publication replaces a read-only stale stage with the verified physical file",
            sources.Find(item, global, publishShared: true).ReuseStage && Native.Stat(staged).Id == Native.Stat(pooled).Id);
        Native.DeleteName(staged);
        Native.DeleteName(pooled);
        Write(sdkFile, bytes);
        var bili = items.Single(x => x.Region == "bili");
        var component = sources.Find(bili, login);
        tests.Check("Indexed SDK membership preserves independent component copies", Paths.Equal(component.Path!, sdkFile) && !component.CanLink);
        string Live(string name) => Path.Combine(item.Root, "UserData", name);
        string Stage(string name) => Path.Combine(item.Stage, "UserData", name);
        Write(Live("removed"), [0]); Write(Stage("removed"), [0]);
        Write(Live("changed"), [0]); Write(staged, bytes);
        var runtimePlan = (await clients.CreatePlan(transaction, sources, [])).Clients.Single(x => x.Item == item);
        tests.Check("Runtime plan contains the original names and sizes", runtimePlan.RuntimeBytes == 2 && runtimePlan.Runtime.Length == 2);
        Native.DeleteName(Live("removed"));
        Write(Live("added"), bytes); Write(Live("changed"), [4, 5]);
        async Task Build(Action<long> guard)
        {
            await clients.Build(runtimePlan, sources, hashes, [], [], []);
            clients.CopyRuntime(runtimePlan, sources.Catalog, guard);
        }
        tests.Check("Runtime growth checks space before copying",
            await TestRun.FailsWithAsync(() => Build(_ => throw new IOException()), error => error is IOException)
            && !File.Exists(Stage("added")));
        long checkedSize = 0;
        await Build(size => checkedSize = size);
        tests.Check("A resumed stage mirrors runtime additions, changes and removals", checkedSize == 5 && !File.Exists(Stage("removed"))
            && File.ReadAllBytes(Stage("changed")).SequenceEqual(new byte[] { 4, 5 }) && File.ReadAllBytes(Stage("added")).SequenceEqual(bytes));
        Write(sdkFile, [6, 5, 4]); File.SetLastWriteTimeUtc(sdkFile, DateTime.UtcNow.AddSeconds(2));
        tests.Check("A reused SDK plan rechecks the cached component before copying it", TestRun.FailsWith<IOException>(() => sources.Find(bili, login)));

        string link = Path.Combine(item.Stage, "linked"), target = Path.Combine(item.Stage, "target");
        Directory.CreateDirectory(target);
        var linked = global with { Name = "linked/common.blk" };
        sources.Find(item, linked);
        TestDirectory.CreateJunction(link, target);
        try
        {
            tests.Check("A cached source plan still rejects a junction introduced between phases",
                TestRun.FailsWith<IOException>(() => sources.Find(item, linked)));
            tests.Check("A missing file below a redirected stage root is rejected",
                TestRun.FailsWith<IOException>(() => Paths.Safe(link, "missing/file.blk", out _)));
            tests.Check("A junction occupying the stage leaf is rejected",
                TestRun.FailsWith<IOException>(() => Paths.Safe(item.Stage, "linked", out _)));
        }
        finally { Directory.Delete(link); }
        return tests.Passed;
    }
}
