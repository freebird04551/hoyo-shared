using static FixtureBytes;

internal static class SourcePlanTests
{
    sealed class OfflinePrimary(GameDefinition game, byte[] bytes, HttpStatusCode? status = null) : Official(game)
    {
        public List<string> Requests { get; } = [];
        public bool Recovered, AlternateOffline;
        public override Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            Requests.Add(url);
            bool offline = url.StartsWith("https://cn.") ? !Recovered : AlternateOffline;
            return offline ? throw new HttpRequestException(null, null, status) : Task.FromResult(bytes);
        }
    }
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.PathFor("SourcePlans");
        var settings = TestFixtures.Workspace(root, "genshin", "cn", "global", "bili");
        byte[] bytes = [1, 2, 3];
        Entry EntryFor(string region) => TestFixtures.FileEntry(settings.Game.Client(region).DataDirectory + "/StreamingAssets/common.blk",
            bytes, $"https://{region}.mihoyo.com", region + "-chunk");
        var cn = EntryFor("cn"); var global = EntryFor("global");
        var login = new Entry { Name = "plugins/login.dll", Md5 = Hashes.Digest(bytes), Size = bytes.Length, Category = "channel-sdk" };
        var sdk = new ChannelSdk { Md5 = Hashes.Digest([4]), Files = [login] };
        var metadata = new Dictionary<string, Manifest> { ["cn"] = new() { Entries = [cn] }, ["global"] = new() { Entries = [global] }, ["bili"] = new() { Sdk = sdk } };
        var item = settings.Clients.Single(x => x.Id == "global");
        using var hashes = new Hashes(settings.DataDir);
        using var official = new Official(settings.Game);
        var catalog = new ManifestCatalog(settings, metadata);
        var log = new List<string>();
        var context = new WorkspaceContext(settings, log.Add, default, official);
        using var resources = new ResourcePreparation(context);
        var clients = new ClientPreparation(context, resources, new(context));
        using (var engine = TestFixtures.CreateIdleEngine(settings))
        using (var metrics = OperationMetrics.Start())
        {
            var deferred = Enumerable.Range(0, 17000).Select(i => new Chunk { Md5 = i.ToString("x32"), Size = 1 }).ToList();
            var demand = deferred.ToDictionary(x => x.Key, _ => 1);
            var layouts = new ManifestCatalog(settings, metadata.ToDictionary(p => p.Key,
                p => p.Value with { Version = "2", Entries = [cn with { Chunks = deferred }] }));
            var plan = engine.PlanReads(layouts, demand.Keys, demand.Keys.ToHashSet(), false);
            TaskReadPlan Repair(int i) => plan.Repair!([deferred[i].Key], plan);
            var initialRepair = Repair(0);
            var second = Repair(1);
            var third = Repair(16999);
            tests.Check("A large repair shares provider scans without expanding the first lookup",
                initialRepair.Providers.Count == 1 && ReferenceEquals(second.Providers, third.Providers)
                && third.Providers.ContainsKey(deferred[^1].Key) && metrics.ProviderScans == 3);
        }
        string sdkFile = context.SdkCache.FilePath(sdk, login);
        Write(sdkFile, bytes);
        tests.Check("Catalog selects SDK overrides and caches one view per operation",
            catalog.Files("cn") == catalog.Files("cn")
            && catalog.ByName("global")[settings.Game.Normalize(cn.Name)] == global
            && catalog.Sdk("bili", login.Name) == sdk);
        var (sources, space) = clients.Plan(settings.Clients, catalog, hashes);
        var filtered = new ManifestCatalog(settings, new Dictionary<string, Manifest>
            { ["cn"] = new() { Entries = [cn, login with { Category = "launcher-plugin" }], ExcludedFiles = [cn.Name] } });
        tests.Check("The download lookup retains excluded CN assets and omits launcher plugins",
            filtered.ByName("cn").Count == 1 && filtered.Download(global).Download == cn.Download &&
            ReferenceEquals(filtered.Download(login), login));
        var unordered = TestFixtures.ChunkedEntry("unordered.bin", [[1], [2]]);
        unordered.Chunks.Reverse();
        var sorting = new PreparationSources(settings, catalog, hashes, context.SdkCache);
        var sortTarget = new PreparationSources.Source("unordered.bin", null, unordered, false, null, false);
        var layout = sorting.PlanChunks("cn", sortTarget, null, default);
        tests.Check("Admission reuses sorted blocks without mutating the manifest",
            layout[0].Offset == 0 && unordered.Chunks[0].Offset == 1 && ReferenceEquals(sorting.TakeSorted(sortTarget), layout));
        sorting.PlanChunks("cn", sortTarget, null, default);
        unordered.Chunks[0] = unordered.Chunks[0] with { Id = "replacement" };
        tests.Check("Changed source blocks discard a previously sorted layout", sorting.TakeSorted(sortTarget) == null);
        var six = GameCatalog.Get("honkai3");
        string groupRoot = Path.Combine(root, "Six");
        var regions = Workspace.Create(groupRoot, six.Id, six.Clients.Select(x => new ClientPath(x.Id, Path.Combine(groupRoot, x.Id))));
        var asset = cn with { Name = "BH3_Data/StreamingAssets/a.BLK" };
        var repeated = asset with { Name = "BH3_Data/StreamingAssets/b.BLK", Md5 = Hashes.Digest([7]) };
        var groups = new ManifestCatalog(regions, six.Clients.ToDictionary(x => x.Id, x => new Manifest
        {
            Entries = x.Id == "cn" ? [asset, repeated, repeated with { Name = "BH3_Data/StreamingAssets/c.BLK" }] : [asset]
        })).TakeSharedGroups();
        tests.Check("Sharing keeps six distinct clients in order and ignores repeats within a single client",
            groups.Length == 1 && groups[0].Select(x => x.Client.Id).SequenceEqual(regions.Clients.Select(c => c.Id)));
        var regional = new ManifestCatalog(regions, six.Clients.ToDictionary(x => x.Id, x => new Manifest
        {
            Entries = x.Id == "cn" ? [asset, repeated] : [asset with { Download = global.Download }]
        }));
        var indexed = regional.ForIndex().ToArray();
        tests.Check("Five overseas regions reuse one signature set even when CN has a different layout",
            indexed.Skip(1).All(x => ReferenceEquals(x.Signatures, indexed[1].Signatures))
            && indexed[0].Signatures.Catalog != indexed[1].Signatures.Catalog);
        using (var stop = new CancellationTokenSource())
        {
            var cleanup = new ManifestCatalog(regions, regional.Manifests, stop.Token);
            _ = cleanup.Assets;
            stop.Cancel();
            tests.Check("Cancellation interrupts filtering already indexed shared groups",
                TestRun.FailsWith<OperationCanceledException>(() => cleanup.TakeSharedGroups()));
        }
        var local = new PreparationSources(regions, regional, hashes, context.SdkCache);
        string Peer(int i) => Paths.Safe(regions.Clients[i].Directory, asset.Name);
        Write(Peer(5), bytes);
        using (var probes = OperationMetrics.Start())
        {
            var firstPeer = local.Find(regions.Clients[0], asset, default);
            long cold = probes.MetadataQueries;
            var nextPeer = local.Find(regions.Clients[1], asset, default);
            tests.Check("Six-region lookup rechecks the last usable peer before probing missing ones",
                firstPeer.Link && nextPeer.Path == firstPeer.Path && probes.MetadataQueries - cold < cold);
            Write(Peer(5), [4, 5, 6]);
            Write(Peer(2), bytes);
            tests.Check("An edited peer falls back to a newly available verified copy",
                local.Find(regions.Clients[1], asset, default).Path == Peer(2));
        }
        var cancelled = new CancellationToken(true);
        tests.Check("Large catalog grouping can stop before building a lookup",
            TestRun.FailsWith<OperationCanceledException>(() => _ = new ManifestCatalog(settings, metadata, cancelled).Assets));
        var same = metadata["cn"] with { Entries = [cn with { Download = global.Download, Chunks = [.. cn.Chunks] }] };
        var other = same with { Entries = [cn with { Chunks = [cn.Chunks[0] with { Offset = 1 }] }] };
        var signatures = catalog.Signatures(metadata["cn"]);
        tests.Check("Identical layouts reuse signatures across download rules but different offsets do not",
            ReferenceEquals(signatures, catalog.Signatures(same)) &&
            signatures.Catalog != catalog.Signatures(other).Catalog);
        var renamed = catalog.Signatures(metadata["global"]);
        tests.Check("Region paths and CDN IDs reuse only the file digests, preserving the independent catalog hash",
            ReferenceEquals(signatures.Files, renamed.Files) && renamed.Catalog != signatures.Catalog
            && renamed.Catalog == CatalogSignatures.Create([global], default).Catalog);
        tests.Check("A divergent region cannot overwrite the original signature buffer",
            signatures.Catalog == CatalogSignatures.Create([cn], default).Catalog && signatures.Matches(0, renamed[0])
            && signatures[0] != catalog.Signatures(other)[0]);
        var extended = same with { Entries = [global, other.Entries[0]] };
        tests.Check("A longer catalog with a different block layout still matches a fresh signature pass",
            catalog.Signatures(extended).Catalog == CatalogSignatures.Create(extended.Entries, default).Catalog);
        long unit = Native.AllocationUnit(settings.CacheDir);
        long overhead = ResumeJournal.PeakAllocation(1, unit);
        int boundary = checked((int)(unit - 64) * 8);
        tests.Check("In-place journals omit the private file identity at allocation boundaries",
            ResumeJournal.PeakAllocation(boundary, unit, bound: false) < ResumeJournal.PeakAllocation(boundary, unit));
        tests.Check("Preflight distinguishes the disk reserve from the actual shortfall",
            TestRun.FailsWith(() => Preflight.CheckSpace(Preflight.Reserve / 2, 0),
                e => e is IOException && e.Message.Contains("64 MiB") && e.Message.Contains("还需腾出 32 MiB")));
        Preflight.CheckSpace(Preflight.Reserve + unit, unit, overhead);
        tests.Check("A serial journal exceeding the reserve must still fit",
            TestRun.FailsWith<IOException>(() => Preflight.CheckSpace(Preflight.Reserve + unit, unit, Preflight.Reserve + 1)));
        context.AvailableSpace = () => Preflight.Reserve + 2 * unit + overhead - 1;
        clients.Schedule(settings.Clients, catalog, space);
        tests.Check("A shared rebuild budgets one journal and compaction, not one per link or local SDK copy",
            space.JournalPeak == overhead && space.SingleJournal == overhead && log[^1].Contains("逐个写入预计可完成")
            && !log[^1].Contains("还差"));
        context.AvailableSpace = () => Preflight.Reserve + 2 * unit - 1;
        clients.Schedule(settings.Clients, catalog, space);
        tests.Check("Serial estimates still report a shortfall when the payload cannot fit", log[^1].Contains("逐个写入预计还差 1 MiB"));
        var many = new Manifest { Entries = Enumerable.Range(0, 8).Select(i => TestFixtures.FileEntry(i + ".bin", bytes)).ToList() };
        var batch = new ManifestCatalog(settings, new Dictionary<string, Manifest>
            { ["cn"] = many, ["global"] = new(), ["bili"] = new() });
        tests.Check("Only concurrent rebuilds contribute to the journal peak",
            clients.Plan([settings.Clients[0]], batch, hashes).Space.JournalPeak == overhead * resources.Scheduler.Policy.Files);
        var separate = new ManifestCatalog(settings, new Dictionary<string, Manifest>
        {
            ["cn"] = new() { Entries = [TestFixtures.FileEntry("a.bin", [1])] },
            ["global"] = new() { Entries = [TestFixtures.FileEntry("b.bin", [2])] }, ["bili"] = new()
        });
        tests.Check("Sequential client batches never reserve simultaneous journals",
            clients.Plan(settings.Clients, separate, hashes).Space.JournalPeak == overhead);
        tests.Check("Small staged files each reserve a cluster and hard links need no second copy",
            unit > bytes.Length && space.Added == 2 * unit && space.UniformCost == (unit, 0L) && space.Reclaims.Count == 0);
        context.AvailableSpace = () => Preflight.Reserve + unit + overhead;
        var nationalClient = settings.Clients.Single(x => x.Id == "cn");
        var equal = new SpacePlan { JournalPeak = overhead };
        equal.Add(nationalClient, cn, unit, unit);
        equal.Add(item, global, unit, unit);
        clients.Schedule(settings.Clients, catalog, equal);
        tests.Check("The journal fits after reclaiming the first replacement's old allocation",
            log[^1].Contains("回收后预计可完成") && !log[^1].Contains("还差"));
        long requested = 0;
        context.AvailableSpace = () => Preflight.Reserve + unit;
        clients.Schedule(settings.Clients, catalog, equal, need => requested = need);
        tests.Check("A serial replacement fitting the reserve skips early cache cleanup", requested == 0);
        context.AvailableSpace = () => Preflight.Reserve;
        clients.Schedule(settings.Clients, catalog, equal, need => requested = need);
        tests.Check("Early cleanup targets only the serial peak after releases", requested == Preflight.Reserve + unit);
        var mixedCosts = new SpacePlan();
        mixedCosts.Add(item, global, unit, 0);
        mixedCosts.Add(nationalClient, cn, unit, unit);
        tests.Check("An addition followed by a replacement keeps only the reclaim and still affects ordering",
            mixedCosts.Reclaims.Count == 1 && mixedCosts.UniformCost == null && mixedCosts.Added == 2 * unit
            && clients.Schedule(settings.Clients, catalog, mixedCosts)[0].Item3);
        var varied = new SpacePlan { JournalPeak = overhead };
        varied.Add(nationalClient, cn, unit, 2 * unit);
        varied.Add(item, global, 2 * unit, 6 * unit);
        var tight = clients.Schedule(settings.Clients, catalog, varied);
        tests.Check("Reserve journal space before picking the larger reclaim", tight[0].Item2.First() == cn);
        foreach (int budget in new[] { 4, 64 })
        {
            context.AvailableSpace = () => Preflight.Reserve + (budget << 20);
            var growing = new SpacePlan();
            growing.Add(nationalClient, cn, 2 << 20, 0);
            growing.Add(item, global, 4 << 20, 3 << 20);
            growing.Add(settings.Clients.Single(x => x.Id == "bili"), login, 2 << 20, 2 << 20);
            var batches = clients.Schedule(settings.Clients, catalog, growing);
            tests.Check($"Growing replacements release larger old files before fresh installs within a {budget} MiB budget",
                batches.SelectMany(b => b.Item2).SequenceEqual([global, login, cn])
                && log[^1].Contains($"额外占用峰值 {4:F1} MiB"));
        }
        var staged = new ManifestCatalog(settings, metadata.ToDictionary(p => p.Key,
            p => p.Value with { CachedManifests = [new string('x', 1 << 20)] }));
        context.AvailableSpace = () => Preflight.Reserve;
        clients.Schedule(settings.Clients, staged, new());
        tests.Check("New regional manifests accumulate after rebuilding and can use the reserve",
            log[^1].Contains($"额外占用峰值 {3:F1} MiB") && !log[^1].Contains("还差"));
        tests.Check("Planned downloads select official server chunk IDs and preserve target names",
            sources.Demand.ContainsKey(global.Chunks.Single().Key) && sources.Find(item, global, default).Download is { } download
            && download.Name == global.Name && download.Chunks.Single().Id == "cn-chunk");
        var part = FixtureBytes.Seeded(10, 1 << 20);
        var pending = TestFixtures.ChunkedEntry("pending.blk", [part, part], "block");
        var pendingPath = Path.Combine(item.Directory, pending.Name);
        using (var session = resources.Rebuilds.Open(pending, pendingPath))
        {
            await session.Write(0, part, default);
            session.Checkpoint();
            long reserved = clients.Budget(pending, pending.Size);
            var active = new ClientPreparation.PendingWrite(pending, pendingPath, reserved, resources.Rebuilds.ValidatedChunks(pending, pendingPath));
            int passes = 0;
            IEnumerable<ClientPreparation.PendingWrite> Pending(bool firstOnly = false)
            {
                passes++;
                yield return active;
                if (firstOnly) throw new Exception("An unnecessary pending file was probed");
            }
            bool Fits(long bytes) => clients.Fits(clients.Budget(cn, bytes), reserved, Pending());
            context.AvailableSpace = () => long.MaxValue;
            tests.Check("Unpressured admission uses the running budget without scanning queued files",
                Fits(unit) && passes == 0);
            context.AvailableSpace = () => Preflight.Reserve + clients.Budget(cn, unit);
            tests.Check("One outstanding allocation can stop further disk probes",
                !clients.Fits(clients.Budget(cn, unit), 2 * reserved, Pending(firstOnly: true)));
            long left = Math.Max(0, pending.Size - Native.Stat(session.DataPath).Allocation);
            long compaction = overhead + ResumeJournal.PeakAllocation(pending.Chunks.Count, unit);
            long exact = Preflight.Reserve + left + unit + compaction;
            context.AvailableSpace = () => exact + reserved;
            tests.Check("One partial can fund the remaining full budgets without probing them",
                clients.Fits(clients.Budget(cn, unit), 2 * reserved, Pending(firstOnly: true)));
            using (var probes = OperationMetrics.Start())
            {
                long limit = clients.Budget(cn, unit);
                context.AvailableSpace = () => Preflight.Reserve + limit + 2 * (exact - Preflight.Reserve - limit);
                resources.Rebuilds.AdditionalBytes(pending, pendingPath);
                long single = probes.NativeOpens;
                tests.Check("Two pending budgets share one cache ownership check per admission",
                    clients.Fits(limit, 2 * reserved, [active, active]) && probes.NativeOpens < 3 * single);
            }
            context.AvailableSpace = () => exact;
            tests.Check("Parallel admission counts only outstanding allocation and retains the reserve",
                left < pending.Size && Fits(unit) && !Fits(unit + 1));
            context.AvailableSpace = () => exact - 1;
            tests.Check("A partial cluster cannot fund another parallel file", !Fits(1));
            context.AvailableSpace = () => Preflight.Reserve + left + unit;
            tests.Check("Parallel files leave room for checkpoints under pressure", !Fits(unit));
            context.AvailableSpace = () => exact - 1;
            tests.Check("Parallel admission leaves room for both temporary journal snapshots",
                compaction == 2 * (Preflight.Allocated(65536 + 81, unit) + unit) && !Fits(unit));
            int samples = 0;
            context.AvailableSpace = () => ++samples == 1 ? exact : exact - 1;
            tests.Check("A falling space estimate rejects admission with just one final sample", !Fits(unit) && samples == 2);
            context.AvailableSpace = () => exact;
            tests.Check("An exact compaction budget allows parallel rebuilding", Fits(unit));
            context.AvailableSpace = () => Preflight.Reserve + left + unit + (1 << 20);
            tests.Check("Parallel admission recovers when more space becomes available", Fits(unit));
            bool Large() => clients.Fits(Preflight.Reserve, reserved, Pending());
            context.AvailableSpace = () => 2 * Preflight.Reserve + reserved;
            bool serialized = !Large();
            context.AvailableSpace = () => 3 * Preflight.Reserve + reserved;
            tests.Check("A large parallel writer waits for extra headroom and resumes when free space returns", serialized && Large());
            context.AvailableSpace = () => Preflight.Reserve + left + unit + (1 << 20);
            bool Third() => clients.Fits(clients.Budget(cn, unit), 2 * reserved, Pending(), active: 2);
            bool limited = !Third();
            long fourth = 3 * Preflight.Reserve + 3 * reserved + clients.Budget(cn, unit);
            bool Fourth() => clients.Fits(clients.Budget(cn, unit), 3 * reserved, Pending(), active: 3);
            context.AvailableSpace = () => fourth - 3 * reserved - 1;
            tests.Check("Falling headroom admits a third writer but holds the fourth", Third() && !Fourth());
            context.AvailableSpace = () => fourth;
            tests.Check("The fourth writer resumes as space returns", Fourth());
            context.AvailableSpace = () => long.MaxValue;
            tests.Check("A third writer is admitted again after disk pressure subsides", limited && Third());
        }
        var large = TestFixtures.ChunkedEntry("many.bin", Enumerable.Repeat(new byte[] { 1 }, 8192).ToArray());
        var largeTarget = Path.Combine(item.Directory, large.Name);
        using (var session = resources.Rebuilds.Open(large, largeTarget))
        {
            await session.Write(0, new byte[] { 1 }, default);
            session.Checkpoint();
            string journal = Path.ChangeExtension(session.DataPath, ".journal");
            long allocated = Native.Stat(journal).Allocation;
            var (left, credit) = resources.Rebuilds.AdditionalBytes(large, largeTarget);
            long peak = ResumeJournal.PeakAllocation(large.Chunks.Count, unit);
            long reserved = clients.Budget(large, large.Size);
            var ordered = resources.Rebuilds.ValidatedChunks(large, largeTarget);
            bool Fits() => clients.Fits(clients.Budget(cn, unit), reserved, [new(large, largeTarget, reserved, ordered)]);
            long exact = Preflight.Reserve + unit + overhead + Preflight.Allocated(left, unit) + peak - allocated;
            context.AvailableSpace = () => exact;
            tests.Check("A bound journal counts its existing clusters once and keeps the full snapshot reserve",
                allocated > 0 && credit == allocated && Fits()
                && ResumeJournal.PeakAllocation(large.Chunks.Count, unit, long.MaxValue) == Preflight.Allocated(1104, unit));
            context.AvailableSpace = () => exact - 1;
            tests.Check("Even a one-byte journal shortfall prevents parallel admission", !Fits());
            Native.Link(journal, journal + ".link");
            tests.Check("Linked journals never receive space credit", resources.Rebuilds.AdditionalBytes(large, largeTarget).Journal == 0);
            File.Delete(journal + ".link");
            File.WriteAllBytes(journal, new byte[4096]);
            tests.Check("Damaged journals retain the full reserve", resources.Rebuilds.AdditionalBytes(large, largeTarget).Journal == 0);
        }
        var wanted = sources.Demand.Keys.ToHashSet();
        var primary = ResourcePreparation.Providers(metadata.Values, sources.Demand.Keys);
        var reads = new TaskReadPlan { Providers = primary, Alternatives = new(() =>
            ResourcePreparation.Providers(metadata.Values, primary.Keys, primary: primary)) };
        sources.Demand.Clear(); // All demand can be consumed before an alternate is requested.
        var smaller = global with { Download = global.Download with { Compression = 1 },
            Chunks = [global.Chunks[0] with { CompressedSize = 2 }] };
        tests.Check("A smaller overseas transfer cannot displace an available CN block",
            ResourcePreparation.Providers([metadata["cn"], new() { Entries = [smaller] }], wanted)[cn.Chunks[0].Key].File == cn);
        foreach (bool hasBackup in new[] { true, false })
        foreach (bool timeout in new[] { true, false })
        {
            var handler = new StreamHandler(n => n > 2 ? new MemoryStream(bytes) : timeout ? throw new TimeoutException()
                : throw new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable));
            using var network = new StreamingOfficial(settings.Game, handler) { RetryDelay = _ => TimeSpan.Zero };
            using var retry = new ChunkResolver(new(settings, _ => { }, default, network));
            var plan = new TaskReadPlan { Providers = primary, Alternatives = hasBackup ? reads.Alternatives : new(() => []) };
            var received = await retry.Buffered(cn, cn.Chunks[0], plan, null, default);
            tests.Check("Two transient failures switch only with a matching fallback: " + (timeout, hasBackup),
                received.Span.SequenceEqual(bytes) && handler.Calls == 3 && plan.IsFailed(cn.Download.UrlPrefix) == hasBackup);
        }
        foreach (bool recover in new[] { true, false })
        {
            var handler = new StreamHandler(n => new MemoryStream(n == 2 && recover ? bytes : [4, 5, 6]));
            using var network = new StreamingOfficial(settings.Game, handler);
            using var retry = new ChunkResolver(new(settings, _ => { }, default, network));
            Task<ReadOnlyMemory<byte>> Fetch() => retry.Buffered(cn, cn.Chunks[0], reads, null, default);
            bool result = recover ? (await Fetch()).Span.SequenceEqual(bytes) : await TestRun.FailsWithAsync<InvalidDataException>(Fetch);
            tests.Check("Corruption tries one matching peer without disabling the node: " + recover,
                result && handler.Calls == 2 && reads.FailedSources.IsEmpty);
        }
        using var fallback = new OfflinePrimary(settings.Game, bytes);
        using (var notFound = new OfflinePrimary(settings.Game, bytes, HttpStatusCode.NotFound))
        using (var alternate = new ChunkResolver(new(settings, _ => { }, default, notFound)))
        {
            var data = await alternate.Buffered(cn, cn.Chunks[0], reads, null, default);
            tests.Check("A missing block uses the alternate without blacklisting the primary node",
                data.Span.SequenceEqual(bytes) && notFound.Requests.Count == 2 && reads.FailedSources.IsEmpty);
        }
        using var resolver = new ChunkResolver(new(settings, _ => { }, default, fallback));
        resolver.Reuse.Plan(wanted.ToDictionary(key => key, _ => 1));
        var block = await resolver.Buffered(cn, cn.Chunks[0], reads, null, default);
        tests.Check("Network failure uses the matching block ID at another official source",
            block.Span.SequenceEqual(bytes) && fallback.Requests is [var first, var next]
            && first.EndsWith("/cn-chunk") && next.EndsWith("/global-chunk"));
        await resolver.Buffered(cn, cn.Chunks[0], reads, null, default);
        tests.Check("A failed node is bypassed for later requests without retaining single-use blocks",
            resolver.Reuse.Hot(cn.Chunks[0]) == null && fallback.Requests.Count == 3 && fallback.Requests[2].EndsWith("/global-chunk"));
        string node = cn.Download.UrlPrefix;
        long deadline = reads.FailedSources[node];
        fallback.AlternateOffline = true;
        tests.Check("An alternate outage cannot clear the primary cooldown or trigger another CN request",
            await TestRun.FailsWithAsync<HttpRequestException>(() => resolver.Buffered(cn, cn.Chunks[0], reads, null, default))
            && reads.FailedSources[node] == deadline && fallback.Requests.Count == 4 && fallback.Requests[^1].EndsWith("/global-chunk"));
        fallback.AlternateOffline = false;
        var child = new TaskReadPlan(reads);
        reads.FailedSources[node] = 0;
        tests.Check("Only one repair worker probes a failed node during its cooldown",
            child.TryProbe(node) != null && reads.TryProbe(node) == null);
        reads.FailedSources[node] = 0;
        fallback.Recovered = true;
        await resolver.Buffered(cn, cn.Chunks[0], reads, null, default);
        tests.Check("A real block restores the CN node without an extra request",
            !reads.IsFailed(node) && fallback.Requests.Count == 5 && fallback.Requests[^1].EndsWith("/cn-chunk"));
        var mismatch = TestFixtures.FileEntry(global.Name, [4, 5, 6], global.Download.UrlPrefix);
        tests.Check("Same source and different content cannot be used as fallback",
            ResourcePreparation.Providers([metadata["cn"], new() { Entries = [mismatch] }], wanted, primary: primary).Count == 0);
        var otherNode = mismatch with { Download = cn.Download };
        Manifest[] mixed = [new() { Entries = [cn, mismatch, global, otherNode] }];
        var both = ResourcePreparation.Providers(mixed, TestFixtures.ChunkKeys(mixed[0].Entries));
        var backups = ResourcePreparation.Providers(mixed, both.Keys, primary: both);
        tests.Check("Mixed primary nodes remain eligible as alternatives for each other's blocks",
            backups[cn.Chunks[0].Key].File == global && backups[mismatch.Chunks[0].Key].File == otherNode);
        using var corrupt = new OfflinePrimary(settings.Game, [4, 5, 6]);
        using var rejected = new ChunkResolver(new(settings, _ => { }, default, corrupt));
        tests.Check("An alternate source still has to pass block verification",
            await TestRun.FailsWithAsync<InvalidDataException>(() => rejected.Buffered(cn, cn.Chunks[0], reads, null, default)));
        string national = Paths.Safe(settings.ClientDirectory("cn"), cn.Name);
        var skipped = new Dictionary<(string, string), string?>();
        sources.Find(item, global, default, skipped, plannedFiles: [global.Key]);
        tests.Check("Already planned shared content skips both pool and peer probes",
            skipped.Count == 1 && skipped.ContainsKey((item.Directory, global.Name)));
        Write(national, bytes);
        tests.Check("A peer created after planning is reusable", sources.Find(item, global, default).Path == national);
        var peer = settings.Clients.Single(x => x.Id == "bili");
        var alias = global with { Name = global.Name.Replace("common.blk", "alternate.blk") };
        using (var metrics = OperationMetrics.Start())
        {
            var estimated = sources.Find(item, global, default, new());
            long opens = metrics.NativeOpens;
            var reused = sources.Find(peer, alias, default, new(), estimated.Path);
            tests.Check("An estimated link reuses a verified source but resolves its own target",
                reused.Link && reused.Path == national && reused.Target == Path.Combine(peer.Directory, alias.Name.Replace('/', '\\'))
                && metrics.NativeOpens - opens < opens);
        }
        Write(national, [4, 5, 6]);
        tests.Check("Sources are rechecked after edits", sources.Find(item, global, default).Path == null && sources.Find(peer, alias, default).Path == null);
        var misses = new Dictionary<(string, string), string?>();
        sources.Find(item, global, default, misses);
        tests.Check("A mismatched peer still has an existing target during space planning",
            sources.Find(settings.Clients.Single(x => x.Id == "cn"), cn, default, misses).Existing?.Id == Native.Stat(national).Id);
        Write(sdkFile, [6, 5, 4]);
        tests.Check("Changed SDK cache entries cannot be installed", TestRun.FailsWith<IOException>(() =>
            sources.Find(settings.Clients.Single(x => x.Id == "bili"), login, default)));
        string link = Path.Combine(item.Directory, "linked"), target = Path.Combine(item.Directory, "target");
        Directory.CreateDirectory(target);
        var linked = global with { Name = "linked/common.blk" };
        sources.Find(item, linked, default);
        TestDirectory.CreateJunction(link, target);
        try
        {
            tests.Check("A cached source plan still rejects a junction introduced between phases",
                TestRun.FailsWith<IOException>(() => sources.Find(item, linked, default)));
            tests.Check("A missing file below a redirected stage root is rejected",
                TestRun.FailsWith<IOException>(() => Paths.Safe(link, "missing/file.blk", out _)));
            tests.Check("A junction occupying the stage leaf is rejected",
                TestRun.FailsWith<IOException>(() => Paths.Safe(item.Directory, "linked", out _)));
        }
        finally { Directory.Delete(link); }
    }
}
