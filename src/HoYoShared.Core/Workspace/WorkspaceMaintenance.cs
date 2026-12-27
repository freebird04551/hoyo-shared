namespace HoYoShared.Core;

public sealed partial class Engine
{
    async Task CompleteUpdate(ManifestCatalog catalog, Hashes hashes, UpdateResult result)
    {
        var metadata = catalog.Manifests;
        var saved = new Dictionary<string, string>();
        bool replaced = false;
        foreach (var client in catalog.SaveOrder)
        {
            ct.ThrowIfCancellationRequested();
            progress.ReportNow("保存已安装资源清单：" + client.Name);
            (saved[client.Id], bool changed) = await catalog.SaveAsync(client.Id, Context.FreeSpace);
            replaced |= changed;
        }
        Resources.Index.Prune(c.ClientDirectories);
        OperationMetrics.Current?.Next("cleanup");
        transaction.Complete();
        var maintenance = new MaintenanceScan(c, Resources.Index, Context.Journal, ct);
        bool cleanup = !maintenance.CanSkip(metadata, saved, transaction.Probes, replaced);
        if (cleanup)
        {
            CacheMaintenance.Run(c, metadata.Values, false, ct, Context.ReportCleanup);
            Resources.Rebuilds.Clear(ct, progress.Report);
            hashes.Keep(CurrentHashFiles(metadata.Values, id => catalog.Files(id).Select(e => e.Name)), maintenance.Observer, pool, maintenance.DirectoryObserver);
        }
        // Commit post-link fingerprints and stale-row removal together. Preparation has its own durable checkpoint.
        progress.ReportNow("保存已完成的校验记录…");
        hashes.SaveFinal();
        if (cleanup) maintenance.Save();
        string versionLabel = result.Version == "mixed" ? string.Join("、", c.ClientsInOrder.Select(x => x.Info.Name + " " + metadata[x.Info.Id].Version)) : result.Version;
        Context.Log($"{c.ScopeName}已就绪：{versionLabel}，共用 {result.SharedFiles} 项共享资源（{result.SharedBytes / 1073741824.0:F2} GiB）。");
    }
    public async Task<CheckResult> CheckAsync(bool full = false)
    {
        using var guard = WorkspaceLease.Acquire(c);
        c.EnsureCurrent();
        bool pending = Transaction.Read(c.Layout) != null;
        OperationMetrics.Current?.Next("check");
        using var hashes = StartVerification(out var scan);
        List<ClientCheck> results = [];
        foreach (var (client, directory) in c.ClientsCnFirst)
        {
            var installed = Manifest.ReadInstalled(c, client.Id, ct);
            List<string> failed = [];
            if (installed is { Files: var files })
            {
                var checkedFiles = await scan.Run(directory, files, (full ? "完整校验" : "本地检查") + client.Name,
                    full, false, ct, reuseFullReads: full && results.Count > 0);
                for (int i = 0; i < files.Count; i++)
                    if (!checkedFiles[i]) failed.Add(files[i].Name);
            }
            results.Add(new(client.Id, Paths.Version(directory), installed?.Data.Version, installed?.Files.Count - failed.Count, failed));
        }
        return new(results, pending);
    }
    public UsageResult Usage()
    {
        using var guard = WorkspaceLease.Acquire(c);
        c.EnsureCurrent();
        var seen = new HashSet<Native.Identity>();
        long logical = 0, unique = 0, allocation = 0;
        int files = 0, uniqueFiles = 0;
        progress.ReportNow("正在统计游戏与共享资源的磁盘占用…");
        var batch = new (string Path, long Length, long? Allocation)[256];
        int count = 0;
        void Inspect(int i) => (batch[i].Length, batch[i].Allocation) = Native.Usage(batch[i].Path, seen);
        void Flush()
        {
            if (count == 0) return;
            Resources.Scheduler.Inspect(batch[0].Path, count, ct, Inspect, ssdOnly: true);
            foreach (var (_, length, allocated) in batch.AsSpan(0, count))
            {
                logical += length;
                if (allocated is long bytes) { uniqueFiles++; unique += length; allocation += bytes; }
            }
            files += count;
            count = 0;
            progress.Report($"统计磁盘占用：已扫描 {files} 个文件，去重占用 {allocation / 1073741824.0:F2} GiB");
        }
        // Workspace validation excludes overlapping clients. Only the workspace can contain a client.
        foreach (var root in c.ClientDirectories.Where(path => !Paths.Inside(path, c.Root)).Append(c.Root))
            foreach (var (path, directory, _) in Paths.Walk(root, ct, identify: false))
            {
                if (directory) { progress.Report($"统计目录：{path}"); continue; }
                batch[count++].Path = path;
                if (count == batch.Length) Flush();
            }
        Flush();
        progress.ReportNow($"占用统计完成：{files} 个文件，去重占用 {allocation / 1073741824.0:F2} GiB。");
        return new(files, uniqueFiles, logical, unique, allocation);
    }
    public ClearCacheResult ClearCache()
    {
        using var guard = WorkspaceLease.Acquire(c);
        Library.EnsureCurrentOwner(c);
        progress.ReportNow("扫描并清理已识别的下载缓存…");
        bool removed = false;
        void MarkRemoved() => removed = true;
        long ClearBlocks(IEnumerable<Manifest> manifests) => CacheMaintenance.Run(c, manifests, true, ct, progress.Report, onRemoved: MarkRemoved);
        if (Transaction.Read(c.Layout) != null)
        {
            progress.ReportNow("更新未完成，仅清理下载块，保留续传进度。");
            return new(ClearBlocks([])) { RemovedItems = removed };
        }
        // Validate each client fully, but release its chunk lists before loading the next one.
        var installed = new Dictionary<string, string[]>();
        List<Manifest> metadata = [];
        foreach (var client in c.Clients)
            if (Manifest.ReadInstalled(c, client.Id, ct) is { Data: var data, Files: var files })
            {
                installed.Add(client.Id, files.Select(e => e.Name).ToArray());
                metadata.Add(new() { Sdk = data.Sdk, CachedManifests = data.CachedManifests });
            }
        bool complete = installed.Count == c.Clients.Count;
        long size = SdkPackageCache.ClearInterrupted(c, ct, progress.Report, MarkRemoved);
        size += ClearBlocks(complete ? metadata : []);
        size += Resources.Rebuilds.Clear(ct, progress.Report, MarkRemoved);
        if (complete)
        {
            long DatabaseBytes() => Native.TryStat(c.Layout.VerificationDatabase, confirmPath: true) is { Links: 1 } file ? file.Allocation : 0;
            long before = DatabaseBytes();
            using (var hashes = new Hashes(c.DataDir, ct))
                hashes.Keep(CurrentHashFiles(metadata, id => installed[id]).Concat(Paths.Files(c.Layout.Objects, ct)));
            size += Math.Max(0, before - DatabaseBytes());
        }
        progress.ReportNow($"下载缓存清理完成：{size / 1048576.0:F1} MiB。");
        return new(size) { RemovedItems = removed };
    }
    IEnumerable<string> CurrentHashFiles(IEnumerable<Manifest> metadata, Func<string, IEnumerable<string>> files)
    {
        foreach (var client in c.Clients)
        {
            if (!Paths.IsCanonical(client.Directory))
                throw new IOException("客户端目录发生变化：" + client.Directory);
            foreach (var file in files(client.Id))
            {
                Context.BeforeWrite();
                // Keep verifies the final path on the same handle that supplies the fingerprint.
                yield return Paths.ReadPath(client.Directory, file);
            }
        }
        var retained = new HashSet<(string, string)>();
        foreach (var sdk in metadata.SelectMany(x => x.Packages))
            foreach (var file in sdk.Files)
                if (retained.Add((sdk.Md5, file.Name))) yield return Context.SdkCache.FilePath(sdk, file);
    }
}
