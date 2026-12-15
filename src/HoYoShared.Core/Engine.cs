namespace HoYoShared.Core;

/// <summary>Public operations and update workflow; resource and transaction services own their work.</summary>
public sealed class Engine : IDisposable
{
    internal WorkspaceContext Context { get; }
    internal ResourcePreparation Resources { get; }
    internal UpdateTransaction Transactions { get; }
    readonly SharedPool pool;
    readonly ClientPreparation clients;
    readonly WorkspaceMaintenance maintenance;
    public Engine(Workspace settings, Action<string> report, CancellationToken token = default, Official? source = null)
    {
        Context = new(settings, report, token, source);
        Resources = new(Context);
        pool = new(Context);
        Transactions = new(Context, Resources);
        clients = new(Context, Resources, pool);
        maintenance = new(Context, Resources, pool);
    }
    public Task<UpdateResult> Update() => Transactions.Run(UpdateCore);
    public Task<CheckResult> CheckAsync(bool full = false) => maintenance.CheckAsync(full);
    public UsageResult Usage() => maintenance.Usage();
    public ClearCacheResult ClearCache() => new(maintenance.ClearCache());
    public void Dispose() { Transactions.Dispose(); Resources.Dispose(); Context.Official.Dispose(); }

    Workspace c => Context.Workspace;
    CancellationToken ct => Context.Token;
    StageProgress progress => Context.Progress;
    async Task<UpdateResult> UpdateCore()
    {
        Resources.ResetJobs();
        Context.Log($"获取{c.ScopeName}资源清单…");
        OperationMetrics.Active.Value?.Next("manifest");
        var metadata = await ReadManifests();
        var sdkCache = new SdkPackageCache(Context.Official, c.CacheDir, c.Game);
        foreach (string id in metadata.Keys.ToArray())
            metadata[id] = await sdkCache.Resolve(metadata[id], Context.Log, ct);
        var catalog = new ManifestCatalog(c, metadata);
        string version = metadata.Values.Select(x => x.Version).Distinct().Count() == 1 ? metadata["cn"].Version : "mixed";
        var verification = new VerificationProgress(Context.Log);
        using var hashes = new Hashes(c.DataDir, ct, verification.Read);
        Context.BeforeWrite(true);
        pool.Ensure();
        OperationMetrics.Active.Value?.Next("verify");
        var readiness = await CheckReadiness(catalog, hashes, verification);
        var transaction = Transactions.Read();
        IReadOnlyList<PatchPlan> applied = [];
        if (!readiness.Values.All(value => value) || transaction != null)
        {
            OperationMetrics.Active.Value?.Next("plan");
            transaction = Transactions.Create(readiness, transaction);
            Transactions.Begin(transaction);
            var sources = new PreparationSources(c, transaction, catalog, hashes, pool.ObjectPath, sdkCache.FilePath);
            progress.Report("规划共享资源局部更新…", true);
            var patches = PatchPlanner.Create(c, catalog, hashes, transaction, ct);
            applied = await Prepare(transaction, sources, patches, hashes);
            OperationMetrics.Active.Value?.Next("commit");
            transaction = Transactions.Commit(transaction);
        }
        foreach (var client in c.ClientsInOrder.Where(client => transaction == null || !transaction.Items.Any(item => item.Region == client.Info.Id)))
            UpdateIndex(catalog, client.Info.Id, client.Directory);
        OperationMetrics.Active.Value?.Next("share");
        var result = pool.Share(catalog, hashes, version);
        OperationMetrics.Active.Value?.Next("save");
        maintenance.SaveInstalled(metadata, hashes);
        if (transaction != null) Transactions.Complete(transaction);
        // Retiring pool and backup names can change the NTFS cache key after the last handle closes.
        foreach (var patch in applied)
            if (!hashes.Matches(pool.ObjectPath(patch.Latest), patch.Latest))
                throw new IOException("共享文件在提交后发生变化，请重新检查。");
        OperationMetrics.Active.Value?.Next("cleanup");
        maintenance.Complete(metadata, hashes, result);
        return result;
    }
    async Task<Dictionary<string, bool>> CheckReadiness(ManifestCatalog catalog, Hashes hashes, VerificationProgress verification)
    {
        var scanner = new VerificationScan(hashes, Resources.Scheduler, verification, Resources.Index, Context.Journal);
        async Task<bool> Valid(ClientInstall client)
        {
            var manifest = catalog[client.Info.Id];
            if (Paths.Version(client.Directory) != manifest.Version)
                return false;
            var files = catalog.Files(client.Info.Id);
            var checkedFiles = await scanner.Run(client.Directory, files, "核对" + client.Info.Name, false, true, ct);
            if (checkedFiles.Contains(false))
            {
                Context.Log($"{client.Info.Name}需要补齐或修复资源。");
                return false;
            }
            // Verification may take minutes. Re-read the client's identity before accepting it.
            var config = Paths.ReadConfig(client.Directory);
            return config.GetValueOrDefault("game_version", "") == manifest.Version
                && config.GetValueOrDefault("channel", "") == client.Info.Channel
                && (manifest.Sdk == null || config.GetValueOrDefault("sdk_version", "") == manifest.Sdk.Version);
        }
        Context.Log("核对本地资源与官方清单…");
        var readiness = new Dictionary<string, bool>();
        foreach (var client in c.ClientsInOrder)
            readiness.Add(client.Info.Id, await Valid(client));
        return readiness;
    }
    async Task<IReadOnlyList<PatchPlan>> Prepare(Transaction transaction, PreparationSources sources,
        IReadOnlyList<PatchPlan> patches, Hashes hashes)
    {
        progress.Report("检查更新所需空间…", true);
        var catalog = sources.Catalog;
        var plan = clients.CreatePlan(transaction, sources, PatchPaths(patches));
        Transactions.CheckSpace(checked(plan.RequiredBytes + patches.Sum(patch => patch.UndoBytes)));
        OperationMetrics.Active.Value?.Next("patch");
        var applied = await Transactions.ApplyPatches(transaction, patches, hashes, catalog["cn"]);
        if (applied.Count != patches.Count)
        {
            plan = clients.CreatePlan(transaction, sources, PatchPaths(applied));
            Transactions.CheckSpace(plan.RequiredBytes);
        }
        var verified = new HashSet<(string, string)>();
        foreach (var patch in applied)
            foreach (var reference in patch.References)
            {
                var item = transaction.Items.SingleOrDefault(item => item.Region == reference.Client);
                if (item != null)
                {
                    var entry = catalog.ByName(reference.Client)[c.Game.Normalize(reference.Name)];
                    var source = sources.Find(item, entry);
                    if (source.Path == null)
                        throw new IOException("局部更新结果无法用于准备客户端。");
                    verified.Add((reference.Client, entry.Name));
                }
            }
        OperationMetrics.Active.Value?.Next("sources");
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        var demand = new ChunkDemand(plan.Clients, verified, ct);
        var wanted = demand.Wanted;
        foreach (var client in c.ClientsCnFirst)
        {
            if (wanted.Count == 0) break;
            var latest = catalog[client.Info.Id];
            progress.Report("查找可复用的本地资源：" + client.Info.Name, true);
            var localManifest = catalog.Installed(client.Info.Id) ?? (Paths.Version(client.Directory) == latest.Version ? latest : null);
            if (localManifest != null)
                Resources.Index.Add(index, localManifest, client.Directory, wanted, ct, message => progress.Report(message, true), "查找本地资源·" + client.Info.Name, catalog.Signatures(localManifest, ct));
        }
        Resources.PlanReads(demand, index);
        var providers = ResourcePreparation.Providers(catalog["cn"], wanted);
        OperationMetrics.Active.Value?.Next("build");
        long remaining = plan.RequiredBytes;
        foreach (var client in plan.Clients)
        {
            remaining -= client.RequiredBytes;
            var item = client.Item;
            await Transactions.PrepareClient(item, transaction, () => clients.Build(client, sources, hashes, index, providers,
                runtime => Transactions.CheckSpace(checked(remaining + runtime))));
            hashes.Save();
            demand.Finish(item.Region);
            if (wanted.Count == 0) continue;
            ResourcePreparation.AddStageIndex(index, catalog[item.Region], item.Stage, wanted, progress,
                "整理更新索引·" + c.Game.Client(item.Region).Name, ct);
            Resources.RefreshReads(wanted, index);
        }
        foreach (var item in transaction.Items)
            UpdateIndex(catalog, item.Region, item.Root);
        return applied;
    }

    void UpdateIndex(ManifestCatalog catalog, string region, string directory)
    {
        var manifest = catalog[region];
        Resources.Index.Add([], manifest, directory, [], ct, message => progress.Report(message, true),
            "更新资源索引·" + c.Game.Client(region).Name, catalog.Signatures(manifest, ct));
    }
    HashSet<string> PatchPaths(IEnumerable<PatchPlan> patches)
        => patches.SelectMany(plan => plan.References.Select(reference => Paths.Safe(c.ClientDirectory(reference.Client), reference.Name)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        var result = new Dictionary<string, Manifest>();
        string cache = Context.Layout.Manifests;
        foreach (var client in c.ClientsInOrder.Select(x => x.Info).Prepend(c.Game.Client("cn")).DistinctBy(x => x.Id))
        {
            Context.Log("获取正式资源清单：" + client.Name);
            var manifest = await Context.Official.Metadata(client.Id, c.Config.Languages.ToArray(), cache, ct);
            if (c.Clients.FirstOrDefault(x => x.Id == client.Id) is { } installed)
            {
                manifest = ResourceSelection.Apply(c.Game, client, installed.Directory, manifest);
                var files = manifest.Files;
                if (string.IsNullOrWhiteSpace(manifest.Version) ||
                    !files.Any(e => e.Size > 0 && e.Name.Equals(client.Executable, StringComparison.OrdinalIgnoreCase)) ||
                    !files.Any(e => e.Size > 0 && e.Name.Replace('\\', '/').StartsWith(client.DataDirectory + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException(client.Name + "清单缺少程序或游戏资源，已停止更新。");
            }
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("未获取到 B服登录组件信息，请稍后重试。");
            result[client.Id] = manifest;
        }
        return result;
    }
}
