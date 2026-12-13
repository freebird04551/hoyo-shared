using System.Text.Json;

namespace HoYoShared.Core;

internal sealed class WorkspaceMaintenance(WorkspaceContext context, ResourcePreparation resources, SharedPool pool, UpdateTransaction transactions)
{
    IoScheduler io => resources.Scheduler;
    ResourceIndex Index => resources.Index;
    RebuildStore Rebuilds => resources.Rebuilds;
    Official official => context.Official;
    IChangeJournal Journal => context.Journal;
    Settings c => context.Settings;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    WorkspaceLayout layout => context.Layout;
    void BeforeWrite(bool force = false) => context.BeforeWrite(force);
    void Log(string message) => context.Log(message);
    public void Complete(IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, Transaction? tx, string version, SharedSummary summary)
    {
        int shared = summary.Files;
        long bytes = summary.Bytes, savedBytes = summary.SavedBytes;
        var cachedManifests = metadata.Values.SelectMany(x => x.CachedManifests).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var client in c.ClientsInOrder)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report("保存已安装资源清单：" + client.Info.Name, true);
            Json.WriteIfChanged(layout.Manifest(client.Info.Id), metadata[client.Info.Id] with { CachedManifests = cachedManifests }, ct);
        }
        Index.Prune(c.Clients.Select(client => client.Directory).ToArray());
        progress.Report("保存已完成的校验记录…", true);
        hashes.Save();
        if (tx != null)
        {
            transactions.Complete(tx);
        }
        var maintenance = new MaintenanceScan(c, Index, Journal, ct);
        if (!maintenance.CanSkip(metadata))
        {
            pool.Collect();
            CacheMaintenance.Run(c, metadata.Values.ToArray(), false, ct, message => { BeforeWrite(); progress.Report(message); });
            Rebuilds.Clear(ct, message => progress.Report(message));
            hashes.Keep(CurrentHashFiles(metadata), maintenance.Observed);
            hashes.Save();
            maintenance.Save();
        }
        Json.Write(layout.StateFile, new { game_id = c.GameId, ready = true, version, shared_files = shared, shared_bytes = bytes, saved_bytes = savedBytes, clients = c.ClientsInOrder.Select(x => new { region = x.Info.Id, version = metadata[x.Info.Id].Version, sdk_version = metadata[x.Info.Id].Sdk?.Version }), checked_at = DateTimeOffset.Now });
        string versionLabel = version == "mixed" ? string.Join("、", c.ClientsInOrder.Select(x => x.Info.Name + " " + metadata[x.Info.Id].Version)) : version;
        Log($"{c.ScopeName}已就绪：{versionLabel}，共用 {shared} 项共享资源（{bytes / 1073741824.0:F2} GiB）。");
    }
    public object Check(bool full = false)
    {
        using var guard = WorkspaceLease.Acquire(c);
        Settings.EnsureCurrent(c);
        var verification = new VerificationProgress(Log);
        using var hashes = new Hashes(c.DataDir, ct, verification.Read);
        List<object> results = [];
        foreach (var client in c.ClientsInOrder.OrderBy(x => x.Info.Id == "cn" ? 0 : 1))
        {
            var meta = Json.Read<Manifest>(layout.Manifest(client.Info.Id));
            if (meta == null)
            {
                results.Add(new
                {
                    region = client.Info.Id,
                    version = Paths.Version(client.Directory),
                    status = "请先运行检查更新，建立文件检查记录"
                });
                continue;
            }
            var files = meta.Files.ToList();
            var checkedFiles = new VerificationScan(hashes, io, verification, Index).Run(client.Directory, files,
                (full ? "完整校验" : "本地检查") + client.Info.Name, full, false, ct).GetAwaiter().GetResult();
            int ok = checkedFiles.Count(value => value);
            List<string> failed = files.Where((_, at) => !checkedFiles[at]).Select(entry => entry.Name).ToList();
            results.Add(new
            {
                region = client.Info.Id,
                version = Paths.Version(client.Directory),
                manifest_version = meta.Version,
                verified_files = ok,
                failed_files = failed
            });
        }
        hashes.Save();
        return new
        {
            clients = results,
            pending_transaction = File.Exists(layout.TransactionFile),
            state = Json.Read<JsonElement?>(layout.StateFile)
        };
    }
    public object Usage()
    {
        using var guard = WorkspaceLease.Acquire(c);
        Settings.EnsureCurrent(c);
        var seen = new HashSet<string>();
        long logical = 0, unique = 0, allocation = 0;
        int files = 0;
        progress.Report("正在统计游戏与共享资源的磁盘占用…", true);
        var roots = c.Clients.Select(x => x.Directory).Append(c.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var top = roots.Where(p => !roots.Any(q => !Paths.Equal(p, q) && Paths.Inside(p, q))).ToArray();
        foreach (var root in top)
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
        return new
        {
            files,
            unique_files = seen.Count,
            logical_bytes = logical,
            unique_bytes = unique,
            allocated_bytes = allocation,
            allocated_gib = allocation / 1073741824.0
        };
    }
    public long ClearCache()
    {
        using var guard = WorkspaceLease.Acquire(c);
        Settings.EnsureCurrent(c);
        Library.ValidateOwnership(c);
        if (File.Exists(layout.TransactionFile))
            throw new IOException("有未完成的更新，请先继续更新。");
        progress.Report("扫描并清理已识别的下载缓存…", true);
        var metadata = c.Clients.Select(x => (x.Id, Manifest: Json.Read<Manifest>(layout.Manifest(x.Id))))
            .Where(x => x.Manifest != null).ToDictionary(x => x.Id, x => x.Manifest!);
        bool complete = metadata.Count == c.Clients.Count;
        long size = CacheMaintenance.Run(c, complete ? metadata.Values.ToArray() : [], true, ct, message => progress.Report(message));
        size += Rebuilds.Clear(ct, message => progress.Report(message));
        if (complete)
        {
            string path = Path.Combine(c.DataDir, "verification.db");
            long before = File.Exists(path) ? new FileInfo(path).Length : 0;
            using var hashes = new Hashes(c.DataDir, ct);
            hashes.Keep(CurrentHashFiles(metadata));
            hashes.Save();
            size += Math.Max(0, before - (File.Exists(path) ? new FileInfo(path).Length : 0));
        }
        progress.Report($"下载缓存清理完成：{size / 1048576.0:F1} MiB。", true);
        return size;
    }
    IEnumerable<string> CurrentHashFiles(IReadOnlyDictionary<string, Manifest> metadata)
    {
        foreach (var client in c.Clients)
            foreach (var file in metadata[client.Id].Files)
            {
                BeforeWrite();
                yield return Paths.Safe(client.Directory, file.Name);
            }
        foreach (string file in Paths.Files(Path.Combine(c.SharedDir, "objects"), ct))
        {
            BeforeWrite();
            yield return file;
        }
        var sdkCache = new SdkPackageCache(official, c.CacheDir, c.Game);
        foreach (var sdk in metadata.Values.Select(x => x.Sdk).Where(x => x != null))
            foreach (var file in sdk!.Files)
                yield return sdkCache.FilePath(sdk, file);
    }
}
