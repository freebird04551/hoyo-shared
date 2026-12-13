namespace HoYoShared.Core;

/// <summary>Public operations and update workflow; resource and transaction services own their work.</summary>
public sealed class Engine : IDisposable
{
    readonly WorkspaceContext context;
    internal ResourcePreparation Resources { get; }
    readonly UpdateTransaction transactions;
    readonly SharedPool pool;
    readonly ClientPreparation clients;
    readonly WorkspaceMaintenance maintenance;
    public Engine(Workspace settings, Action<string> report, CancellationToken token = default, Official? source = null)
    {
        context = new(settings, report, token, source);
        Resources = new(context);
        pool = new(context);
        transactions = new(context, Resources);
        clients = new(context, Resources, pool);
        maintenance = new(context, Resources, pool);
    }
    internal Action IdleCheck { get => context.IdleCheck; init => context.IdleCheck = value; }
    internal Action<string> TransactionBoundary { get => context.TransactionBoundary; init => context.TransactionBoundary = value; }
    internal IChangeJournal Journal { get => context.Journal; init => context.Journal = value; }
    internal Func<long> AvailableSpace { get => context.AvailableSpace; init => context.AvailableSpace = value; }
    internal Action<long> SpaceEstimate { get => context.SpaceEstimate; init => context.SpaceEstimate = value; }
    public Task<UpdateResult> Update() => transactions.Run(UpdateCore);
    internal void Recover() => transactions.Recover();
    public Task<CheckResult> CheckAsync(bool full = false) => maintenance.CheckAsync(full);
    public UsageResult Usage() => maintenance.Usage();
    public ClearCacheResult ClearCache() => new(maintenance.ClearCache());
    public void Dispose() { transactions.Dispose(); Resources.Dispose(); context.Official.Dispose(); }

    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    Official official => context.Official;
    IoScheduler io => Resources.Scheduler;
    async Task<UpdateResult> UpdateCore()
    {
        Resources.ResetJobs();
        official.Progress = value => { if (value.Retry) io.Retry(); progress.Transfer(value); };
        context.Log($"获取{c.ScopeName}资源清单…");
        var metadata = await ReadManifests();
        var sdkCache = new SdkPackageCache(official, c.CacheDir, c.Game);
        foreach (string id in metadata.Keys.ToArray())
            metadata[id] = await sdkCache.Resolve(metadata[id], context.Log, ct);
        string version = metadata.Values.Select(x => x.Version).Distinct().Count() == 1 ? metadata["cn"].Version : "mixed";
        var verification = new VerificationProgress(context.Log);
        using var hashes = new Hashes(c.DataDir, ct, verification.Read);
        context.BeforeWrite(true);
        pool.Ensure();
        var readiness = await CheckReadiness(metadata, hashes, verification);
        var transaction = transactions.Read();
        if (!readiness.Values.All(value => value) || transaction != null)
        {
            transaction = transactions.Create(readiness, transaction);
            transactions.Begin(transaction);
            var sources = new PreparationSources(c, transaction, metadata, hashes, pool.ObjectPath, sdkCache.FilePath);
            progress.Report("规划共享资源局部更新…", true);
            var patches = PatchPlanner.Create(c, metadata, hashes, transaction, ct);
            await Prepare(transaction, metadata, sources, patches, hashes);
            transaction = transactions.Commit(transaction);
        }
        foreach (var client in c.ClientsInOrder.Where(client => transaction == null || !transaction.Items.Any(item => item.Region == client.Info.Id)))
            Resources.Index.Add([], metadata[client.Info.Id], client.Directory, [], ct, message => progress.Report(message, true), "更新资源索引·" + client.Info.Name);
        var shared = pool.Share(metadata, hashes);
        maintenance.SaveInstalled(metadata, hashes);
        if (transaction != null) transactions.Complete(transaction);
        maintenance.Complete(metadata, hashes, version, shared);
        return new(version, shared.Files, shared.Bytes, shared.SavedBytes);
    }
    async Task<Dictionary<string, bool>> CheckReadiness(IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, VerificationProgress verification)
    {
        var scanner = new VerificationScan(hashes, io, verification, Resources.Index, context.Journal);
        async Task<bool> Valid(ClientInstall client)
        {
            var manifest = metadata[client.Info.Id];
            if (Paths.Version(client.Directory) != manifest.Version)
                return false;
            var files = manifest.Files.ToList();
            var checkedFiles = await scanner.Run(client.Directory, files, "核对" + client.Info.Name, false, true, ct);
            int failed = Array.FindIndex(checkedFiles, ok => !ok);
            if (failed >= 0)
            {
                context.Log($"{client.Info.Name}需要补齐或修复资源。");
                return false;
            }
            return Paths.Version(client.Directory) == manifest.Version && Paths.ConfigValue(client.Directory, "channel") == client.Info.Channel
                && (manifest.Sdk == null || Paths.ConfigValue(client.Directory, "sdk_version") == manifest.Sdk.Version);
        }
        context.Log("核对本地资源与官方清单…");
        var readiness = new Dictionary<string, bool>();
        foreach (var client in c.ClientsInOrder)
            readiness.Add(client.Info.Id, await Valid(client));
        return readiness;
    }
    async Task Prepare(Transaction transaction, IReadOnlyDictionary<string, Manifest> metadata, PreparationSources sources,
        IReadOnlyList<PatchPlan> patches, Hashes hashes)
    {
        progress.Report("检查更新所需空间…", true);
        var plan = clients.CreatePlan(transaction, metadata, sources, PatchPaths(patches));
        transactions.CheckSpace(checked(plan.RequiredBytes + patches.Sum(patch => patch.UndoBytes)));
        var applied = await transactions.ApplyPatches(transaction, patches, hashes, metadata["cn"]);
        if (applied.Count != patches.Count)
        {
            plan = clients.CreatePlan(transaction, metadata, sources, PatchPaths(applied));
            transactions.CheckSpace(plan.RequiredBytes);
        }
        var verified = new HashSet<(string, string)>();
        foreach (var patch in applied)
            foreach (var reference in patch.References)
            {
                var item = transaction.Items.SingleOrDefault(item => item.Region == reference.Client);
                if (item != null)
                {
                    var entry = metadata[reference.Client].Files.Single(entry => entry.Name == reference.Name);
                    var source = sources.Find(item, entry);
                    if (source.Path == null)
                        throw new IOException("局部更新结果无法用于准备客户端。");
                    verified.Add((reference.Client, entry.Name));
                }
            }
        plan = plan.WithVerifiedPatches(verified);
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        var targets = plan.RebuildTargets();
        var wanted = targets.SelectMany(entry => entry.Chunks).Select(chunk => (chunk.Md5, chunk.Size)).Distinct().ToArray();
        foreach (var client in c.ClientsInOrder.OrderBy(x => x.Info.Id == "cn" ? 0 : 1))
        {
            var latest = metadata[client.Info.Id];
            progress.Report("查找可复用的本地资源：" + client.Info.Name, true);
            var localManifest = Json.Read<Manifest>(context.Layout.Manifest(client.Info.Id)) ?? (Paths.Version(client.Directory) == latest.Version ? latest : null);
            if (localManifest != null)
                Resources.Index.Add(index, localManifest, client.Directory, wanted, ct, message => progress.Report(message, true), "查找本地资源·" + client.Info.Name);
        }
        Resources.PlanReads(targets, index);
        var providers = ResourcePreparation.Providers(metadata["cn"], wanted.ToHashSet());
        foreach (var client in plan.Clients)
        {
            var item = client.Item;
            await transactions.PrepareClient(item, transaction, () => clients.Build(client, sources, hashes, index, providers));
            hashes.Save();
            ResourcePreparation.AddIndex(index, metadata[item.Region], item.Stage, ct, message => progress.Report(message, true), "整理更新索引·" + c.Game.Client(item.Region).Name);
            Resources.RefreshReads(targets, index);
        }
        foreach (var item in transaction.Items)
            Resources.Index.Add([], metadata[item.Region], item.Root, [], ct, message => progress.Report(message, true), "更新资源索引·" + c.Game.Client(item.Region).Name);
    }
    HashSet<string> PatchPaths(IEnumerable<PatchPlan> patches)
        => patches.SelectMany(plan => plan.References.Select(reference => Paths.Safe(c.ClientDirectory(reference.Client), reference.Name)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        var result = new Dictionary<string, Manifest>();
        string cache = context.Layout.Manifests;
        foreach (var client in c.ClientsInOrder.Select(x => x.Info).Append(c.Game.Client("cn")).DistinctBy(x => x.Id).OrderBy(x => x.Id == "cn" ? 0 : 1))
        {
            context.Log("获取正式资源清单：" + client.Name);
            var manifest = await official.Metadata(client.Id, c.Config.Languages.ToArray(), cache, ct);
            if (c.Clients.FirstOrDefault(x => x.Id == client.Id) is { } installed)
                manifest = ResourceSelection.Apply(c.Game, client, installed.Directory, manifest);
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("未获取到 B服登录组件信息，请稍后重试。");
            result[client.Id] = manifest;
        }
        return result;
    }
}
