namespace HoYoShared.Core;

internal sealed class WorkspaceMaintenance(WorkspaceContext context, ResourcePreparation resources, SharedPool pool)
{
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    public void SaveInstalled(IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, Transaction? transaction)
    {
        foreach (var client in c.ClientsInOrder)
        {
            ct.ThrowIfCancellationRequested();
            if (transaction?.Proofs?.ContainsKey(client.Info.Id) == true) continue;
            progress.Report("保存已安装资源清单：" + client.Info.Name, true);
            Json.WriteIfChanged(c.Layout.Manifest(client.Info.Id), metadata[client.Info.Id], ct);
        }
        resources.Index.Prune(c.Clients.Select(client => client.Directory));
        progress.Report("保存已完成的校验记录…", true);
        hashes.Save();
    }
    public void Complete(ManifestCatalog catalog, Hashes hashes, UpdateResult result)
    {
        var metadata = catalog.Manifests;
        var maintenance = new MaintenanceScan(c, resources.Index, context.Journal, ct);
        if (!maintenance.CanSkip(metadata))
        {
            pool.Collect();
            CacheMaintenance.Run(c, metadata.Values.ToArray(), false, ct, message => { context.BeforeWrite(); progress.Report(message); });
            resources.Rebuilds.Clear(ct, message => progress.Report(message));
            hashes.Keep(CurrentHashFiles(metadata, catalog), maintenance.Observed);
            hashes.Save();
            maintenance.Save();
        }
        string versionLabel = result.Version == "mixed" ? string.Join("、", c.ClientsInOrder.Select(x => x.Info.Name + " " + metadata[x.Info.Id].Version)) : result.Version;
        context.Log($"{c.ScopeName}已就绪：{versionLabel}，共用 {result.SharedFiles} 项共享资源（{result.SharedBytes / 1073741824.0:F2} GiB）。");
    }
    public async Task<CheckResult> CheckAsync(bool full)
    {
        using var guard = WorkspaceLease.Acquire(c);
        c.EnsureCurrent();
        var pending = Transaction.Read(c.Layout);
        using (var patches = new SharedPatches(c)) patches.ValidateJournal(pending?.Id);
        OperationMetrics.Active.Value?.Next("check");
        var verification = new VerificationProgress(context.Log);
        using var hashes = new Hashes(c.DataDir, ct, verification.Read);
        var scan = new VerificationScan(hashes, resources.Scheduler, verification, resources.Index, context.Journal);
        List<ClientCheck> results = [];
        foreach (var client in c.ClientsCnFirst)
        {
            if (Manifest.ReadInstalled(c, client.Info.Id) is not { Files: var selected } meta)
            {
                results.Add(new(client.Info.Id, Paths.Version(client.Directory), null, null, []));
                continue;
            }
            var files = selected as IReadOnlyList<Entry> ?? selected.ToList();
            var checkedFiles = await scan.Run(client.Directory, files,
                (full ? "完整校验" : "本地检查") + client.Info.Name, full, false, ct);
            List<string> failed = files.Where((_, at) => !checkedFiles[at]).Select(entry => entry.Name).ToList();
            results.Add(new(client.Info.Id, Paths.Version(client.Directory),
                ManifestVersion: meta.Version, VerifiedFiles: files.Count - failed.Count, FailedFiles: failed));
        }
        hashes.Save();
        return new(results, pending != null);
    }
    public UsageResult Usage()
    {
        using var guard = WorkspaceLease.Acquire(c);
        c.EnsureCurrent();
        var seen = new HashSet<string>();
        long logical = 0, unique = 0, allocation = 0;
        int files = 0;
        progress.Report("正在统计游戏与共享资源的磁盘占用…", true);
        // Workspace validation excludes overlapping clients. Only the workspace can contain a client.
        var external = c.Clients.Select(x => x.Directory).Where(path => !Paths.Inside(path, c.Root));
        foreach (var root in external.Append(c.Root))
            foreach (var path in Paths.Files(root, ct, path => progress.Report($"统计目录：{path}")))
            {
                ct.ThrowIfCancellationRequested();
                var info = Native.Stat(path);
                logical += info.Length;
                files++;
                if (seen.Add(info.Id))
                {
                    unique += info.Length;
                    allocation += info.Allocation;
                }
                progress.Report($"统计磁盘占用：已扫描 {files} 个文件，去重占用 {allocation / 1073741824.0:F2} GiB");
            }
        progress.Report($"占用统计完成：{files} 个文件，去重占用 {allocation / 1073741824.0:F2} GiB。", true);
        return new(files, seen.Count, logical, unique, allocation);
    }
    public long ClearCache()
    {
        using var guard = WorkspaceLease.Acquire(c);
        c.EnsureCurrent();
        Library.ValidateOwnership(c);
        if (File.Exists(c.Layout.TransactionFile))
            throw new IOException("有未完成的更新，请先继续更新。");
        using (var patches = new SharedPatches(c)) patches.ValidateJournal(null);
        progress.Report("扫描并清理已识别的下载缓存…", true);
        var metadata = new Dictionary<string, Manifest>();
        foreach (var client in c.Clients)
            if (Manifest.ReadInstalled(c, client.Id) is { } manifest) metadata.Add(client.Id, manifest);
        bool complete = metadata.Count == c.Clients.Count;
        long size = CacheMaintenance.Run(c, complete ? metadata.Values : [], true, ct, message => progress.Report(message));
        size += resources.Rebuilds.Clear(ct, message => progress.Report(message));
        if (complete)
        {
            var database = new FileInfo(c.Layout.VerificationDatabase);
            long before = database.Exists ? database.Length : 0;
            using var hashes = new Hashes(c.DataDir, ct);
            hashes.Keep(CurrentHashFiles(metadata));
            hashes.Save();
            database.Refresh();
            size += Math.Max(0, before - (database.Exists ? database.Length : 0));
        }
        progress.Report($"下载缓存清理完成：{size / 1048576.0:F1} MiB。", true);
        return size;
    }
    IEnumerable<string> CurrentHashFiles(IReadOnlyDictionary<string, Manifest> metadata, ManifestCatalog? catalog = null)
    {
        foreach (var client in c.Clients)
        {
            if (!Paths.Equal(Paths.Canonical(client.Directory), client.Directory))
                throw new IOException("客户端目录发生变化：" + client.Directory);
            foreach (var file in catalog?.Files(client.Id) ?? metadata[client.Id].Files)
            {
                context.BeforeWrite();
                // Keep verifies the final path on the same handle that supplies the fingerprint.
                yield return Paths.ReadPath(client.Directory, file.Name);
            }
        }
        foreach (string file in Paths.Files(c.Layout.Objects, ct))
        {
            context.BeforeWrite();
            yield return file;
        }
        var sdkCache = new SdkPackageCache(context.Official, c.CacheDir, c.Game);
        foreach (var sdk in metadata.Values.SelectMany(x => x.Packages))
            foreach (var file in sdk.Files)
                yield return sdkCache.FilePath(sdk, file);
    }
}
