namespace HoYoShared.Core;

// Coordinates phases. File preparation and persisted transaction transitions
// are handled by their owners; preparation decisions live in UpdatePlan.
internal sealed class UpdateOperation(WorkspaceContext context, ResourcePreparation resources, ClientPreparation clients,
    SharedPool pool, SharedPatches patches, UpdateTransaction transactions, WorkspaceMaintenance maintenance)
{
    Settings c => context.Settings;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    Official official => context.Official;
    IoScheduler io => resources.Scheduler;
    void BeforeWrite(bool force = false) => context.BeforeWrite(force);
    void Log(string message) => context.Log(message);
    public async Task Run()
    {
        c.Validate();
        using var guard = WorkspaceLease.Acquire(c);
        Settings.EnsureCurrent(c);
        Library.ValidateOwnership(c);
        context.Updating = true;
        try
        {
            BeforeWrite(true);
            transactions.Recover();
            Preflight.Check(c, ct, message => progress.Report(message));
            await RunCore();
        }
        catch (Exception error)
        {
            try { resources.ClearReaders(); transactions.FinishPatchesAfterFailure(); }
            catch (Exception recovery)
            { throw new IOException("共享资源更新尚未恢复，请保留恢复文件并重新打开管理器完成更新。", new AggregateException(error, recovery)); }
            throw;
        }
        finally { context.Updating = false; }
    }
    async Task RunCore()
    {
        resources.ResetJobs();
        official.Progress = value => { if (value.Retry) io.Retry(); progress.Transfer(value); };
        Log($"获取{c.ScopeName}资源清单…");
        var metadata = await ReadManifests();
        var sdkCache = new SdkPackageCache(official, c.CacheDir, c.Game);
        foreach (string id in metadata.Keys.ToArray())
            metadata[id] = await sdkCache.Resolve(metadata[id], Log, ct);
        string version = metadata.Values.Select(x => x.Version).Distinct().Count() == 1 ? metadata["cn"].Version : "mixed";
        var verification = new VerificationProgress(Log);
        using var hashes = new Hashes(c.DataDir, ct, verification.Read);
        BeforeWrite(true);
        pool.Ensure();
        var readiness = await CheckReadiness(metadata, hashes, verification);
        var transaction = transactions.Read();
        if (!readiness.Values.All(value => value) || transaction != null)
        {
            transaction = transactions.Create(readiness, transaction);
            transactions.Begin(transaction);
            var sources = new PreparationSources(c, transaction, metadata, hashes, pool.ObjectPath, sdkCache.FilePath);
            progress.Report("规划共享资源局部更新…", true);
            var plan = new UpdatePlan(metadata, transaction, sources, patches.PlanUpdate(metadata, hashes, transaction, ct));
            await Prepare(plan, hashes);
            transaction = transactions.Commit(transaction);
        }
        foreach (var client in c.ClientsInOrder.Where(client => transaction == null || !transaction.Items.Any(item => item.Region == client.Info.Id)))
            resources.Index.Add([], metadata[client.Info.Id], client.Directory, [], ct, message => progress.Report(message, true), "更新资源索引·" + client.Info.Name);
        var shared = pool.Share(metadata, hashes);
        maintenance.Complete(metadata, hashes, transaction, version, shared);
    }
    async Task<Dictionary<string, bool>> CheckReadiness(IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, VerificationProgress verification)
    {
        var scanner = new VerificationScan(hashes, io, verification, resources.Index, context.Journal);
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
                Log($"{client.Info.Name}需要补齐或修复资源。");
                return false;
            }
            return Paths.Version(client.Directory) == manifest.Version && Paths.ConfigValue(client.Directory, "channel") == client.Info.Channel
                && (manifest.Sdk == null || Paths.ConfigValue(client.Directory, "sdk_version") == manifest.Sdk.Version);
        }
        Log("核对本地资源与官方清单…");
        var readiness = new Dictionary<string, bool>();
        foreach (var client in c.ClientsInOrder)
            readiness.Add(client.Info.Id, await Valid(client));
        return readiness;
    }
    async Task Prepare(UpdatePlan plan, Hashes hashes)
    {
        var metadata = plan.Metadata;
        var transaction = plan.Transaction;
        var patchPaths = UpdatePlan.PatchPaths(c, plan.Patches);
        progress.Report("检查更新所需空间…", true);
        CheckSpace(checked(clients.RequiredSpace(plan, patchPaths) + plan.Patches.Sum(patch => patch.UndoBytes)));
        var wantedPatches = plan.Patches.SelectMany(patch => patch.Changes).Select(chunk => (chunk.Md5, chunk.Size)).ToHashSet();
        var patchProviders = ResourcePreparation.Providers(metadata["cn"], wantedPatches);
        var patchIndex = new Dictionary<(string, int), List<LocalChunk>>();
        var applied = await patches.Apply(plan.Patches, transaction.Id, hashes, io,
            (entry, chunk, write, token) => resources.TransferPatch(entry, chunk, write, patchIndex, patchProviders, token),
            () => BeforeWrite(true), context.TransactionBoundary, progress, ct);
        if (applied.Count != plan.Patches.Count)
            CheckSpace(clients.RequiredSpace(plan, UpdatePlan.PatchPaths(c, applied)));
        foreach (var patch in applied)
            foreach (var reference in patch.References)
            {
                var item = transaction.Items.SingleOrDefault(item => item.Region == reference.Client);
                if (item != null)
                {
                    var entry = metadata[reference.Client].Files.Single(entry => entry.Name == reference.Name);
                    var source = plan.Sources.Find(item, entry);
                    if (source.Path == null)
                        throw new IOException("局部更新结果无法用于准备客户端。");
                    plan.Assess(item, entry, source.Path);
                }
            }
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        var targets = plan.RebuildTargets();
        var wanted = targets.SelectMany(entry => entry.Chunks).Select(chunk => (chunk.Md5, chunk.Size)).Distinct().ToArray();
        foreach (var client in c.ClientsInOrder.OrderBy(x => x.Info.Id == "cn" ? 0 : 1))
        {
            var latest = metadata[client.Info.Id];
            progress.Report("查找可复用的本地资源：" + client.Info.Name, true);
            var localManifest = Json.Read<Manifest>(context.Layout.Manifest(client.Info.Id)) ?? (Paths.Version(client.Directory) == latest.Version ? latest : null);
            if (localManifest != null)
                resources.Index.Add(index, localManifest, client.Directory, wanted, ct, message => progress.Report(message, true), "查找本地资源·" + client.Info.Name);
        }
        resources.PlanReads(targets, index);
        var providers = ResourcePreparation.Providers(metadata["cn"], wanted.ToHashSet());
        foreach (var item in transaction.Items)
        {
            await clients.Build(item, plan, hashes, index, providers);
            context.TransactionBoundary("prepared");
            hashes.Save();
            ResourcePreparation.AddIndex(index, metadata[item.Region], item.Stage, ct, message => progress.Report(message, true), "整理更新索引·" + c.Game.Client(item.Region).Name);
            resources.RefreshReads(targets, index);
        }
        foreach (var item in transaction.Items)
            resources.Index.Add([], metadata[item.Region], item.Root, [], ct, message => progress.Report(message, true), "更新资源索引·" + c.Game.Client(item.Region).Name);
    }
    void CheckSpace(long bytes)
    {
        context.SpaceEstimate(bytes);
        if (context.AvailableSpace() < checked(bytes + Preflight.Reserve))
            throw new IOException($"暂存空间不足，建议至少留出 {bytes / 1073741824.0 + 2:F1} GiB。");
    }
    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        var result = new Dictionary<string, Manifest>();
        string cache = Path.Combine(c.DataDir, "manifests");
        foreach (var client in c.ClientsInOrder.Select(x => x.Info).Append(c.Game.Client("cn")).DistinctBy(x => x.Id).OrderBy(x => x.Id == "cn" ? 0 : 1))
        {
            Log("获取正式资源清单：" + client.Name);
            var manifest = await official.Metadata(client.Id, c.Languages, cache, ct);
            if (c.Clients.FirstOrDefault(x => x.Id == client.Id) is { } installed)
                manifest = ResourceSelection.Apply(c.Game, client, installed.Directory, manifest);
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("未获取到 B服登录组件信息，请稍后重试。");
            result[client.Id] = manifest;
        }
        return result;
    }
}
