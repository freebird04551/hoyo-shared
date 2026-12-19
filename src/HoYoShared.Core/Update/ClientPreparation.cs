using System.Collections.Immutable;
using Microsoft.Win32.SafeHandles;

namespace HoYoShared.Core;

internal sealed class ClientPreparation(WorkspaceContext context, ResourcePreparation resources, SharedPool pool)
{
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    static void WriteConfig(SwitchItem item, ClientInfo client, Manifest latest)
    {
        string config = Path.Combine(item.Root, "config.ini");
        var text = File.Exists(config) ? File.ReadLines(config).ToList() : [];
        int begin = text.FindIndex(x => x.Trim().TrimStart('\uFEFF').Equals("[General]", StringComparison.OrdinalIgnoreCase));
        if (begin < 0)
        {
            text.Add("[General]");
            begin = text.Count - 1;
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "game_version", latest.Version }, { "downloading_mode", "" }, { "channel", client.Channel }, { "sub_channel", "0" }, { "cps", client.Cps } };
        if (latest.Sdk?.Version is { } sdkVersion)
            values["sdk_version"] = sdkVersion;
        values["game_biz"] = client.RecordBiz;
        bool general = true;
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = begin + 1; i < text.Count; i++)
        {
            string line = text[i].Trim().TrimStart('\uFEFF');
            if (line.StartsWith('['))
            {
                general = line.Equals("[General]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            int eq = line.IndexOf('=');
            if (!general || eq < 0) continue;
            string key = line[..eq].Trim();
            if (values.TryGetValue(key, out string? value))
            {
                if (!written.Add(key)) text.RemoveAt(i--);
                else if (item.Region == "bili" || !key.Equals("sub_channel", StringComparison.OrdinalIgnoreCase))
                    text[i] = key + "=" + value;
            }
            else if (key.Equals("wpf_version", StringComparison.OrdinalIgnoreCase) &&
                !line[(eq + 1)..].Trim().StartsWith(latest.Version + ".", StringComparison.Ordinal))
                text.RemoveAt(i--);
        }
        text.InsertRange(begin + 1, values.Where(x => !written.Contains(x.Key)).Select(x => x.Key + "=" + x.Value));
        Native.WriteLines(Paths.Safe(item.Stage, "config.ini"), text);
    }
    IEnumerable<(string Path, string Name)> RuntimeFiles(string root, IReadOnlySet<string> tracked, Action<string>? visited = null,
        Dictionary<string, string>? originals = null)
    {
        OperationMetrics.Active.Value?.Runtime();
        foreach (string file in Paths.Files(root, ct, visited ?? (path => progress.Report($"扫描运行文件：{path}"))))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            bool managed = tracked.Contains(name);
            originals?.Add(name, managed ? "id:" + (Native.TryStamp(file, confirmPath: true)
                ?? throw new IOException("原文件已移走：" + file)).Fingerprint : "");
            if (!managed) yield return (file, name);
        }
    }
    void Copy(string stage, string source, string target, string phase, Action<SafeFileHandle, Native.FileStamp>? published = null)
    {
        context.BeforeWrite();
        string name = Path.GetFileName(source);
        progress.Report($"{phase}：{name}", true);
        Native.Copy(source, target, ct, (done, total) =>
        {
            context.BeforeWrite();
            progress.Bytes($"{phase} {name}", done, total);
        }, published, stage);
    }
    public async Task Build(PlannedClient client, PreparationSources sources, Hashes hashes,
        Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers,
        Dictionary<(string, int), LocalReadPlan> windows)
    {
        var item = client.Item;
        var info = c.Game.Client(item.Region);
        var files = TaskReadPlan.Order(client.Files.Select(file => file.Entry), index).ToList();
        var kept = files.Select(x => x.Name).Concat(client.Runtime.Select(x => x.Name))
            .Append("config.ini").Append(WorkspaceLayout.StageMarker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Paths.Files(item.Stage, ct).ToList())
        {
            context.BeforeWrite();
            if (!kept.Contains(Path.GetRelativePath(item.Stage, path).Replace('\\', '/')))
                Native.DeleteName(path);
        }
        progress.StartPreparation(info.Name, files);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // File and block concurrency follow memory pressure; payloads have a separate byte budget.
        var pending = new List<Task<(Entry Entry, string Destination, bool Common)>>(2);
        async Task<(Entry, string, bool)> Rebuild(Entry target, PreparationSources.Source source)
        {
            await resources.Reconstruct(source.Entry, source.Stage, index, providers, windows, hashes, cancellation.Token);
            return (target, source.Stage, source.Common);
        }
        void Complete(Entry entry, string destination, bool common)
        {
            context.BeforeWrite();
            if (!hashes.Matches(destination, entry))
                throw new IOException("暂存文件校验失败：" + entry.Name);
            if (common)
                hashes.LinkVerified(pool.Publish(destination, entry, hashes), destination, entry);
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
                var found = sources.Find(item, e, publishShared: true);
                string dest = found.Stage;
                if (found.ReuseStage)
                    progress.Prepared(e);
                else if (found.Path is { } source)
                {
                    if (found.CanLink)
                        hashes.LinkVerified(source, dest, e);
                    else
                        Copy(item.Stage, source, dest, "复制独立文件");
                    Complete(e, dest, found.Common);
                }
                else
                {
                    if (File.Exists(dest))
                        Native.DeleteName(dest);
                    pending.Add(Rebuild(e, found));
                    if (pending.Count >= resources.Scheduler.Policy.Files)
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
            resources.Resolver.Clear();
            progress.EndStage();
        }
    }
    public (Dictionary<string, string> Originals, string? LinkedConfigHash) CopyRuntime(PlannedClient client, ManifestCatalog catalog, Action<long> checkSpace)
    {
        var item = client.Item;
        var info = c.Game.Client(item.Region);
        var originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var current = RuntimeFiles(item.Root, catalog.Tracked(item.Region), originals: originals).ToArray();
        long bytes = current.Sum(file => new FileInfo(file.Path).Length);
        if (bytes > client.RuntimeBytes) checkSpace(bytes);
        foreach (var old in client.Runtime)
        {
            if (originals.ContainsKey(old.Name)) continue;
            context.BeforeWrite();
            string stale = Paths.Safe(item.Stage, old.Name);
            if (File.Exists(stale)) Native.DeleteName(stale);
        }
        foreach (var file in current)
        {
            using var source = Native.TryOpenReadFile(file.Path, allowRename: false) ?? throw new IOException("运行文件已移动：" + file.Path);
            string target = Paths.Safe(item.Stage, file.Name);
            string original = ClientProof.Stamp(source, file.Path);
            Copy(item.Stage, file.Path, target, "保留运行文件", (copy, stamp) =>
                originals[file.Name] = original + "|" + ClientProof.Stamp(copy, target, stamp));
            Native.ConfirmPath(source, file.Path);
        }
        progress.Report("写入客户端版本配置：" + info.Name, true);
        string config = Paths.ReadPath(item.Root, "config.ini");
        using var input = Native.TryOpenReadFile(config, allowRename: false);
        if (input != null) originals["config.ini"] = ClientProof.Stamp(input, config);
        else originals.Remove("config.ini");
        WriteConfig(item, info, catalog[item.Region]);
        string? audio = c.Game.WriteAudioRecord(item.Stage, info, catalog.Files(item.Region), c.Config.Languages.ToArray());
        if (audio != null)
            originals[audio] = originals.GetValueOrDefault(audio)?.Split('|')[0] + "|" + CopyStamp(audio);
        foreach (var file in current)
            if (!originals[file.Name].EndsWith("|" + CopyStamp(file.Name), StringComparison.Ordinal))
                throw new IOException("暂存运行文件在复制后发生变化：" + file.Name);
        return (originals, input != null && Native.Stat(input).Links > 1 ? ClientProof.ConfigHash(item.Root) : null);

        string CopyStamp(string name)
        {
            ct.ThrowIfCancellationRequested();
            string path = Paths.ReadPath(item.Stage, name);
            using var target = Native.TryOpenReadFile(path) ?? throw new IOException("暂存运行文件丢失：" + path);
            return ClientProof.Stamp(target, path);
        }
    }
    public async Task<UpdatePlan> CreatePlan(Transaction transaction, PreparationSources sources, HashSet<(string Client, string Name)> patchTargets)
    {
        int runtimeCount = 0;
        progress.Report("空间估算：收集运行文件清单…", true);
        var planned = transaction.Items.Select(item =>
        {
            var runtime = ImmutableArray.CreateBuilder<RuntimeFile>();
            foreach (var file in RuntimeFiles(item.Root, sources.Catalog.Tracked(item.Region),
                path => progress.Report($"空间估算：已发现 {runtimeCount} 个运行文件 · {path}")))
            {
                runtime.Add(new(file.Name, new FileInfo(file.Path).Length));
                runtimeCount++;
            }
            return (Item: item, Files: sources.Catalog.Files(item.Region), Runtime: runtime.DrainToImmutable());
        }).ToArray();
        OperationMetrics.Active.Value?.Next("estimate", from: "runtimeScan");
        var materialized = new HashSet<(string, long)>();
        // Probe in parallel, then charge each shared rebuild once in manifest order.
        PlannedFile Estimate(Entry entry, PreparationSources.Source? probe)
        {
            ct.ThrowIfCancellationRequested();
            if (probe is not { } source) return new(entry, FilePreparation.Patch, 0);
            var preparation = source.Path == null ? FilePreparation.Rebuild : FilePreparation.Reuse;
            if (source.ReuseStage || source.Path != null && source.CanLink
                || source.Shareable && !materialized.Add((entry.Md5, entry.Size)))
                return new(entry, preparation, 0);
            return new(entry, preparation, source.Path != null ? entry.Size
                : resources.Rebuilds.AdditionalBytes(source.Entry, source.Stage));
        }
        var clients = ImmutableArray.CreateBuilder<PlannedClient>(planned.Length);
        var io = resources.Scheduler;
        var observed = new PreparationSources.Source?[VerificationScan.BatchSize];
        var options = new ParallelOptions { CancellationToken = ct };
        progress.StartCount("空间估算", checked(runtimeCount + planned.Sum(plan => plan.Files.Length)), "项",
            planned.Sum(plan => plan.Files.Sum(e => e.Size) + plan.Runtime.Sum(f => f.Length)));
        try
        {
            foreach (var (item, entries, runtime) in planned)
            {
                bool sequential = io.HasSeekPenalty(item.Root);
                var files = ImmutableArray.CreateBuilder<PlannedFile>(entries.Length);
                for (int start = 0; start < entries.Length; start += observed.Length)
                {
                    int count = Math.Min(observed.Length, entries.Length - start);
                    options.MaxDegreeOfParallelism = sequential ? 1 : Math.Min(io.Policy.Files, io.Policy.Decode);
                    await Parallel.ForAsync(0, count, options, (i, token) =>
                    {
                        context.BeforeWrite();
                        var entry = entries[start + i];
                        observed[i] = patchTargets.Contains((item.Region, entry.Name)) ? null : sources.Find(item, entry, token: token);
                        progress.Advance($"已核对：{entry.Name}", entry.Size);
                        return ValueTask.CompletedTask;
                    });
                    for (int i = 0; i < count; i++) files.Add(Estimate(entries[start + i], observed[i]));
                }
                foreach (var file in runtime)
                {
                    context.BeforeWrite();
                    progress.Advance($"已核对运行文件：{file.Name}", file.Length);
                }
                clients.Add(new(item, files.MoveToImmutable(), runtime));
            }
        }
        finally { progress.EndStage(); }
        var result = new UpdatePlan(clients.MoveToImmutable());
        progress.Report($"空间估算完成：临时文件需要 {result.RequiredBytes / 1073741824.0:F2} GiB，另预留 {Preflight.Reserve / 1073741824.0} GiB。", true);
        return result;
    }
}
