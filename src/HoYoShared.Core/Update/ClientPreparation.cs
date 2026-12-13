using System.Collections.Immutable;

namespace HoYoShared.Core;

internal sealed class ClientPreparation(WorkspaceContext context, ResourcePreparation resources, SharedPool pool)
{
    IoScheduler io => resources.Scheduler;
    RebuildStore Rebuilds => resources.Rebuilds;
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    WorkspaceLayout layout => context.Layout;
    void WriteConfig(string source, string stage, string region, string version, string? sdkVersion)
    {
        var text = File.Exists(Path.Combine(source, "config.ini")) ? File.ReadAllLines(Path.Combine(source, "config.ini")).ToList() : new List<string>();
        int begin = text.FindIndex(x => x.Trim().TrimStart('\uFEFF').Equals("[General]", StringComparison.OrdinalIgnoreCase));
        if (begin < 0)
        {
            text.Add("[General]");
            begin = text.Count - 1;
        }
        int end = text.FindIndex(begin + 1, x => x.TrimStart().StartsWith('['));
        if (end < 0)
            end = text.Count;
        var client = c.Game.Client(region);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "game_version", version }, { "downloading_mode", "" }, { "channel", client.Channel }, { "sub_channel", "0" }, { "cps", client.Cps } };
        if (sdkVersion != null)
            values["sdk_version"] = sdkVersion;
        values["game_biz"] = client.RecordBiz;
        for (int i = end - 1; i > begin; i--)
        {
            int eq = text[i].IndexOf('=');
            if (eq < 0)
                continue;
            string key = text[i][..eq].Trim();
            if (key == "wpf_version" && !text[i][(eq + 1)..].Trim().StartsWith(version + "."))
            {
                text.RemoveAt(i);
                end--;
                continue;
            }
            if (values.TryGetValue(key, out var v))
            {
                if (!key.Equals("sub_channel", StringComparison.OrdinalIgnoreCase) || region == "bili")
                    text[i] = key + "=" + v;
                values.Remove(key);
            }
        }
        text.InsertRange(end, values.Select(x => x.Key + "=" + x.Value));
        File.WriteAllLines(Path.Combine(stage, "config.ini"), text, new System.Text.UTF8Encoding(false));
    }
    IEnumerable<(string Path, string Name)> RuntimeFiles(string root, IReadOnlySet<string> tracked, Action<string>? visited = null)
    {
        OperationMetrics.Active.Value?.Runtime();
        foreach (string file in Paths.Files(root, ct, visited ?? (path => progress.Report($"扫描运行文件：{path}"))))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (tracked.Contains(name) || name.StartsWith("chunk/", StringComparison.OrdinalIgnoreCase) || name.StartsWith("staging/", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".hoyo-part"))
                continue;
            yield return (file, name);
        }
    }
    void Copy(string source, string target, string phase)
    {
        context.BeforeWrite();
        progress.Report(phase + "：" + Path.GetFileName(source), true);
        Native.Copy(source, target, ct, (done, total) => { context.BeforeWrite(); progress.Bytes($"{phase} {Path.GetFileName(source)}", done, total); });
    }
    public async Task Build(PlannedClient client, PreparationSources sources, Hashes hashes,
        Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Action<long> checkSpace)
    {
        var item = client.Item;
        var latest = client.Manifest;
        var files = TaskReadPlan.Order(client.Files.Select(file => file.Entry), index).ToList();
        var kept = files.Select(x => x.Name).Concat(client.Runtime.Select(x => x.Name))
            .Append("config.ini").Append(WorkspaceLayout.StageMarker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Paths.Files(item.Stage, ct).ToList())
        {
            context.BeforeWrite();
            if (!kept.Contains(Path.GetRelativePath(item.Stage, path).Replace('\\', '/')))
                Native.DeleteName(path);
        }
        progress.StartPreparation(c.Game.Client(item.Region).Name, files);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // File and block concurrency follow memory pressure; payloads have a separate byte budget.
        var pending = new List<Task<(Entry Entry, string Destination, bool Common)>>(2);
        async Task<(Entry, string, bool)> Rebuild(Entry entry, string destination, bool common)
        {
            await resources.Reconstruct(sources.DownloadEntry(item, entry), destination, index, providers, hashes, cancellation.Token, io.Prefetch);
            return (entry, destination, common);
        }
        void Complete(Entry entry, string destination, bool common)
        {
            context.BeforeWrite();
            if (!hashes.Matches(destination, entry))
                throw new IOException("暂存文件校验失败：" + entry.Name);
            if (common)
                hashes.PublishVerified(pool.Publish(destination, entry, hashes), destination, entry, true);
            progress.Prepared(entry);
        }
        async Task CompleteNext()
        {
            var task = await Task.WhenAny(pending);
            pending.Remove(task);
            var result = await task;
            Complete(result.Entry, result.Destination, result.Common);
        }
        try
        {
            foreach (var e in files)
            {
                while (pending.Any(task => task.IsCompleted))
                    await CompleteNext();
                context.BeforeWrite();
                progress.Report($"正在准备：{e.Name}");
                var found = sources.Find(item, e);
                string dest = found.Stage;
                string? source = found.Path;
                if (source != null && Paths.Equal(source, dest))
                {
                    progress.Prepared(e);
                    continue;
                }
                if (source != null)
                {
                    if (found.CanLink)
                        hashes.PublishVerified(source, dest, e, true);
                    else
                        Copy(source, dest, "复制独立文件");
                    // Publishing a verified pool link already checked the destination identity.
                    if (found.Pooled) progress.Prepared(e);
                    else Complete(e, dest, found.Common);
                }
                else
                {
                    if (File.Exists(dest))
                        Native.DeleteName(dest);
                    pending.Add(Rebuild(e, dest, found.Common));
                    if (pending.Count >= io.ParallelFiles)
                        await CompleteNext();
                }
            }
            while (pending.Count > 0)
                await CompleteNext();
        }
        finally
        {
            cancellation.Cancel();
            try
            { await Task.WhenAll(pending); }
            catch { /* Preserve the original failure. */ }
            resources.ClearLocalReaders();
            progress.EndStage();
        }
        CopyRuntime(client, sources.Catalog, checkSpace);
        progress.Report("写入客户端版本配置：" + c.Game.Client(item.Region).Name, true);
        WriteConfig(item.Root, item.Stage, item.Region, latest.Version, latest.Sdk?.Version);
        c.Game.WriteAudioRecord(item.Stage, c.Game.Client(item.Region), sources.Catalog.Files(item.Region), c.Config.Languages.ToArray());
    }
    void CopyRuntime(PlannedClient client, ManifestCatalog catalog, Action<long> checkSpace)
    {
        var item = client.Item;
        var current = RuntimeFiles(item.Root, catalog.Tracked(item.Region)).ToArray();
        long bytes = current.Sum(file => new FileInfo(file.Path).Length);
        if (bytes > client.RuntimeBytes) checkSpace(bytes);
        var live = current.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in client.Runtime)
        {
            if (live.Contains(old.Name)) continue;
            context.BeforeWrite();
            string stale = Paths.Safe(item.Stage, old.Name);
            if (File.Exists(stale)) Native.DeleteName(stale);
        }
        foreach (var file in current)
            Copy(file.Path, Paths.Safe(item.Stage, file.Name), "保留运行文件");
    }
    public UpdatePlan CreatePlan(Transaction transaction, PreparationSources sources, IReadOnlySet<string> patchPaths)
    {
        int runtimeCount = 0;
        progress.Report("空间估算：收集运行文件清单…", true);
        var planned = transaction.Items.Select(item =>
        {
            var latest = sources.Catalog[item.Region];
            var runtime = new List<(string Path, string Name)>();
            foreach (var file in RuntimeFiles(item.Root, sources.Catalog.Tracked(item.Region),
                path => progress.Report($"空间估算：已发现 {runtimeCount} 个运行文件 · {path}")))
            {
                runtime.Add(file);
                runtimeCount++;
            }
            return (Item: item, Manifest: latest, Files: sources.Catalog.Files(item.Region), Runtime: runtime);
        }).ToArray();
        var materialized = new HashSet<(string, long)>();
        PlannedFile Observe(SwitchItem item, Entry entry)
        {
            if (patchPaths.Count != 0 && patchPaths.Contains(Paths.Safe(item.Root, entry.Name)))
                return new(entry, FilePreparation.Patch, 0);
            var source = sources.Find(item, entry);
            var preparation = source.Path == null ? FilePreparation.Rebuild : FilePreparation.Reuse;
            bool staged = source.Path != null && Paths.Equal(source.Path, source.Stage);
            if (staged || source.Path != null && source.CanLink
                || source.Shareable && !materialized.Add((entry.Md5, entry.Size)))
                return new(entry, preparation, 0);
            long bytes = source.Path != null ? entry.Size
                : Rebuilds.AdditionalBytes(sources.DownloadEntry(item, entry), source.Stage);
            return new(entry, preparation, bytes);
        }
        var clients = ImmutableArray.CreateBuilder<PlannedClient>(planned.Length);
        progress.StartCount("空间估算", planned.Sum(plan => plan.Files.Length + plan.Runtime.Count), "项");
        try
        {
            foreach (var plan in planned)
            {
                var files = ImmutableArray.CreateBuilder<PlannedFile>(plan.Files.Length);
                foreach (var entry in plan.Files)
                {
                    context.BeforeWrite();
                    progress.Report($"核对更新文件：{entry.Name}");
                    files.Add(Observe(plan.Item, entry));
                    progress.Advance($"已核对：{entry.Name}");
                }
                var runtime = ImmutableArray.CreateBuilder<RuntimeFile>(plan.Runtime.Count);
                foreach (var file in plan.Runtime)
                {
                    context.BeforeWrite();
                    runtime.Add(new(file.Name, new FileInfo(file.Path).Length));
                    progress.Advance($"已核对运行文件：{file.Name}");
                }
                clients.Add(new(plan.Item, plan.Manifest, files.MoveToImmutable(), runtime.MoveToImmutable()));
            }
        }
        finally { progress.EndStage(); }
        var result = new UpdatePlan(clients.MoveToImmutable());
        progress.Report($"空间估算完成：临时文件需要 {result.RequiredBytes / 1073741824.0:F2} GiB，另预留 2 GiB。", true);
        return result;
    }
}
