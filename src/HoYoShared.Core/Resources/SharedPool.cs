namespace HoYoShared.Core;

internal sealed class SharedPool(WorkspaceContext context, IoScheduler? scheduler = null)
{
    public IoScheduler Scheduler { get; } = scheduler ?? new();
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    public void Ensure() => new PoolMarker("HoYoSharedPool", 1, c.GameId).Ensure(
        c.SharedDir, WorkspaceLayout.PoolMarker, create: true,
        "共享资源目录与当前游戏不匹配，请确认资源目录是否正确。",
        "共享资源目录包含无法识别的文件，已停止操作以保护现有文件。", durable: false);
    public UpdateResult Share(ManifestCatalog catalog, Hashes hashes, string version, VerificationScan? verified = null)
    {
        context.BeforeWrite(true);
        context.Log($"整理{c.ScopeName}共享资源关系…");
        var groups = catalog.TakeSharedGroups();
        progress.StartCount("整理共享资源", groups.Length, "组");
        try { return groups.Length == 0 ? new(version, 0, 0, 0) : ShareGroups(groups, hashes, version, verified); }
        finally { progress.EndStage(); }
    }
    UpdateResult ShareGroups(AssetGroup[] groups, Hashes hashes, string version, VerificationScan? verified)
    {
        // Close the journal interval after probing the pool. Only unchanged, verified client IDs can certify a link.
        var stamps = verified?.TracksAll(c.Clients.Count) == true ? new Native.Content?[groups.Length] : null;
        if (stamps != null) Scheduler.Inspect(c.SharedDir, groups.Length, ct, i =>
        {
            context.BeforeWrite();
            stamps[i] = Native.SharedStamp(c.Layout.ReadObject(groups[i].Key.Md5));
        });
        var stable = verified?.StableClients(ct);
        bool covered = stamps != null && stable?.Values.All(files => files != null) == true;
        bool Proven((ClientPath Client, Entry Entry) item, ReadOnlySpan<char> id) =>
            stable?.GetValueOrDefault(item.Client.Directory)?.GetValueOrDefault(item.Entry.Name) is { } file && id.SequenceEqual(file.Id);
        IEnumerable<string> Unconfirmed(AssetGroup group, string identity, (int Start, int End) missing = default)
        {
            for (int i = missing.Start; i < group.Count; i++)
                if (i < missing.End || !Proven(group[i], identity))
                    yield return Paths.ReadPath(group[i].Client.Directory, group[i].Entry.Name);
        }
        var guards = new Hashes.VerifiedFile?[VerificationScan.BatchSize];
        var confirmed = new bool[guards.Length];
        int start = 0;
        bool? ConfirmLinks(int index)
        {
            var group = groups[index];
            if (stamps?[index] is not { } stamp || stamp.Length != group.Key.Size) return null;
            Span<char> id = stackalloc char[64];
            id.TryWrite($"{stamp.Identity.Volume}:{stamp.Identity.Number}", out int length);
            // The first mismatch tells us which prefix still needs a physical link check.
            bool firstKnown = Proven(group[0], id[..length]);
            for (int i = 1; i < group.Count; i++)
                if (Proven(group[i], id[..length]) != firstKnown)
                    return hashes.LinksMatch(Unconfirmed(group, stamp.Id, firstKnown ? (i, i + 1) : (0, i)), stamp, ct);
            if (!firstKnown) return null;
            if (OperationMetrics.Current is { } metrics) Interlocked.Increment(ref metrics.ProvenGroups);
            return true;
        }
        Action<int> inspect = i =>
        {
            context.BeforeWrite();
            if (ConfirmLinks(start + i) is bool linked) { confirmed[i] = linked; return; }
            var entry = groups[start + i][0].Entry;
            guards[i] = hashes.OpenForVerification(c.Layout.ReadObject(entry.Md5), entry, ct);
        };
        long bytes = 0, savedBytes = 0;
        for (; start < groups.Length; start += guards.Length)
        {
            var batch = groups.AsSpan(start, Math.Min(guards.Length, groups.Length - start));
            Array.Clear(guards);
            Array.Clear(confirmed);
            try
            {
                // Covered batches already ran their pool probes in parallel.
                Scheduler.Inspect(c.SharedDir, batch.Length, ct, inspect, serial: covered);
                if (Array.Exists(guards, static guard => guard != null))
                {
                    hashes.PrepareKeys(guards, batch.Length, static g => g?.Key);
                    Scheduler.Inspect(c.SharedDir, batch.Length, ct, i =>
                    {
                        if (guards[i] is { } guard)
                            confirmed[i] = guard.Check(links: Unconfirmed(groups[start + i], guard.Identity));
                    });
                }
            }
            finally { foreach (var guard in guards) guard?.Dispose(); }

            // Re-resolve all write paths after releasing the read batch.
            for (int i = 0; i < batch.Length; i++)
            {
                var group = batch[i];
                if (!confirmed[i]) Repair(group, hashes, verified);
                bytes += group.Key.Size;
                savedBytes += (group.Count - 1) * group.Key.Size;
                if (!covered) progress.Advance($"已共享 {bytes / 1073741824.0:F2} GiB · {group[0].Entry.Name}");
            }
            if (covered) progress.Advance($"已共享 {bytes / 1073741824.0:F2} GiB · {batch[^1][0].Entry.Name}", items: batch.Length);
            batch.Clear();
        }
        return new(version, groups.Length, bytes, savedBytes);
    }
    void Repair(AssetGroup group, Hashes hashes, VerificationScan? verified)
    {
        var paths = new string[group.Count];
        var stamps = new Native.FileStamp[group.Count];
        Hashes.VerifiedFile OpenClient(int index)
        {
            var (client, entry) = group[index];
            var file = hashes.OpenForVerification(Paths.ReadPath(client.Directory, entry.Name), entry, ct)
                ?? throw new IOException("共享文件已丢失：" + Path.Combine(client.Directory, entry.Name));
            (paths[index], stamps[index]) = (file.Path, file.Stamp);
            return file;
        }
        Hashes.VerifiedFile OpenSource(Entry head)
        {
            using var first = OpenClient(0);
            for (int i = 1; i < group.Count; i++)
            {
                using var file = OpenClient(i);
                if (file.Stamp.Identity != first.Stamp.Identity && !file.Check())
                    throw new IOException("共享文件校验失败。");
            }
            if (!first.Check()) throw new IOException("共享文件校验失败。");
            context.BeforeWrite();
            string obj = c.Layout.ObjectPath(head.Md5);
            if (hashes.VerifyForPublish(obj, head) is { } existing) return existing;
            first.Publish(obj, link: true);
            return hashes.VerifyForPublish(obj, head) ?? throw new IOException("共享来源校验失败。");
        }
        using var source = OpenSource(group[0].Entry);
        var id = source.Stamp.Identity;
        if (stamps.All(stamp => stamp.Identity == id) && source.HasLinks(paths)) return;
        for (int i = 0; i < group.Count; i++)
        {
            context.BeforeWrite();
            bool linked = stamps[i].Identity == id;
            if (linked && source.HasLinks([paths[i]])) continue;
            if (!linked && Native.HasStreams(paths[i]))
                throw new IOException("共享目标含有附加数据流，已保留原文件：" + paths[i]);
            source.Publish(paths[i], link: true, expectedTarget: stamps[i], reuseForLinks: true);
            verified?.Relinked(group[i].Client, group[i].Entry, source.Identity);
        }
    }
    public void Collect(IReadOnlySet<string>? keep = null, Action<string, Native.FileStamp>? retain = null, Action<string>? visited = null)
    {
        string root = c.Layout.Objects;
        if (!Directory.Exists(root))
            return;
        progress.ReportNow("检查可清理的共享资源…");
        Ensure();
        bool Candidate(string file)
        {
            if (!file.EndsWith(".asset", StringComparison.Ordinal)) return false;
            string md5 = Path.GetFileNameWithoutExtension(file);
            return Hashes.IsDigest(md5) && keep?.Contains(md5) != true
                && Paths.Equal(file, Path.Combine(c.SharedDir, WorkspaceLayout.ObjectName(md5)));
        }
        int processed = 0, removed = 0;
        visited?.Invoke(root);
        foreach (var (file, directory, _) in Paths.Walk(root, ct, identify: false))
        {
            progress.Report($"检查共享资源：{file}");
            if (directory) { visited?.Invoke(file); continue; }
            context.BeforeWrite();
            var info = retain != null || Candidate(file) ? Native.LinkedStamp(file) : null;
            if (info is { Links: 1 } orphan && (retain == null || Candidate(file)) && Native.TryDeletePrivate(file, orphan.Stamp) != null)
                removed++;
            else if (info is { } current) retain?.Invoke(file, current.Stamp);
            processed++;
            progress.Report($"检查共享资源：已扫描 {processed} 项，回收 {removed} 个");
        }
        progress.ReportNow($"共享资源检查完成：扫描 {processed} 项，回收 {removed} 个。");
    }
}
