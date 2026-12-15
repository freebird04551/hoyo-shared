namespace HoYoShared.Core;

internal sealed class SharedPool(WorkspaceContext context)
{
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    public void Ensure() => new PoolMarker("HoYoSharedPool", 1, c.GameId).Ensure(
        c.SharedDir, WorkspaceLayout.PoolMarker, create: true,
        "共享资源目录与当前游戏不匹配，请确认资源目录是否正确。",
        "共享资源目录包含无法识别的文件，已停止操作以保护现有文件。", durable: false);
    public string Publish(string source, Entry e, Hashes hashes)
    {
        context.BeforeWrite();
        string obj = c.Layout.ObjectPath(e.Md5);
        if (!hashes.Matches(obj, e))
            hashes.LinkVerified(source, obj, e);
        return obj;
    }
    public UpdateResult Share(ManifestCatalog catalog, Hashes hashes, string version)
    {
        context.BeforeWrite(true);
        context.Log($"整理{c.ScopeName}共享资源关系…");
        var groups = catalog.SharedGroups().ToArray();
        int shared = 0;
        long bytes = 0, savedBytes = 0;
        progress.StartCount("整理共享资源", groups.Length, "组");
        try
        {
            foreach (var batch in groups.Chunk(VerificationScan.BatchSize))
            {
                var guards = new Hashes.VerifiedFile?[batch.Length];
                var repairs = new List<int>();
                try
                {
                    for (int i = 0; i < batch.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        context.BeforeWrite();
                        var first = batch[i].First().Entry;
                        guards[i] = hashes.OpenForScan(c.SharedDir, WorkspaceLayout.ObjectName(first.Md5), first, ct).File;
                    }
                    hashes.PrepareKeys(guards.Select(g => g?.Key).OfType<string>());
                    for (int i = 0; i < batch.Length; i++)
                    {
                        var group = batch[i];
                        var guard = guards[i];
                        if (guard == null || !guard.Check() || !guard.HasLinks(group.Select(x =>
                            Paths.ReadPath(c.ClientDirectory(x.Client), x.Entry.Name)).ToArray()))
                            repairs.Add(i);
                    }
                }
                finally { foreach (var guard in guards) guard?.Dispose(); }

                // Re-resolve all write paths after releasing the read batch.
                foreach (int index in repairs) Repair(batch[index], hashes);
                foreach (var group in batch)
                {
                    shared++;
                    bytes += group.Key.Size;
                    savedBytes += (group.Count() - 1) * group.Key.Size;
                    progress.Advance($"已共享 {bytes / 1073741824.0:F2} GiB · {group.First().Entry.Name}");
                }
            }
        }
        finally { progress.EndStage(); }
        return new(version, shared, bytes, savedBytes);
    }
    void Repair(IEnumerable<(string Client, Entry Entry)> group, Hashes hashes)
    {
        var entries = group.Select(x => (Path: Paths.Safe(c.ClientDirectory(x.Client), x.Entry.Name), x.Entry)).ToArray();
        foreach (var item in entries)
            if (!hashes.Matches(item.Path, item.Entry)) throw new IOException("共享文件校验失败。");
        string obj = Publish(entries[0].Path, entries[0].Entry, hashes);
        foreach (var item in entries)
        {
            context.BeforeWrite();
            hashes.LinkVerified(obj, item.Path, item.Entry);
        }
    }
    public void Collect()
    {
        string root = context.Layout.Objects;
        if (!Directory.Exists(root))
            return;
        progress.Report("检查可清理的共享资源…", true);
        Ensure();
        int processed = 0, removed = 0;
        foreach (var file in Paths.Files(root, ct, path => progress.Report($"检查共享资源：{path}")))
        {
            context.BeforeWrite();
            string md5 = Path.GetFileNameWithoutExtension(file);
            if (Path.GetExtension(file) == ".asset" && Hashes.IsDigest(md5)
                && Paths.Equal(file, Path.Combine(c.SharedDir, WorkspaceLayout.ObjectName(md5)))
                && Native.TryStat(file) is { Links: 1 } info)
            {
                Native.DeleteName(file, info.Id);
                removed++;
            }
            processed++;
            progress.Report($"检查共享资源：已扫描 {processed} 项，回收 {removed} 个");
        }
        progress.Report($"共享资源检查完成：扫描 {processed} 项，回收 {removed} 个。", true);
    }
}
