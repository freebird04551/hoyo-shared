namespace HoYoShared.Core;

internal readonly record struct SharedSummary(int Files, long Bytes, long SavedBytes);

internal sealed class SharedPool(WorkspaceContext context)
{
    Settings c => context.Settings;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    void BeforeWrite(bool force = false) => context.BeforeWrite(force);
    void Log(string message) => context.Log(message);
    public void Ensure()
    {
        string marker = Paths.Safe(c.SharedDir, WorkspaceLayout.PoolMarker);
        if (File.Exists(marker))
        {
            if (Json.Read<PoolMarker>(marker) is not { Tool: "HoYoSharedPool", Schema: 1 } owned || owned.GameId != c.GameId)
                throw new IOException("共享资源目录与当前游戏不匹配，请确认资源目录是否正确。");
        }
        else
        {
            if (Directory.Exists(c.SharedDir) && Directory.EnumerateFileSystemEntries(c.SharedDir).Any())
                throw new IOException("共享资源目录包含无法识别的文件，已停止操作以保护现有文件。");
            Json.Write(marker, new PoolMarker("HoYoSharedPool", 1, c.GameId));
        }
    }
    public string ObjectPath(Entry e) => Paths.Safe(c.SharedDir, "objects/" + e.Md5[..2] + "/" + e.Md5 + ".asset");
    public string Publish(string source, Entry e, Hashes hashes)
    {
        BeforeWrite();
        string obj = ObjectPath(e);
        if (!hashes.Matches(obj, e))
        {
            hashes.PublishVerified(source, obj, e, true);
        }
        return obj;
    }
    public SharedSummary Share(IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes)
    {
        BeforeWrite(true);
        Log($"整理{c.ScopeName}共享资源关系…");
        var groups = c.ClientsInOrder.SelectMany(client => metadata[client.Info.Id].Files.Where(c.Game.CanShare).Select(entry => (Client: client, Entry: entry)))
            .GroupBy(x => (x.Entry.Md5, x.Entry.Size)).Where(g => g.Select(x => x.Client.Info.Id).Distinct().Count() > 1).ToArray();
        int shared = 0;
        long bytes = 0, savedBytes = 0;
        progress.StartCount("整理共享资源", groups.Length, "组");
        try
        {
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                var entries = group.ToList();
                var first = entries[0];
                progress.Report($"已共享 {bytes / 1073741824.0:F2} GiB · {first.Entry.Name}");
                BeforeWrite();
                var paths = entries.Select(entry => Paths.Safe(entry.Client.Directory, entry.Entry.Name)).ToArray();
                if (!hashes.AlreadyShared(ObjectPath(first.Entry), paths, first.Entry))
                {
                    for (int at = 0; at < entries.Count; at++)
                        if (!hashes.Matches(paths[at], entries[at].Entry))
                            throw new IOException("共享文件校验失败。");
                    string obj = Publish(paths[0], first.Entry, hashes);
                    for (int at = 0; at < entries.Count; at++)
                    {
                        BeforeWrite();
                        hashes.PublishVerified(obj, paths[at], entries[at].Entry, true);
                    }
                }
                shared++;
                bytes += first.Entry.Size;
                savedBytes += (entries.Count - 1) * first.Entry.Size;
                progress.Advance($"已共享 {bytes / 1073741824.0:F2} GiB · {first.Entry.Name}");
            }
        }
        finally { progress.EndStage(); }
        return new(shared, bytes, savedBytes);
    }
    public void Collect()
    {
        string root = Path.Combine(c.SharedDir, "objects");
        if (!Directory.Exists(root))
            return;
        progress.Report("检查可清理的共享资源…", true);
        int processed = 0, removed = 0;
        foreach (var file in Paths.Files(root, ct, path => progress.Report($"检查共享资源：{path}")))
        {
            BeforeWrite();
            string md5 = Path.GetFileNameWithoutExtension(file);
            if (Path.GetExtension(file) == ".asset" && Hashes.IsDigest(md5) && Path.GetFileName(Path.GetDirectoryName(file)) == md5[..2] && Native.Stat(file).Links == 1)
            {
                Native.DeleteName(file);
                removed++;
            }
            processed++;
            progress.Report($"检查共享资源：已扫描 {processed} 项，回收 {removed} 个");
        }
        progress.Report($"共享资源检查完成：扫描 {processed} 项，回收 {removed} 个。", true);
    }
}
