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
        var cached = metadata.Values.SelectMany(x => x.CachedManifests).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sdkCache = new SdkPackageCache(Context.Official, c.CacheDir, c.Game);
        foreach (string id in metadata.Keys.ToArray())
            metadata[id] = (await sdkCache.Resolve(metadata[id], Context.Log, ct)) with { CachedManifests = cached };
        var catalog = new ManifestCatalog(c, metadata);
        string cnVersion = metadata["cn"].Version;
        string version = metadata.Values.All(x => x.Version == cnVersion) ? cnVersion : "mixed";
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
            foreach (var client in c.Clients.Where(x => !readiness[x.Id]))
                foreach (var plugin in catalog[client.Id].Plugins.Values)
                    if (plugin.Files.Any(f => !hashes.Matches(Paths.Safe(client.Directory, f.Name), f)))
                        await sdkCache.ResolvePackage(plugin, Context.Log, ct, plugin: true);
            OperationMetrics.Active.Value?.Next("transaction");
            transaction = Transactions.Begin(readiness, transaction);
            OperationMetrics.Active.Value?.Next("patchPlan");
            var sources = new PreparationSources(c, transaction, catalog, hashes, sdkCache);
            progress.Report("规划共享资源局部更新…", true);
            var patches = PatchPlanner.Create(c, catalog, hashes, transaction, ct);
            (applied, transaction) = await Prepare(transaction, sources, patches, hashes);
        }
        foreach (var client in c.ClientsInOrder.Where(client => transaction == null || !transaction.Items.Any(item => item.Region == client.Info.Id)))
            UpdateIndex(catalog, client.Info.Id, client.Directory);
        OperationMetrics.Active.Value?.Next("share");
        var result = pool.Share(catalog, hashes, version);
        OperationMetrics.Active.Value?.Next("save");
        maintenance.SaveInstalled(metadata, hashes, transaction);
        if (transaction != null) Transactions.Complete(transaction, hashes, catalog);
        // Retiring pool and backup names can change the NTFS cache key after the last handle closes.
        foreach (var patch in applied)
            if (!hashes.Matches(c.Layout.ObjectPath(patch.Latest.Md5), patch.Latest))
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
                && (manifest.Sdk == null || config.GetValueOrDefault("sdk_version", "") == manifest.Sdk.Version)
                && manifest.Plugins.All(p => config.GetValueOrDefault($"plugin_{p.Key}_version") == p.Value.Version);
        }
        Context.Log("核对本地资源与官方清单…");
        var readiness = new Dictionary<string, bool>();
        foreach (var client in c.ClientsInOrder)
            readiness.Add(client.Info.Id, await Valid(client));
        return readiness;
    }
    async Task<(IReadOnlyList<PatchPlan>, Transaction)> Prepare(Transaction transaction, PreparationSources sources,
        IReadOnlyList<PatchPlan> patches, Hashes hashes)
    {
        progress.Report("检查更新所需空间…", true);
        var catalog = sources.Catalog;
        var targets = PatchTargets(patches);
        OperationMetrics.Active.Value?.Next("runtimeScan");
        var plan = await clients.CreatePlan(transaction, sources, targets);
        OperationMetrics.Active.Value?.Next("spaceCheck");
        Transactions.CheckSpace(checked(plan.RequiredBytes + patches.Sum(patch => patch.UndoBytes)));
        OperationMetrics.Active.Value?.Next("patch");
        var applied = await Transactions.ApplyPatches(transaction, patches, hashes, catalog["cn"]);
        if (applied.Count != patches.Count)
        {
            targets = PatchTargets(applied);
            plan = await clients.CreatePlan(transaction, sources, targets);
            Transactions.CheckSpace(plan.RequiredBytes);
        }
        foreach (var (region, name) in targets)
        {
            var item = transaction.Items.SingleOrDefault(x => x.Region == region);
            if (item != null && sources.Find(item, catalog.ByName(region)[c.Game.Normalize(name)]).Path == null)
                throw new IOException("局部更新结果无法用于准备客户端。");
        }
        OperationMetrics.Active.Value?.Next("sources");
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        var demand = new ChunkDemand(plan.Clients, targets, ct);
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
        Resources.Resolver.Reuse.Plan(demand.Frequency);
        var windows = Resources.PlanReads(wanted, index);
        var providers = ResourcePreparation.Providers(catalog["cn"], wanted);
        OperationMetrics.Active.Value?.Next("build");
        foreach (var client in plan.Clients)
        {
            var item = client.Item;
            using (Native.HoldDirectory(item.Stage, item.StageId))
            {
                Transactions.MarkStage(item, transaction);
                await clients.Build(client, sources, hashes, index, providers, windows);
            }
            demand.Finish(item.Region);
            if (wanted.Count == 0) continue;
            ResourcePreparation.AddStageIndex(index, catalog[item.Region], item.Stage, wanted, progress,
                "整理更新索引·" + c.Game.Client(item.Region).Name, ct);
            windows = Resources.PlanReads(wanted, index);
        }
        hashes.Save();
        foreach (var item in transaction.Items)
            UpdateIndex(catalog, item.Region, item.Root);
        Context.TransactionBoundary("resources-prepared");
        long remaining = plan.Clients.Sum(x => x.RuntimeBytes);
        var proofs = new Dictionary<string, ClientProof>();
        var managed = new HashSet<string>();
        foreach (var client in plan.Clients)
        {
            var item = client.Item;
            remaining -= client.RuntimeBytes;
            using (Native.HoldDirectory(item.Stage, item.StageId))
            {
                if (!transaction.OwnsStage(item.Stage, item.Region, c.GameId))
                    throw new IOException("暂存客户端归属发生变化。");
                var (originals, configHash) = clients.CopyRuntime(client, catalog, bytes => Transactions.CheckSpace(checked(remaining + bytes)));
                var info = c.Game.Client(item.Region);
                var exe = catalog.ByName(item.Region)[c.Game.Normalize(info.Executable)];
                string data = Paths.ReadPath(item.Stage, info.DataDirectory);
                proofs.Add(item.Region, new(catalog[item.Region].Version, exe.Size, exe.Md5,
                    Native.DirectoryId(data) ?? throw new IOException("暂存数据目录缺失。"), ClientProof.ConfigHash(item.Stage), originals, [],
                    Json.WriteIfChanged(c.Layout.Manifest(item.Region), catalog[item.Region], ct, c.Layout.PendingManifest(item.Region))));
                if (configHash != null) proofs[item.Region].Retired = new() { [originals["config.ini"]] = configHash };
            }
            // Only a later backup of the same physical file can lose its fingerprint
            // when an earlier backup is unlinked. A surviving live link needs no extra proof.
            foreach (var (name, original) in proofs[item.Region].Originals)
            {
                if (!original.StartsWith("id:", StringComparison.Ordinal) || managed.Add(original)) continue;
                var target = Native.TryStamp(Paths.ReadPath(item.Stage, name), confirmPath: true);
                if (target != null && original.StartsWith("id:" + target.Id + ":", StringComparison.Ordinal)) continue;
                string path = Paths.ReadPath(item.Root, name);
                var stamp = Native.TryStamp(path, confirmPath: true);
                if (stamp == null || "id:" + stamp.Fingerprint != original) throw new IOException("原文件已变化：" + path);
                (proofs[item.Region].Retired ??= [])[original] = hashes.RecoveryDigest(path, stamp, ct);
            }
            Context.TransactionBoundary("prepared");
        }
        foreach (var patch in applied)
        {
            Context.BeforeWrite();
            string next = c.Layout.ObjectPath(patch.Latest.Md5);
            Native.LinkVerified(c.Layout.ObjectPath(patch.Previous.Md5), next, patch.Identity, replace: false);
            foreach (var reference in patch.References)
                proofs[reference.Client].Patches.Add(reference.Name, patch.Identity);
        }
        OperationMetrics.Active.Value?.Next("commit");
        return (applied, Transactions.Commit(transaction, proofs, hashes));
    }

    void UpdateIndex(ManifestCatalog catalog, string region, string directory)
    {
        var manifest = catalog[region];
        Resources.Index.Add([], manifest, directory, [], ct, message => progress.Report(message, true),
            "更新资源索引·" + c.Game.Client(region).Name, catalog.Signatures(manifest, ct));
    }
    static HashSet<(string Client, string Name)> PatchTargets(IEnumerable<PatchPlan> patches) =>
        patches.SelectMany(p => p.References).Select(r => (r.Client, r.Name)).ToHashSet();
    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        var result = new Dictionary<string, Manifest>();
        string cache = c.Layout.Manifests;
        foreach (var client in c.ClientsInOrder.Select(x => x.Info).Prepend(c.Game.Client("cn")).DistinctBy(x => x.Id))
        {
            Context.Log("获取正式资源清单：" + client.Name);
            var manifest = await Context.Official.Metadata(client.Id, c.Config.Languages.ToArray(), cache, ct);
            if (c.Clients.FirstOrDefault(x => x.Id == client.Id) is { } installed)
            {
                manifest = ResourceSelection.Apply(c.Game, client, installed.Directory, manifest);
                manifest.ValidateClient(client);
            }
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("未获取到 B服登录组件信息，请稍后重试。");
            result[client.Id] = manifest;
        }
        return result;
    }
}
