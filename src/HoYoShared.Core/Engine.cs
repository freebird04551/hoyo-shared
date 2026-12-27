namespace HoYoShared.Core;

/// <summary>Public operations and update workflow; resource and transaction services own their work.</summary>
public sealed partial class Engine : IDisposable
{
    internal WorkspaceContext Context { get; }
    internal ResourcePreparation Resources { get; }
    readonly UpdateTransaction transaction;
    SharedPool pool => field ??= new(Context, Resources.Scheduler);
    public Engine(Workspace settings, Action<string> report, CancellationToken token = default, Official? source = null)
    {
        Context = new(settings, report, token, source);
        Resources = new(Context);
        transaction = new(Context);
    }
    public Task<UpdateResult> Update() => transaction.Run(UpdateCore);
    public void Dispose() { Resources.Dispose(); Context.Official.Dispose(); }

    Workspace c => Context.Workspace;
    CancellationToken ct => Context.Token;
    StageProgress progress => Context.Progress;
    Hashes StartVerification(out VerificationScan scanner)
    {
        var verification = new VerificationProgress(Context.Log);
        var hashes = new Hashes(c.DataDir, ct, verification.Read);
        scanner = new(hashes, Resources.Scheduler, verification, Resources.Index, Context.Journal);
        return hashes;
    }

    async Task<UpdateResult> UpdateCore()
    {
        Context.Log($"获取{c.ScopeName}资源清单…");
        OperationMetrics.Current?.Next("manifest");
        var metadata = await ReadManifests();
        var cached = metadata.Values.SelectMany(x => x.CachedManifests).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        SdkPackageCache.ClearInterrupted(c, ct, progress.Report);
        using var hashes = StartVerification(out var scanner);
        var sdkCache = Context.SdkCache;
        bool exhausted = false;
        long Reclaim(long required)
        {
            if (exhausted) return Context.FreeSpace();
            long free = transaction.Reclaim(required, metadata.Values);
            exhausted = free < required;
            return free;
        }
        foreach (var (id, manifest) in metadata)
            metadata[id] = (await sdkCache.Resolve(manifest, Context.Log, ct, hashes, Reclaim)) with { CachedManifests = cached };
        var catalog = new ManifestCatalog(c, metadata, ct);
        foreach (var (client, _) in c.ClientsInOrder) catalog[client.Id].ValidateClient(client, catalog.Files(client.Id), ct);
        string version = metadata.Values.First().Version;
        if (metadata.Values.Any(m => m.Version != version)) version = "mixed";
        Context.BeforeWrite(true);
        pool.Ensure();
        OperationMetrics.Current?.Next("verify");
        Context.Log("核对本地资源与官方清单…");
        var changed = new List<ClientPath>();
        foreach (var client in c.Clients)
            if (!await IsReady(client, catalog, scanner)) changed.Add(client);
        bool rebuilding = changed.Count > 0 || transaction.Pending;
        if (rebuilding)
        {
            scanner.SaveClients(ct);
            // Free obsolete, identity-bound partials before staging plugins.
            if (transaction.Pending) transaction.Confirm();
            Resources.Rebuilds.Prune(catalog, Context, changed);
            var resolved = new Dictionary<string, ChannelSdk>();
            foreach (var client in changed)
                foreach (var plugin in catalog[client.Id].Plugins.Values)
                {
                    if (resolved.TryGetValue(plugin.Md5, out var known) && known.SamePlugin(plugin)) continue;
                    if (plugin.Files.Any(f => !hashes.Matches(Paths.Safe(client.Directory, f.Name), f)))
                        resolved[plugin.Md5] = await sdkCache.ResolvePackage(plugin, Context.Log, ct, plugin: true, hashes: hashes, reclaim: Reclaim);
                }
            OperationMetrics.Current?.Next("transaction");
            await Prepare(changed, catalog, hashes, scanner, Reclaim);
        }
        else if (Context.FreeSpace() <= Preflight.ManifestPlanningThreshold)
            catalog.PlanSaves(Native.AllocationUnit(c.CacheDir));
        Resources.Index.Refresh(catalog.ForIndex(), progress.ReportNow, ct);
        OperationMetrics.Current?.Next("share");
        var result = pool.Share(catalog, hashes, version, scanner);
        if (!rebuilding) scanner.SaveClients(ct);
        scanner = null;
        OperationMetrics.Current?.Next("save");
        await CompleteUpdate(catalog, hashes, result);
        return result;
    }
    async Task<bool> IsReady(ClientPath client, ManifestCatalog catalog, VerificationScan scanner)
    {
        var (id, directory) = client;
        var manifest = catalog[id];
        if (transaction.InitialVersion(id) != manifest.Version && Paths.Version(directory) != manifest.Version) return false;
        var info = c.Game.Client(id);
        var checkedFiles = await scanner.Run(directory, catalog.Files(id), "核对" + info.Name, false, true, ct);
        if (checkedFiles.Contains(false))
        {
            Context.Log($"{info.Name}需要补齐或修复资源。");
            return false;
        }
        // Verification may take minutes. Re-read the client's identity before accepting it.
        var config = Paths.ReadConfig(directory);
        string Value(string key) => config.GetValueOrDefault(key, "");
        return Value("game_version") == manifest.Version && Value("channel") == info.Channel
            && (manifest.Sdk == null || Value("sdk_version") == manifest.Sdk.Version)
            && manifest.Plugins.All(p => Value($"plugin_{p.Key}_version") == p.Value.Version);
    }
    Dictionary<ChunkKey, List<LocalChunk>> LocalSources(ManifestCatalog catalog, IReadOnlyCollection<ChunkKey> wanted)
    {
        var index = new Dictionary<ChunkKey, List<LocalChunk>>();
        if (wanted.Count == 0) return index;
        var queryBatch = new ResourceIndex.QueryBatch(c.ClientDirectories);
        foreach (var (client, directory) in c.ClientsCnFirst)
        {
            if (index.Count == wanted.Count && index.Values.All(locations => locations.Count >= ResourceIndex.SourceLimit)) break;
            var latest = catalog[client.Id];
            progress.ReportNow("查找可复用的本地资源：" + client.Name);
            var localManifest = catalog.Installed(client.Id)?.Data ?? (Paths.Version(directory) == latest.Version ? latest : null);
            if (localManifest != null)
                Resources.Index.Add(index, localManifest, directory, wanted, ct, progress.ReportNow, "查找本地资源·" + client.Name, catalog.Signatures(localManifest), queryBatch);
        }
        return index;
    }
    internal TaskReadPlan PlanReads(ManifestCatalog catalog, Dictionary<ChunkKey, int>.KeyCollection wanted,
        HashSet<ChunkKey>? deferred, bool resuming)
    {
        if (wanted.Count == 0) return new() { Resuming = resuming };
        var manifests = catalog.Manifests.Values.ToArray();
        // Only a resumable foreign tail can require distinguishing domestic nodes.
        var domestic = new Lazy<HashSet<string>>(() => catalog.Manifests.TryGetValue("cn", out var cn)
            ? cn.Entries.Select(e => { ct.ThrowIfCancellationRequested(); return e.Download.UrlPrefix; }).ToHashSet() : []);
        // Consumption removes keys from the demand map before a lazy cache lookup can run.
        var probes = wanted.Count <= 8 ? wanted.ToArray() : null;
        var cacheIndex = new Lazy<ChunkCache.Lookup?>(() => ChunkCache.Index(c.CacheDir, ct, probes));
        (ProviderMap? Providers, Lazy<ProviderMap>? Alternatives) batch = default;
        int repairs = 0;
        TaskReadPlan Lookup(IReadOnlyCollection<ChunkKey> keys, TaskReadPlan? parent = null)
        {
            // Serialize SQLite access. Batch only repeated repairs, never expand local queries.
            lock (manifests)
            {
                var index = LocalSources(catalog, keys);
                bool combine = parent != null && ++repairs == 2;
                var providers = batch.Providers ?? ResourcePreparation.Providers(manifests, combine ? deferred! : keys, ct);
                if (batch.Providers == null) OperationMetrics.Current?.Providers(providers.Count);
                var plan = new TaskReadPlan(parent)
                {
                    Index = index, Providers = providers, Resuming = resuming,
                    CacheIndex = cacheIndex, Domestic = domestic,
                    Deferred = deferred, Repair = deferred == null ? null : Lookup,
                    Windows = TaskReadPlan.Create(index, Resources.Scheduler.Policy.WindowBytes, ct),
                    Alternatives = batch.Alternatives ?? new(() => ResourcePreparation.Providers(manifests, providers.Keys, ct, providers))
                };
                if (combine) batch = (providers, plan.Alternatives);
                return plan;
            }
        }
        bool Immediate(ChunkKey key) { ct.ThrowIfCancellationRequested(); return !deferred!.Contains(key); }
        var reads = Lookup(deferred is { Count: > 0 } ? wanted.Where(Immediate).ToHashSet() : wanted);
        progress.BeginDownloads(reads.Providers.Values.Select(x => x.Chunk), ct, reads.Index.ContainsKey);
        return reads;
    }
    async Task Prepare(IReadOnlyList<ClientPath> changed, ManifestCatalog catalog, Hashes hashes, VerificationScan scanner, Func<long, long> reclaimCache)
    {
        var clients = new ClientPreparation(Context, Resources, transaction);
        bool resuming = transaction.Pending;
        transaction.Begin();
        var (sources, space) = clients.Plan(changed, catalog, hashes);
        if (space.MinimumWrite > space.Released && Preflight.Required(space.MinimumWrite - space.Released) > Context.FreeSpace())
            progress.Notice("空间预警：新增资源可能无法全部写入，正在核对可回收空间…");
        clients.PlanCleanup(changed, sources);
        // When the full plan fits, the final hash-retention pass also collects orphaned objects.
        if (Context.FreeSpace() < Preflight.Required(space.Added, space.JournalPeak))
            pool.Collect(catalog.Assets.Keys.Select(key => { ct.ThrowIfCancellationRequested(); return key.Md5; }).ToHashSet());
        OperationMetrics.Current?.Next("sources");
        Resources.Resolver.Reuse.Plan(sources.Demand);
        try
        {
            var batches = clients.Schedule(changed, catalog, space, reclaimCache);
            var chunks = sources.Pending.Count == 0 ? null : PlanReads(catalog, sources.Demand.Keys, sources.Deferred, resuming);
            OperationMetrics.Current?.Next("build");
            foreach (var (client, files, reclaim) in batches)
            {
                using var guard = transaction.Hold(client);
                await clients.Build(client, files, sources, chunks, reclaim);
            }
        }
        finally
        {
            Resources.Rebuilds.ClearPlan();
            Resources.Resolver.Reuse.Plan([]);
            progress.EndDownloads();
        }
        hashes.Save();
        Context.TransactionBoundary("prepared");
        transaction.Confirm();
        foreach (var client in changed)
        {
            using var guard = transaction.Hold(client);
            clients.Finish(client, sources, scanner);
            Context.TransactionBoundary("configured");
        }
    }

    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        string cache = c.Layout.Manifests;
        var clients = c.ClientsInOrder.Select(x => x.Info).Where(x => x.Id != "cn").Prepend(c.Game.Client("cn")).ToArray();
        async Task<Manifest?> Read(ClientInfo client, CancellationToken ct)
        {
            string? directory = c.FindClientDirectory(client.Id);
            Context.Log("获取正式资源清单：" + client.Name);
            Manifest manifest;
            try { manifest = await Context.Official.Metadata(client.Id, c.Config.Languages.ToArray(), cache, ct); }
            catch (Exception error) when (directory == null && client.Id == "cn" && Official.CanRetry(error, ct))
            {
                Context.Log("官服清单暂不可用，继续使用所选区服的官方清单。");
                return null;
            }
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("未获取到 B服登录组件信息，请稍后重试。");
            return directory == null ? manifest : ResourceSelection.Apply(c.Game, client, directory, manifest, ct);
        }
        // Keep at most two requests in flight and collect results in source priority order.
        if (clients.Length > 1) Context.Official.ManifestBatch = new();
        try
        {
            var reads = await Official.ReadBatch(clients, 2, Read, ct);
            return reads.Index().Where(x => x.Item != null).ToDictionary(x => clients[x.Index].Id, x => x.Item!);
        }
        finally { Context.Official.ManifestBatch = null; }
    }
}
