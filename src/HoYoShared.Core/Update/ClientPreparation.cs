namespace HoYoShared.Core;

internal sealed class SpacePlan
{
    public readonly Dictionary<(ClientPath Client, Entry File), (long Add, long Release)> Reclaims = [];
    public long SingleJournal, JournalPeak, Added, Released, MinimumWrite;
    public (long Add, long Release)? UniformCost;
    public static (int, long) Priority(long add, long release) => release > add ? (0, add) : (1, -release);
    public void Add(ClientPath client, Entry entry, long add, long release)
    {
        if (Added == 0 && Released == 0) UniformCost = (add, release);
        else if (UniformCost != (add, release)) UniformCost = null;
        if (release > 0) Reclaims.Add((client, entry), (add, release));
        Added = checked(Added + add);
        Released = checked(Released + release);
    }
}

internal sealed class ClientPreparation(WorkspaceContext context, ResourcePreparation resources, UpdateTransaction transaction)
{
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    long unit = 1;
    long Allocated(long bytes) => Preflight.Allocated(bytes, unit);
    long Checkpoint(Entry file, long allocated, bool bound = true) => ResumeJournal.PeakAllocation(file.Chunks.Count, unit, allocated, bound);
    static void WriteConfig(string root, ClientInfo client, Manifest latest)
    {
        string config = Paths.Safe(root, "config.ini");
        var expected = Native.TryStamp(config, confirmPath: true);
        Encoding? encoding = null;
        using var reader = new StringReader(expected == null ? "" : Paths.ConfigText(config, out encoding));
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { { "game_version", latest.Version }, { "downloading_mode", "" }, { "channel", client.Channel }, { "sub_channel", "0" }, { "cps", client.Cps } };
        if (latest.Sdk?.Version is { } sdkVersion)
            values["sdk_version"] = sdkVersion;
        foreach (var (id, plugin) in latest.Plugins)
            values[$"plugin_{id}_version"] = plugin.Version ?? "";
        values["game_biz"] = client.RecordBiz;
        var text = new List<string>();
        int? insertAt = null;
        bool general = false;
        while (reader.ReadLine() is { } raw)
        {
            string? key = Paths.ConfigKey(raw, ref general, out var current);
            if (general) insertAt ??= text.Count + 1;
            if (key != null && values.TryGetValue(key, out string? value))
            {
                if (value == null) continue;
                values[key] = null; // Already written. Drop later duplicates.
                if (client.Id == "bili" || !key.Equals("sub_channel", StringComparison.OrdinalIgnoreCase))
                    raw = key + "=" + value;
            }
            else if (string.Equals(key, "wpf_version", StringComparison.OrdinalIgnoreCase) &&
                !current.StartsWith(latest.Version + ".", StringComparison.Ordinal))
                continue;
            text.Add(raw);
        }
        if (insertAt == null) text.Add("[General]");
        text.InsertRange(insertAt ?? text.Count, values.Where(x => x.Value != null).Select(x => x.Key + "=" + x.Value));
        Native.WriteLines(config, text, encoding, expected);
    }

    public (PreparationSources Sources, SpacePlan Space) Plan(
        IReadOnlyList<ClientPath> clients, ManifestCatalog catalog, Hashes hashes)
    {
        var sources = new PreparationSources(c, catalog, hashes, context.SdkCache);
        unit = Native.AllocationUnit(c.CacheDir);
        long firstWrite = long.MaxValue, freshBytes = 0;
        var space = new SpacePlan();
        var journals = new long[resources.Scheduler.Policy.Files];
        RebuildStore.Estimate? estimate = null;
        var shared = new HashSet<AssetKey>();
        var links = new Dictionary<AssetKey, string>();
        var misses = new Dictionary<(string, string), string?>();
        progress.StartCount("空间估算", clients.Sum(x => catalog.Files(x.Id).Length), "项");
        try
        {
            foreach (var client in clients)
            {
                // Build drains its queue before changing clients.
                Array.Clear(journals);
                foreach (var (entry, target) in sources.Targets(client, misses, resources.Scheduler, ct))
                {
                    context.BeforeWrite();
                    if (misses.Count + links.Count >= 16_384) { misses.Clear(); links.Clear(); }
                    var source = sources.Find(client, entry, ct, misses, links.GetValueOrDefault(entry.Key), shared, target);
                    bool pending = !source.Ready;
                    if (pending) sources.Pending.Add(entry);
                    if (pending && (source.Link || !source.Shareable || shared.Add(entry.Key)))
                    {
                        if (source.Link) links[entry.Key] = source.Path!;
                        long add = source.Link ? 0 : entry.Size;
                        long release = source.Existing is { Links: 1 } old ? old.Allocation : 0;
                        if (source.Path == null)
                        {
                            var live = sources.Writable(client, source, false);
                            var ordered = sources.PlanChunks(client.Id, source, live, ct);
                            long allocated;
                            (add, allocated) = live != null ? (entry.Growth(live), 0)
                                : (estimate ??= resources.Rebuilds.AdditionalBytes)(source.Download, source.Target, ordered);
                            freshBytes -= allocated; // Publishing a partial also retires its journal.
                            // Existing targets drain the queue first. Only fresh files can overlap.
                            long journal = Checkpoint(source.Download, allocated, live == null);
                            space.SingleJournal = Math.Max(space.SingleJournal, journal);
                            if (source.Existing == null && journal > journals[0]) { journals[0] = journal; Array.Sort(journals); }
                            if (live != null) release = live.Length > entry.Size ? Math.Max(0, live.Allocation - entry.Size) : 0;
                        }
                        long cost = Allocated(add);
                        if (!source.Link)
                        {
                            firstWrite = source.Existing == null ? Math.Min(firstWrite, cost) : 0;
                            // Tiny files may reside in NTFS metadata. Count only full new allocations.
                            if (source.Existing == null && add == entry.Size && add >= unit)
                                freshBytes = checked(freshBytes + cost);
                        }
                        if (cost != 0 || release != 0) space.Add(client, entry, cost, release / unit * unit);
                    }
                    progress.Advance($"已核对：{entry.Name}");
                }
                space.JournalPeak = Math.Max(space.JournalPeak, Math.Max(space.SingleJournal, journals.Sum()));
            }
        }
        finally { progress.EndStage(); }
        if (space.Added > 0) space.MinimumWrite = Math.Max(firstWrite, freshBytes);
        if (OperationMetrics.Current is { } metrics) metrics.PlannedBytes = space.Added;
        return (sources, space);
    }

    public List<(ClientPath, IReadOnlyCollection<Entry>, bool)> Schedule(IReadOnlyList<ClientPath> clients, ManifestCatalog catalog,
        SpacePlan space, Func<long, long>? reclaimCache = null)
    {
        List<(ClientPath Client, IReadOnlyCollection<Entry> Files, bool Reclaim)> batches = [];
        long bytes = space.Added, released = space.Released;
        long free = context.FreeSpace();
        long net = bytes - released, peak = Math.Max(0, net);
        // Shrinking files can fund later work. For growing replacements, release larger old files first.
        // Equal costs cannot improve the peak. Preserve local read order and in-place repairs in that case.
        bool tight = Preflight.Required(bytes, space.JournalPeak) > free;
        bool reorder = released > 0 && (tight || space.UniformCost == null);
        if (reorder)
        {
            var candidates = StableOrder.By(space.Reclaims, p => SpacePlan.Priority(p.Value.Add, p.Value.Release), ct);
            long used = 0, budget = free - Preflight.Required(0, space.JournalPeak);
            var ready = new PriorityQueue<int, (long Cost, int Index)>();
            List<Entry>? group = null;
            int next = 0;
            while (next < candidates.Count || ready.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                // If none fit, the least expensive replacement sets the minimum shortfall.
                while (tight && next < candidates.Count)
                {
                    var (add, release) = candidates[next].Value;
                    if (release <= add || ready.Count > 0 && add > budget - used) break;
                    ready.Enqueue(next, (add - release, next));
                    next++;
                }
                var ((client, file), reclaim) = candidates[ready.Count > 0 ? ready.Dequeue() : next++];
                if (group == null || batches[^1].Client != client)
                    batches.Add((client, group = [], true));
                group.Add(file);
                // A replacement needs its new bytes before releasing the old name.
                peak = Math.Max(peak, used + reclaim.Add);
                used += reclaim.Add - reclaim.Release;
            }
        }
        // With equal replacement costs the peak is at the first or last publication.
        else if (space.UniformCost is { Release: > 0 } cost) peak = Math.Max(cost.Add, net + cost.Release);
        foreach (var client in clients)
        {
            var all = catalog.Files(client.Id);
            bool Remaining(Entry e) { ct.ThrowIfCancellationRequested(); return !space.Reclaims.ContainsKey((client, e)); }
            IReadOnlyCollection<Entry> files = reorder ? all.Where(Remaining).ToArray() : all;
            if (files.Count > 0) batches.Add((client, files, false));
        }
        ct.ThrowIfCancellationRequested();
        // Manifests replace one another after journals close and can use the reserve.
        long save = free - Preflight.ManifestPlanningThreshold <= net ? checked(net + catalog.PlanSaves(unit)) : 0;
        long serial = Math.Max(save, Preflight.SerialRequired(peak, space.SingleJournal));
        // Only reclaim enough for the scheduled serial peak. Parallel admission adapts to the rest.
        if (free < serial && reclaimCache != null)
        {
            free = reclaimCache(serial);
            if (space.MinimumWrite > 0 && released == 0 && waiting.Count == 0)
                Preflight.CheckSpace(free, space.MinimumWrite);
        }
        long parallel = checked(peak + space.JournalPeak);
        long needed = Math.Max(save, Preflight.Required(parallel));
        peak = Math.Max(save, parallel);
        string gap = serial > free ? $"，逐个写入预计还差 {Math.Ceiling((serial - free) / 1048576.0)} MiB"
            : needed > free ? "，逐个写入预计可完成" : tight ? "，回收后预计可完成" : "";
        progress.ReportNow($"空间估算完成：待新增 {bytes / 1048576.0:F1} MiB，预计可回收 {released / 1048576.0:F1} MiB，额外占用峰值 {peak / 1048576.0:F1} MiB（含续传日志及快照上限 {space.JournalPeak / 1024.0:F0} KiB），计入 {Preflight.Reserve >> 20} MiB 预留后并发预算 {needed / 1048576.0:F1} MiB，逐个写入预计需 {serial / 1048576.0:F1} MiB，可用 {free / 1048576.0:F1} MiB{gap}。");
        return batches;
    }

    internal long Budget(Entry file, long data, long allocated = 0) => checked(Allocated(data) + Checkpoint(file, allocated));
    internal readonly record struct PendingWrite(Entry File, string Target, long Budget, Chunk[] Ordered);
    internal bool Fits(long budget, long reserved, IEnumerable<PendingWrite> pending, int active = 1)
    {
        // Keep an extra reserve when overlapping large writes. Serial writes still use the normal minimum.
        long required = Preflight.Required(budget, (budget >= Preflight.Reserve ? active : active - 1) * Preflight.Reserve);
        long headroom = context.FreeSpace() - required;
        if (headroom < 0) return false;
        if (reserved <= headroom) return true;
        // Only probe active rebuilds under pressure. Allocated bytes already reduced free space.
        long outstanding = 0;
        var estimate = resources.Rebuilds.AdditionalBytes;
        foreach (var (file, target, budgeted, ordered) in pending)
        {
            ct.ThrowIfCancellationRequested();
            var (left, allocated) = estimate(file, target, ordered);
            outstanding = checked(outstanding + Budget(file, left, allocated));
            if (outstanding > headroom) return false;
            reserved -= budgeted;
            if (reserved == 0) break;
            if (reserved <= headroom - outstanding && reserved <= context.FreeSpace() - required - outstanding) return true;
        }
        return outstanding <= context.FreeSpace() - required;
    }

    public async Task Build(ClientPath client, IReadOnlyCollection<Entry> files, PreparationSources sources, TaskReadPlan? chunks, bool reclaim)
    {
        progress.StartPreparation(c.Game.Client(client.Id).Name + (reclaim ? "（优先释放空间）" : ""), files, ct);
        // Finish still confirms every target before committing the version.
        if (chunks == null) { progress.FinishCount("已校验：" + files.Last().Name); return; }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new Dictionary<Task, PendingWrite>();
        long reserved = 0;
        Entry? current = null;
        Task? tick = null;
        async Task WaitForWrites(Entry? next = null, long? budget = null)
        {
            while (pending.Count > 0)
            {
                bool slot = budget.HasValue && pending.Count < resources.Scheduler.Policy.Files && !pending.Keys.Any(t => t.IsCompleted);
                if (slot && Fits(budget.GetValueOrDefault(), reserved, pending.Values, pending.Count)) return;
                // Space may return while every admitted download is still running.
                var task = await Task.WhenAny(slot ? pending.Keys.Append(tick ??= Task.Delay(1000, cancel.Token)) : pending.Keys);
                if (task == tick) { tick = null; context.BeforeWrite(); continue; }
                pending.Remove(task, out var item);
                reserved -= item.Budget;
                current = item.File;
                await task;
                Completed(item.File, rebuilt: true);
                current = next;
            }
        }
        void Completed(Entry file, bool rebuilt)
        {
            if (rebuilt && waiting.Count > 0) Rebuilt(file);
            context.TransactionBoundary("file-verified");
            progress.Prepared(file);
        }
        try
        {
            var work = files.Where(entry =>
            {
                ct.ThrowIfCancellationRequested();
                if (sources.Pending.Contains(entry)) return true;
                context.BeforeWrite();
                progress.Prepared(entry);
                return false;
            });
            foreach (var entry in reclaim ? work : chunks.Order(work, ct))
            {
                current = entry;
                context.BeforeWrite();
                progress.Report($"正在准备：{entry.Name}");
                var source = sources.Find(client, entry, ct);
                if (source.Ready) { progress.Prepared(entry); continue; }
                bool parallel = source.Path == null && source.Existing == null;
                if (!parallel)
                {
                    if (pending.Count > 0) await WaitForWrites(entry);
                    // A linked target can be held under another name.
                    resources.ClearReaders(source.Existing is { Links: > 1 } ? null : source.Target);
                }
                if (source.Existing != null && Native.HasStreams(source.Target))
                    throw new IOException("文件含有附加数据流，已保留原文件：" + entry.Name);
                if (source.Path is { } path) PublishLocal(client, source, path, sources.Hashes);
                else
                {
                    var validated = sources.TakeSorted(source) ?? resources.Rebuilds.ValidatedChunks(source.Download, source.Target, ct);
                    var live = sources.Writable(client, source, false);
                    var (bytes, journal) = live != null ? (entry.Growth(live), 0L)
                        : resources.Rebuilds.AdditionalBytes(source.Download, source.Target, validated);
                    long data = Allocated(bytes), checkpoint = Checkpoint(source.Download, journal, live == null);
                    long budget = checked(data + checkpoint);
                    if (pending.Count > 0) await WaitForWrites(entry, budget);
                    // A parallel admission just checked this write plus all pending budgets.
                    if (pending.Count == 0) Preflight.CheckSpace(context.FreeSpace(), data, checkpoint);
                    if (!parallel) context.BeforeWrite();
                    if (live != null) live = sources.Writable(client, source, true)
                        ?? throw new IOException("共享文件已变化，请重新检查。");
                    var task = resources.Reconstruct(source.Download, source.Target, chunks, sources.Hashes,
                        parallel ? cancel.Token : ct, source.ConfirmTarget(live), live,
                        sources.TakeUnchanged(source.Target, live, validated.Length), validated, sources.Catalog);
                    if (parallel && !task.IsCompleted)
                    {
                        // A partial journal may grow or compact while the next file waits.
                        if (journal != 0) budget = Budget(source.Download, bytes);
                        pending.Add(task, new(source.Download, source.Target, budget, validated));
                        reserved = checked(reserved + budget);
                        continue;
                    }
                    await task;
                }
                if (!parallel && !sources.Hashes.Matches(source.Target, entry)) throw new IOException("更新文件校验失败：" + entry.Name);
                Completed(source.Download, source.Path == null);
            }
            await WaitForWrites();
        }
        catch (Exception error) when (current != null && error is not OperationCanceledException)
        {
            error.Data["ResourceFile"] = current.Name;
            throw;
        }
        finally
        {
            cancel.Cancel();
            await Task.WhenAll(pending.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            resources.ClearReaders();
            progress.EndStage();
        }
    }

    void PublishLocal(ClientPath client, PreparationSources.Source source, string path, Hashes hashes)
    {
        var entry = source.Download;
        if (!source.Link) Preflight.CheckSpace(context.FreeSpace(), Allocated(entry.Size));
        using var input = hashes.VerifyForPublish(path, entry, cancellation: ct)
            ?? throw new IOException("本地来源已变化：" + entry.Name);
        var expected = source.ConfirmTarget();
        if (source.Link) { input.Publish(source.Target, true, expected != null, expected); return; }

        // Detaching a private file from another client must release our read lock before replacement.
        if (Paths.Equal(path, source.Target)) input.Dispose();
        Native.Copy(path, source.Target, ct, (done, total) =>
        {
            context.BeforeWrite();
            progress.Bytes($"复制独立文件 {entry.Name}", done, total);
        }, null, client.Directory, expected != null, expected);
    }

    public void Finish(ClientPath client, PreparationSources sources, VerificationScan scanner)
    {
        var catalog = sources.Catalog;
        // A local copy or hard link can replace a planned rebuild.
        bool StillNeeded(Chunk chunk) { ct.ThrowIfCancellationRequested(); return waiting.ContainsKey(chunk.Key); }
        foreach (var old in catalog.Obsolete(client.Id))
            if (catalog.Assets.ContainsKey(old.Key) || waiting.Count != 0 && old.Chunks.Any(StillNeeded))
                RemoveObsolete(client, old, sources.Hashes);
        var info = c.Game.Client(client.Id);
        var files = catalog.Files(client.Id);
        bool incremental = c.Clients.Count > 1 && catalog.Installed(client.Id) != null;
        var tracking = scanner.TrackPrepared(client.Directory, incremental ? files : null, ct);
        foreach (var entry in files)
        {
            context.BeforeWrite();
            string path = Paths.ReadPath(client.Directory, entry.Name);
            // Only newly prepared files normally need a read guard to recheck their file USN.
            using var guard = sources.Pending.Contains(entry) ? sources.Hashes.OpenForVerification(path, entry, ct) : null;
            if ((guard?.LinkedStamp ?? Native.LinkedStamp(path)) is not { } file || file.Links != 1 && !c.Game.CanShare(entry)
                || !(guard?.KnownMatch(confirmPath: false) ?? sources.Hashes.Matches(path, entry, false, ct, file.Stamp)))
                throw new IOException("更新文件已变化，请重新检查：" + entry.Name);
            tracking?.Verified(entry, file.Stamp.Id);
        }
        tracking?.Save(ct, linksOnly: true);
        transaction.Confirm();
        progress.ReportNow("写入客户端版本配置：" + info.Name);
        c.Game.WriteAudioRecord(client.Directory, info, files, c.Config.Languages);
        WriteConfig(client.Directory, info, catalog[client.Id]);
    }

    readonly Dictionary<ChunkKey, (int Left, List<Action> Release)> waiting = [];
    readonly HashSet<AssetKey> published = [];
    public void PlanCleanup(IReadOnlyList<ClientPath> clients, PreparationSources sources)
    {
        foreach (var client in clients)
        {
            using var guard = transaction.Hold(client);
            foreach (var old in sources.Catalog.Obsolete(client.Id))
            {
                ct.ThrowIfCancellationRequested();
                if (sources.Catalog.Assets.ContainsKey(old.Key)) continue;
                int left = 0;
                Action? release = null;
                foreach (var chunk in old.Chunks)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!sources.Demand.TryGetValue(chunk.Key, out int count)) continue;
                    release ??= () =>
                    {
                        if (--left != 0) return;
                        using var held = transaction.Hold(client);
                        RemoveObsolete(client, old, sources.Hashes);
                    };
                    if (!waiting.TryGetValue(chunk.Key, out var slot)) waiting[chunk.Key] = slot = (count, []);
                    // Each file registers once per key, even for non-adjacent repeats.
                    if (ReferenceEquals(slot.Release.LastOrDefault(), release)) continue;
                    slot.Release.Add(release);
                    left++;
                }
                if (left == 0) RemoveObsolete(client, old, sources.Hashes);
            }
        }
    }

    // Count consumers at publication, not when a worker has only read a block.
    void Rebuilt(Entry file)
    {
        bool first = true;
        foreach (var chunk in file.Chunks)
        {
            ct.ThrowIfCancellationRequested();
            if (!waiting.TryGetValue(chunk.Key, out var slot)) continue;
            if (first && c.Game.CanShare(file) && !published.Add(file.Key)) return;
            first = false;
            if (--slot.Left > 0) { waiting[chunk.Key] = slot; continue; }
            waiting.Remove(chunk.Key);
            foreach (var release in slot.Release) release();
        }
    }

    void RemoveObsolete(ClientPath client, Entry entry, Hashes hashes)
    {
        context.BeforeWrite();
        string path = Paths.Safe(client.Directory, entry.Name);
        resources.ClearReaders(path);
        using var verified = hashes.VerifyForPublish(path, entry, force: true, cancellation: ct);
        if (verified != null && !Native.HasStreams(path)) Native.DeleteName(path, verified.Identity);
    }
}
