using System.Diagnostics;
using System.Text.Json;

namespace HoYoShared.Core;

public sealed record SwitchItem(string Region, string Root, string Stage, string Backup, bool Existed);
public sealed record Transaction(string Id, string Phase, List<SwitchItem> Items);
public sealed record PoolMarker(string Tool, int Schema, string GameId);
public sealed record StageMarker(string Tool, string Transaction, string Region, string GameId);
public sealed record LocalChunk(string Path, long Offset);

public sealed class Engine(Settings settings, Action<string> report, CancellationToken token = default, Official? source = null) : IDisposable
{
    readonly Settings c = settings; readonly CancellationToken ct = token; readonly Official official = source ?? new StreamingOfficial(settings.Game);
    readonly WorkspaceLayout layout = new(settings);
    readonly SharedPatches patches = new(settings);
    readonly StageProgress progress = new(report);
    readonly ChunkRequests<ReadOnlyMemory<byte>> chunks = new();
    readonly ChunkRequests<StreamedBlock> streamed = new(block => block.Dispose());
    Dictionary<(string, int), LocalReadPlan> taskWindows = [];
    readonly LocalChunkReader localChunks = new();
    readonly ChunkCache chunkCache = new(settings.CacheDir);
    readonly BlockReuse reuse = new();
    IoScheduler io => reuse.Scheduler;
    ResourceIndex? resourceIndex;
    ResourceIndex Index => resourceIndex ??= new(c.DataDir);
    RebuildStore? rebuildStore;
    RebuildStore Rebuilds { get { lock (idleGate) return rebuildStore ??= new(c, reuse); } }
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long), Lazy<Task<string>>> fileJobs = new();
    readonly Stopwatch idleTimer = Stopwatch.StartNew();
    readonly object idleGate = new();
    bool updating;
    internal Action IdleCheck { get; init; } = () => EnsureIdle(settings.Game);
    internal Action<string> TransactionBoundary { get; init; } = _ => { };
    internal IChangeJournal Journal { get; init; } = new ChangeJournal();
    internal Func<long> AvailableSpace { get; init; } = () => new DriveInfo(Native.VolumeRoot(settings.CacheDir)).AvailableFreeSpace;
    internal Action<long> SpaceEstimate { get; init; } = _ => { };
    void Log(string s)
    {
        BeforeWrite();
        progress.Report(s, true);
    }
    void BeforeWrite(bool force = false)
    {
        ct.ThrowIfCancellationRequested();
        lock (idleGate)
        {
            if (updating && (force || idleTimer.Elapsed >= TimeSpan.FromSeconds(1)))
            {
                IdleCheck();
                idleTimer.Restart();
            }
        }
    }
    public static IDisposable Lock(Settings c) => WorkspaceLease.Acquire(c);
    static void EnsureIdle(GameDefinition game)
    {
        var names = game.Clients.Select(x => Path.GetFileNameWithoutExtension(x.Executable)).Concat(["launcher", "HYP"]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        List<string> active = [];
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (names.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
                        active.Add(p.ProcessName);
                }
                catch (InvalidOperationException) { }
            }
        }
        if (active.Count > 0)
            throw new IOException("请先退出各服游戏和官方启动器（包括托盘）：" + string.Join("、", active.Distinct()));
    }
    public static Dictionary<(string, int), (Entry, Chunk)> Providers(Manifest cn, IReadOnlySet<(string, int)>? wanted = null)
    {
        var providers = new Dictionary<(string, int), (Entry, Chunk)>();
        if (wanted?.Count == 0)
            return providers;
        foreach (var e in cn.Entries)
            foreach (var ch in e.Chunks)
                if (wanted == null || wanted.Contains((ch.Md5, ch.Size)))
                    providers.TryAdd((ch.Md5, ch.Size), (e, ch));
        return providers;
    }
    public static void AddIndex(Dictionary<(string, int), List<LocalChunk>> index, Manifest? meta, string root, CancellationToken token = default, Action<string>? report = null, string label = "查找本地资源")
    {
        token.ThrowIfCancellationRequested();
        if (meta is null)
        {
            report?.Invoke(label + "：暂无可用清单。");
            return;
        }
        var scan = new StageProgress(report ?? (_ => { }));
        int candidates = 0;
        scan.StartCount(label, meta.Entries.Count, "项");
        try
        {
            foreach (var e in meta.Entries)
            {
                token.ThrowIfCancellationRequested();
                scan.Report($"候选块 {candidates} 个 · {e.Name}");
                string p = Paths.Safe(root, e.Name);
                if (File.Exists(p))
                    foreach (var ch in e.Chunks)
                    {
                        token.ThrowIfCancellationRequested();
                        if (ch.Offset < 0 || ch.Size < 0 || ch.Offset > e.Size - ch.Size || !Hashes.IsDigest(ch.Md5))
                            continue;
                        if (!index.TryGetValue((ch.Md5, ch.Size), out var list))
                            index[(ch.Md5, ch.Size)] = list = [];
                        if (list.Count < 4)
                        {
                            list.Add(new(p, ch.Offset));
                            candidates++;
                        }
                    }
                scan.Advance($"候选块 {candidates} 个 · {e.Name}");
            }
        }
        finally { scan.EndStage(); }
    }
    async Task<ReadOnlyMemory<byte>> ReadChunk(Entry entry, Chunk chunk, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> cnProviders, CancellationToken token, LocalReadPlan? plan)
    {
        token.ThrowIfCancellationRequested();
        if (await reuse.Read(chunk, token) is { } reused)
            return reused;
        if (index.TryGetValue((chunk.Md5, chunk.Size), out var locations))
        {
            foreach (var loc in locations)
            {
                try
                {
                    var raw = await io.Read(loc.Path, loc.Offset, () => localChunks.Read(loc.Path, loc.Offset, chunk.Size, token, plan), token);
                    if (Hashes.DigestMemory(raw) == chunk.Md5)
                        return raw;
                }
                catch (IOException) { }
            }
        }
        if (await io.Run(c.CacheDir, () => chunkCache.Read(chunk, token, (read, total) => progress.Bytes($"读取缓存块 · {entry.Name}", read, total)), token) is { } cached)
            return cached;
        var (file, ch) = cnProviders.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
        byte[] data = await io.Network(() => official.DownloadChunk(file, ch, token), token, ch.CompressedSize);
        if (data.Length != chunk.Size || Hashes.Digest(data) != chunk.Md5)
            throw new InvalidDataException("解压资源块校验失败。");
        return data;
    }
    async Task StreamToSession(Entry entry, Chunk chunk, RebuildStore.Session session, int at, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, CancellationToken token)
    {
        long writtenThrough = 0;
        async Task Write(long offset, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            BeforeWrite();
            int previous = (int)Math.Clamp(writtenThrough - offset, 0, bytes.Length);
            await io.Run(session.DataPath, () => session.WriteRange(at, offset, bytes, ct, previous), ct, bytes.Length, count => count);
            writtenThrough = Math.Max(writtenThrough, offset + bytes.Length);
        }
        try
        {
            await streamed.Use((chunk.Md5, chunk.Size), shared => session.Transfer(async () =>
            {
                if (reuse.Hot(chunk) is { } hot)
                    await Write(0, hot, shared);
                else
                {
                    bool found = false;
                    foreach (var candidate in reuse.Locations(chunk).Select(value => (Location: value, Partial: Paths.Inside(value.Path, Path.Combine(c.CacheDir, "rebuild")) && value.Path.EndsWith(".data", StringComparison.OrdinalIgnoreCase))).Concat((index.GetValueOrDefault((chunk.Md5, chunk.Size)) ?? []).Select(value => (Location: value, Partial: false))))
                    {
                        try
                        {
                            using var source = new StreamedBlock(candidate.Location.Path, candidate.Location.Offset, chunk, writable: candidate.Partial);
                            await source.CopyTo(session, at, Write, io, shared);
                            found = true;
                            break;
                        }
                        catch (IOException) { }
                    }
                    if (!found)
                        found = await chunkCache.Stream(chunk, Write, io, shared);
                    if (!found)
                    {
                        var (file, download) = providers.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
                        await io.Network(async () => { await official.StreamChunk(file, download, Write, io, shared); return true; }, shared, download.CompressedSize);
                    }
                }
                session.Commit(at, shared);
                return new StreamedBlock(session.DataPath, chunk.Offset, chunk, session, at, true);
            }), async source => { await source.CopyTo(session, at, Write, io, token); session.Commit(at, token); return true; }, token);
        }
        catch (BlockWriteFailure error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw(); throw; }
    }
    public async Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes = null)
    {
        try
        { await Reconstruct(entry, target, index, providers, hashes, ct, 8); }
        finally { localChunks.Clear(); }
    }
    async Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes, CancellationToken token, int parallelChunks)
    {
        ManifestParser.Validate(entry);
        if (hashes == null || !c.Game.CanShare(entry))
        { await ReconstructFile(entry, target, index, providers, hashes, token, parallelChunks); return; }
        var key = (entry.Md5, entry.Size);
        var job = fileJobs.GetOrAdd(key, _ => new(async () =>
        {
            await ReconstructFile(entry, target, index, providers, hashes, token, parallelChunks);
            return target;
        }));
        try
        {
            string ready = await job.Value.WaitAsync(token);
            if (!Paths.Equal(ready, target))
            {
                BeforeWrite();
                hashes.PublishVerified(ready, target, entry, true);
                reuse.Register(target, entry.Chunks);
            }
        }
        catch { fileJobs.TryRemove(key, out _); throw; }
    }
    async Task ReconstructFile(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes, CancellationToken token, int parallelChunks)
    {
        token.ThrowIfCancellationRequested();
        using var ownedHashes = hashes == null ? new Hashes(c.DataDir, token, (e, read) => progress.Bytes($"校验重建文件 {e.Name}", read, e.Size)) : null;
        official.Progress = value => { if (value.Retry) io.Retry(); progress.Transfer(value); };
        var readPlans = LocalReadPlan.Create(entry, index, io.Policy.WindowBytes);
        progress.Bytes("重建 " + entry.Name, 0, entry.Size, true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var session = Rebuilds.Open(entry, target);
        string temp = session.DataPath;
        try
        {
            {
                long written = await io.Run(temp, () => session.Verify(token, (done, total) => progress.Bytes($"核对续做资源 {entry.Name}", done, total)), token);
                // A rolling window keeps reads running while completed chunks are written.
                using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pending = new Dictionary<int, Task<(ReadOnlyMemory<byte> Bytes, bool Stored, IDisposable Lease)>>();
                int next = 0, nextWrite = 0;
                void Fill()
                {
                    while (pending.Count < parallelChunks && next < session.Chunks.Count)
                    {
                        int at = next++;
                        if (!session.Contains(at))
                            pending.Add(at, Read(at));
                    }
                }
                async Task<(ReadOnlyMemory<byte>, bool, IDisposable)> Read(int at)
                {
                    var chunk = session.Chunks[at];
                    bool streaming = chunk.Size >= 4 * 1024 * 1024;
                    var lease = await io.Reserve(streaming && official is StreamingOfficial ? BlockFlow.ReservedBytes : checked(chunk.Size * 2), reads.Token);
                    try
                    {
                        if (streaming)
                        {
                            await StreamToSession(entry, chunk, session, at, index, providers, reads.Token);
                            return (ReadOnlyMemory<byte>.Empty, true, lease);
                        }
                        var bytes = await chunks.Get((chunk.Md5, chunk.Size), shared => ReadChunk(entry, chunk, index, providers, shared, taskWindows.GetValueOrDefault((chunk.Md5, chunk.Size)) ?? readPlans.GetValueOrDefault(chunk)), reads.Token);
                        reuse.Remember(chunk, bytes);
                        return (bytes, false, lease);
                    }
                    catch { lease.Dispose(); throw; }
                }
                try
                {
                    Fill();
                    while (pending.Count > 0)
                    {
                        if (!pending.Values.Any(task => task.IsCompleted))
                            await Task.WhenAny(pending.Values);
                        // Briefly coalesce adjacent completions, then bypass a stalled gap.
                        if (!pending.Values.Any(task => task.IsFaulted || task.IsCanceled)
                            && pending.TryGetValue(nextWrite, out var adjacent) && !adjacent.IsCompleted)
                            await Task.WhenAny(adjacent, Task.Delay(2, reads.Token));
                        var completed = pending.FirstOrDefault(item => item.Value.IsFaulted || item.Value.IsCanceled);
                        if (completed.Value == null)
                            completed = pending.Where(item => item.Value.IsCompletedSuccessfully).MinBy(item => item.Key);
                        int at = completed.Key;
                        pending.Remove(at);
                        var part = await completed.Value;
                        using (part.Lease)
                        {
                            BeforeWrite();
                            if (!part.Stored)
                                await io.Run(temp, async () => { await session.Write(at, part.Bytes, token); return true; }, token, part.Bytes.Length);
                            written += session.Chunks[at].Size;
                            reuse.Consumed(session.Chunks[at]);
                            progress.Bytes($"重建 {entry.Name}", written, entry.Size);
                        }
                        nextWrite = at + 1;
                        while (nextWrite < session.Chunks.Count && session.Contains(nextWrite))
                            nextWrite++;
                        Fill();
                    }
                }
                finally
                {
                    reads.Cancel();
                    try
                    { await Task.WhenAll(pending.Values); }
                    catch { /* Preserve the failing read or cancellation. */ }
                    foreach (var task in pending.Values)
                        if (task.IsCompletedSuccessfully)
                            task.Result.Lease.Dispose();
                }
                progress.Report("正在将重建文件写入磁盘：" + entry.Name, true);
                session.CloseData();
            }
            progress.Report("校验重建文件：" + entry.Name, true);
            using var verified = await io.Run(temp, () => Task.FromResult((hashes ?? ownedHashes!).VerifyForPublish(temp, entry, true, token)), token)
                ?? throw new InvalidDataException("重建文件校验失败：" + entry.Name);
            token.ThrowIfCancellationRequested();
            BeforeWrite();
            localChunks.Clear();
            verified.Publish(target, false);
            session.Published(target);
            progress.Bytes("重建完成 " + entry.Name, entry.Size, entry.Size, true);
        }
        catch
        {
            await session.DrainTransfers();
            try
            { session.Checkpoint(); }
            catch { /* Keep the original error; the last durable checkpoint remains reusable. */ }
            throw;
        }
    }
    void Pool()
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
    string ObjectPath(Entry e) => Paths.Safe(c.SharedDir, "objects/" + e.Md5[..2] + "/" + e.Md5 + ".asset");
    string Publish(string source, Entry e, Hashes hashes)
    {
        BeforeWrite();
        string obj = ObjectPath(e);
        if (!hashes.Matches(obj, e))
        {
            hashes.PublishVerified(source, obj, e, true);
        }
        return obj;
    }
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
    IEnumerable<(string Path, string Name)> RuntimeFiles(string root, Manifest? old, Manifest latest, Action<string>? visited = null)
    {
        var tracked = (old?.TrackedFiles ?? []).Concat(latest.TrackedFiles).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        tracked.UnionWith(["config.ini", WorkspaceLayout.StageMarker]);
        foreach (string file in Paths.Files(root, ct, visited ?? (path => progress.Report($"扫描运行文件：{path}"))))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (tracked.Contains(name) || name.StartsWith("chunk/", StringComparison.OrdinalIgnoreCase) || name.StartsWith("staging/", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".hoyo-part"))
                continue;
            yield return (file, name);
        }
    }
    void ValidateTransaction(Transaction t)
    {
        if (!Guid.TryParseExact(t.Id, "N", out _) || t.Items is not { Count: > 0 } || t.Items.Count > c.Clients.Count || t.Items.Any(x => x == null) || t.Items.Select(x => x.Region).Distinct().Count() != t.Items.Count || t.Items.Any(x => !c.Clients.Any(client => client.Id == x.Region)))
            throw new IOException("更新恢复信息无法读取。为保护现有文件，已停止操作，请提供错误日志。");
        foreach (var x in t.Items)
        {
            string[] paths = [x.Root, x.Stage, x.Backup];
            if (paths.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
                throw new IOException("更新记录中的路径无效，已保留现有文件。");
            if (!Paths.Equal(x.Root, c.ClientDirectory(x.Region)) || !Paths.Equal(x.Stage, layout.Stage(x.Region)) || !Paths.Equal(x.Backup, layout.Backup(t.Id, x.Region)))
                throw new IOException("更新记录中的目录与当前设置不一致，请确认资源目录。");
            foreach (var p in paths)
                if (!Paths.Equal(p, Paths.Canonical(p)))
                    throw new IOException("更新目录的实际位置发生变化，请重新选择游戏目录。");
        }
    }
    bool IsNew(string path, Transaction t, string region) => Json.Read<StageMarker>(Path.Combine(path, WorkspaceLayout.StageMarker)) is { } m && m.Tool == WorkspaceLayout.MarkerTool && m.GameId == c.GameId && m.Transaction == t.Id && m.Region == region;
    public void Recover()
    {
        var t = Json.Read<Transaction>(layout.TransactionFile);
        if (t is null)
        { patches.Finish(null, false, () => IdleCheck()); return; }
        ValidateTransaction(t);
        if (t.Phase == "committed")
        {
            patches.Finish(t.Id, true, () => IdleCheck(), TransactionBoundary);
            Cleanup(t);
            return;
        }
        if (t.Phase == "switching")
        {
            progress.Report("正在恢复上次未完成的更新，请稍候…", true);
            // Roll back participating clients. Inspect per-directory transaction markers to
            // handle a crash between rename and journal write, without guessing.
            foreach (var x in t.Items.AsEnumerable().Reverse())
            {
                BeforeWrite(true);
                progress.Report("恢复目录：" + c.Game.Client(x.Region).Name, true);
                if (Directory.Exists(x.Root) && IsNew(x.Root, t, x.Region))
                {
                    if (Directory.Exists(x.Stage))
                        throw new IOException("恢复更新时发现重复的游戏目录。请保留现有文件并提供错误日志。");
                    Directory.Move(x.Root, x.Stage);
                }
                if (Directory.Exists(x.Backup))
                {
                    if (Directory.Exists(x.Root))
                        throw new IOException("恢复更新时发现重复的备份目录。请保留现有文件并提供错误日志。");
                    Directory.Move(x.Backup, x.Root);
                }
                if (x.Existed && !Directory.Exists(x.Root))
                    throw new IOException("找不到原游戏目录，请保留更新备份并确认游戏位置。");
            }
            Json.Write(layout.TransactionFile, t with
            {
                Phase = "building"
            }, durable: true);
        }
        else if (t.Phase != "building")
            throw new IOException("无法识别上次更新的进度。请保留现有文件并提供错误日志。");
        patches.Finish(t.Id, false, () => IdleCheck(), TransactionBoundary);
    }
    void Cleanup(Transaction t)
    {
        BeforeWrite(true);
        ValidateTransaction(t);
        progress.Report("清理本次更新备份…", true);
        foreach (var x in t.Items)
            if (!IsNew(x.Root, t, x.Region))
                throw new IOException("无法确认更新后的游戏目录，备份已保留。请提供错误日志。");
        foreach (var x in t.Items)
        {
            if (Directory.Exists(x.Backup))
                Paths.DeleteTree(x.Backup, c.BackupDir, ct, message => { BeforeWrite(); progress.Report(message); });
        }
        File.Delete(layout.TransactionFile);
        progress.Report("本次更新备份已清理。", true);
    }
    void Copy(string source, string target, string phase)
    {
        BeforeWrite();
        progress.Report(phase + "：" + Path.GetFileName(source), true);
        Native.Copy(source, target, ct, (done, total) => { BeforeWrite(); progress.Bytes($"{phase} {Path.GetFileName(source)}", done, total); });
    }
    void ValidateStage(SwitchItem item, Transaction transaction)
    {
        if (Directory.Exists(item.Stage) && Directory.EnumerateFileSystemEntries(item.Stage).Any() && !IsNew(item.Stage, transaction, item.Region))
            throw new IOException("更新缓存中包含无法识别的文件，已停止操作以保护现有文件。");
    }
    async Task Build(SwitchItem item, Transaction t, IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, PreparationSources sources,
        Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers)
    {
        var latest = metadata[item.Region];
        var files = TaskReadPlan.Order(latest.Files, index).ToList();
        ValidateStage(item, t);
        Directory.CreateDirectory(item.Stage);
        Json.Write(Path.Combine(item.Stage, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, t.Id, item.Region, c.GameId), durable: true);
        var kept = files.Select(x => x.Name).Concat(RuntimeFiles(item.Root, Json.Read<Manifest>(layout.Manifest(item.Region)), latest).Select(x => x.Name))
            .Append("config.ini").Append(WorkspaceLayout.StageMarker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Paths.Files(item.Stage, ct).ToList())
        {
            BeforeWrite();
            if (!kept.Contains(Path.GetRelativePath(item.Stage, path).Replace('\\', '/')))
                Native.DeleteName(path);
        }
        progress.StartPreparation(c.Game.Client(item.Region).Name, files);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // File and block concurrency follow memory pressure; payloads have a separate byte budget.
        var pending = new List<Task<(Entry Entry, string Destination, bool Common)>>(2);
        async Task<(Entry, string, bool)> Rebuild(Entry entry, string destination, bool common)
        {
            await Reconstruct(sources.DownloadEntry(item, entry), destination, index, providers, hashes, cancellation.Token, io.Prefetch);
            return (entry, destination, common);
        }
        void Complete(Entry entry, string destination, bool common)
        {
            BeforeWrite();
            if (!hashes.Matches(destination, entry))
                throw new IOException("暂存文件校验失败：" + entry.Name);
            if (common)
                hashes.PublishVerified(Publish(destination, entry, hashes), destination, entry, true);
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
                BeforeWrite();
                progress.Report($"正在准备：{e.Name}");
                string dest = Paths.Safe(item.Stage, e.Name);
                var (source, common) = sources.Find(item, e);
                if (source != null && Paths.Equal(source, dest))
                {
                    progress.Prepared(e);
                    continue;
                }
                if (source != null)
                {
                    if (sources.CanLinkToStage(item, e, source))
                        hashes.PublishVerified(source, dest, e, true);
                    else
                        Copy(source, dest, "复制独立文件");
                    Complete(e, dest, common);
                }
                else
                {
                    if (File.Exists(dest))
                        Native.DeleteName(dest);
                    pending.Add(Rebuild(e, dest, common));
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
            localChunks.Clear();
            progress.EndStage();
        }
        foreach (var file in RuntimeFiles(item.Root, Json.Read<Manifest>(layout.Manifest(item.Region)), latest))
            Copy(file.Path, Paths.Safe(item.Stage, file.Name), "保留运行文件");
        progress.Report("写入客户端版本配置：" + c.Game.Client(item.Region).Name, true);
        WriteConfig(item.Root, item.Stage, item.Region, latest.Version, latest.Sdk?.Version);
        c.Game.WriteAudioRecord(item.Stage, c.Game.Client(item.Region), latest.Files, c.Languages);
    }
    long RequiredSpace(Transaction transaction, IReadOnlyDictionary<string, Manifest> metadata, PreparationSources sources, IReadOnlySet<string>? patchPaths = null)
    {
        var previous = c.Clients.ToDictionary(client => client.Id, client => Json.Read<Manifest>(layout.Manifest(client.Id)));
        int runtimeCount = 0;
        progress.Report("空间估算：收集运行文件清单…", true);
        var planned = transaction.Items.Select(item =>
        {
            var latest = metadata[item.Region];
            var runtime = new List<(string Path, string Name)>();
            foreach (var file in RuntimeFiles(item.Root, previous[item.Region], latest,
                path => progress.Report($"空间估算：已发现 {runtimeCount} 个运行文件 · {path}")))
            {
                runtime.Add(file);
                runtimeCount++;
            }
            return (Item: item, Files: latest.Files.ToArray(), Runtime: runtime);
        }).ToArray();
        long need = 0;
        var materialized = new HashSet<(string, long)>();
        void Estimate(SwitchItem item, Entry entry)
        {
            if (patchPaths?.Contains(Paths.Safe(item.Root, entry.Name)) == true)
                return;
            var source = sources.Find(item, entry);
            bool staged = source.Path != null && Paths.Equal(source.Path, Paths.Safe(item.Stage, entry.Name));
            if (staged || source.Path != null && sources.CanLinkToStage(item, entry, source.Path)
                || c.Game.CanShare(entry) && !materialized.Add((entry.Md5, entry.Size)))
                return;
            need = checked(need + (source.Path != null ? entry.Size
                : Rebuilds.AdditionalBytes(sources.DownloadEntry(item, entry), Paths.Safe(item.Stage, entry.Name))));
        }
        progress.StartCount("空间估算", planned.Sum(plan => plan.Files.Length + plan.Runtime.Count), "项");
        try
        {
            foreach (var plan in planned)
            {
                foreach (var entry in plan.Files)
                {
                    BeforeWrite();
                    progress.Report($"核对更新文件：{entry.Name}");
                    Estimate(plan.Item, entry);
                    progress.Advance($"已核对：{entry.Name}");
                }
                foreach (var file in plan.Runtime)
                {
                    BeforeWrite();
                    need = checked(need + new FileInfo(file.Path).Length);
                    progress.Advance($"已核对运行文件：{file.Name}");
                }
            }
        }
        finally { progress.EndStage(); }
        progress.Report($"空间估算完成：临时文件需要 {need / 1073741824.0:F2} GiB，另预留 2 GiB。", true);
        return need;
    }
    public async Task Update()
    {
        c.Validate();
        using var guard = Lock(c);
        Settings.EnsureCurrent(c);
        Library.ValidateOwnership(c);
        updating = true;
        try
        {
            BeforeWrite(true);
            Recover();
            Preflight.Check(c, ct, message => progress.Report(message));
            await UpdateCore();
        }
        catch (Exception error)
        {
            try
            {
                localChunks.Clear();
                reuse.ClearHandles();
                var transaction = Json.Read<Transaction>(layout.TransactionFile);
                patches.Finish(transaction?.Id, transaction?.Phase == "committed", () => IdleCheck(), TransactionBoundary);
            }
            catch (Exception recovery)
            { throw new IOException("共享资源更新尚未恢复，请保留恢复文件并重新打开管理器完成更新。", new AggregateException(error, recovery)); }
            throw;
        }
        finally { updating = false; }
    }
    async Task UpdateCore()
    {
        fileJobs.Clear();
        official.Progress = value => { if (value.Retry) io.Retry(); progress.Transfer(value); };
        Log($"获取{c.ScopeName}资源清单…");
        var metadata = await ReadManifests();
        var sdkCache = new SdkPackageCache(official, c.CacheDir, c.Game);
        foreach (string id in metadata.Keys.ToArray())
            metadata[id] = await sdkCache.Resolve(metadata[id], Log, ct);
        string version = metadata.Values.Select(x => x.Version).Distinct().Count() == 1 ? metadata["cn"].Version : "mixed";
        var verification = new VerificationProgress(Log);
        using var hashes = new Hashes(c.DataDir, ct, verification.Read);
        BeforeWrite(true);
        Pool();
        var scanner = new VerificationScan(hashes, io, verification, Index, Journal);
        async Task<bool> Valid(ClientInstall client)
        {
            var manifest = metadata[client.Info.Id];
            if (Paths.Version(client.Directory) != manifest.Version)
                return false;
            var files = manifest.Files.ToList();
            var checkedFiles = await scanner.Run(client.Directory, files, "核对" + client.Info.Name, false, true, ct);
            int failed = Array.FindIndex(checkedFiles, ok => !ok);
            if (failed >= 0)
            {
                Log($"{client.Info.Name}需要补齐或修复资源。");
                return false;
            }
            return Paths.Version(client.Directory) == manifest.Version && Paths.ConfigValue(client.Directory, "channel") == client.Info.Channel
                && (manifest.Sdk == null || Paths.ConfigValue(client.Directory, "sdk_version") == manifest.Sdk.Version);
        }
        Log("核对本地资源与官方清单…");
        var readiness = new Dictionary<string, bool>();
        foreach (var client in c.ClientsInOrder)
            readiness.Add(client.Info.Id, await Valid(client));
        bool ready = readiness.Values.All(value => value);
        var tx = Json.Read<Transaction>(layout.TransactionFile);
        if (!ready || tx != null)
        {
            string id = tx?.Id ?? Guid.NewGuid().ToString("N");
            var items = c.ClientsInOrder.Where(x => !readiness[x.Info.Id] || tx?.Items.Any(item => item.Region == x.Info.Id) == true).Select(x => new SwitchItem(x.Info.Id, x.Directory, layout.Stage(x.Info.Id), layout.Backup(id, x.Info.Id), Directory.Exists(x.Directory))).ToList();
            tx = new(id, "building", items);
            ValidateTransaction(tx);
            Json.Write(layout.TransactionFile, tx, durable: true);
            TransactionBoundary("building");
            foreach (var item in items)
                ValidateStage(item, tx);
            var sources = new PreparationSources(c, tx, metadata, hashes, ObjectPath, sdkCache.FilePath);
            progress.Report("规划共享资源局部更新…", true);
            var patchPlans = patches.PlanUpdate(metadata, hashes, tx, ct);
            var patchPaths = patchPlans.SelectMany(plan => plan.References.Select(reference => Paths.Safe(c.ClientDirectory(reference.Client), reference.Name)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            progress.Report("检查更新所需空间…", true);
            long need = checked(RequiredSpace(tx, metadata, sources, patchPaths) + patchPlans.Sum(plan => plan.UndoBytes));
            SpaceEstimate(need);
            if (AvailableSpace() < checked(need + Preflight.Reserve))
                throw new IOException($"暂存空间不足，建议至少留出 {need / 1073741824.0 + 2:F1} GiB。");
            var patchWanted = patchPlans.SelectMany(plan => plan.Changes).Select(chunk => (chunk.Md5, chunk.Size)).ToHashSet();
            var patchProviders = Providers(metadata["cn"], patchWanted);
            var patchIndex = new Dictionary<(string, int), List<LocalChunk>>();
            var applied = await patches.Apply(patchPlans, id, hashes, io, async (entry, chunk, write, token) =>
            {
                var (provider, part) = patchProviders.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
                bool streaming = chunk.Size >= 4 * 1024 * 1024;
                if (!streaming)
                {
                    var bytes = await ReadChunk(entry, chunk, patchIndex, patchProviders, token, null);
                    reuse.Remember(chunk, bytes);
                    await write(0, bytes, token);
                }
                else if (!await chunkCache.Stream(chunk, write, io, token))
                    await io.Network(async () => { await official.StreamChunk(provider, part, write, io, token); return true; }, token, part.CompressedSize);
            }, () => BeforeWrite(true), TransactionBoundary, progress, ct);
            if (applied.Count != patchPlans.Count)
            {
                patchPaths = applied.SelectMany(plan => plan.References.Select(reference => Paths.Safe(c.ClientDirectory(reference.Client), reference.Name)))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                long remaining = RequiredSpace(tx, metadata, sources, patchPaths);
                SpaceEstimate(remaining);
                if (AvailableSpace() < checked(remaining + Preflight.Reserve))
                    throw new IOException($"暂存空间不足，建议至少留出 {remaining / 1073741824.0 + 2:F1} GiB。");
            }
            foreach (var plan in applied)
                foreach (var reference in plan.References)
                {
                    var item = items.SingleOrDefault(item => item.Region == reference.Client);
                    if (item != null)
                    {
                        var entry = metadata[reference.Client].Files.Single(entry => entry.Name == reference.Name);
                        if (sources.Find(item, entry).Path == null)
                            throw new IOException("局部更新结果无法用于准备客户端。");
                    }
                }
            var index = new Dictionary<(string, int), List<LocalChunk>>();
            var targets = items.SelectMany(item => metadata[item.Region].Files.Where(entry => sources.NeedsRebuild(item, entry))).ToArray();
            var wanted = targets.SelectMany(entry => entry.Chunks).Select(chunk => (chunk.Md5, chunk.Size)).Distinct().ToArray();
            foreach (var client in c.ClientsInOrder.OrderBy(x => x.Info.Id == "cn" ? 0 : 1))
            {
                var latest = metadata[client.Info.Id];
                progress.Report("查找可复用的本地资源：" + client.Info.Name, true);
                var localManifest = Json.Read<Manifest>(layout.Manifest(client.Info.Id)) ?? (Paths.Version(client.Directory) == latest.Version ? latest : null);
                if (localManifest != null)
                    Index.Add(index, localManifest, client.Directory, wanted, ct, message => progress.Report(message, true), "查找本地资源·" + client.Info.Name);
            }
            reuse.Plan(targets);
            taskWindows = TaskReadPlan.Create(targets, index, io.Policy.WindowBytes);
            var providers = Providers(metadata["cn"], wanted.ToHashSet());
            foreach (var item in items)
            {
                await Build(item, tx, metadata, hashes, sources, index, providers);
                TransactionBoundary("prepared");
                hashes.Save();
                AddIndex(index, metadata[item.Region], item.Stage, ct, message => progress.Report(message, true), "整理更新索引·" + c.Game.Client(item.Region).Name);
                taskWindows = TaskReadPlan.Create(targets, index, io.Policy.WindowBytes);
            }
            foreach (var item in items)
                Index.Add([], metadata[item.Region], item.Root, [], ct, message => progress.Report(message, true), "更新资源索引·" + c.Game.Client(item.Region).Name);
            BeforeWrite(true);
            tx = tx with { Phase = "switching" };
            Json.Write(layout.TransactionFile, tx, durable: true);
            Directory.CreateDirectory(c.BackupDir);
            progress.Report("正在应用已校验的更新，请稍候…", true);
            try
            {
                foreach (var item in items)
                {
                    BeforeWrite(true);
                    progress.Report("切换目录：" + c.Game.Client(item.Region).Name, true);
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Root)!);
                    if (Directory.Exists(item.Root))
                        Directory.Move(item.Root, item.Backup);
                    TransactionBoundary("backed-up");
                    Directory.Move(item.Stage, item.Root);
                    TransactionBoundary("switched");
                }
            }
            catch { Recover(); throw; }
            tx = tx with { Phase = "committed" };
            Json.Write(layout.TransactionFile, tx, durable: true);
            TransactionBoundary("committed");
        }
        foreach (var client in c.ClientsInOrder.Where(client => tx == null || !tx.Items.Any(item => item.Region == client.Info.Id)))
            Index.Add([], metadata[client.Info.Id], client.Directory, [], ct, message => progress.Report(message, true), "更新资源索引·" + client.Info.Name);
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
            patches.Finish(tx.Id, true, () => BeforeWrite(true), TransactionBoundary);
            Cleanup(tx);
        }
        var maintenance = new MaintenanceScan(c, Index, Journal, ct);
        if (!maintenance.CanSkip(metadata))
        {
            CollectPool();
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
    void CollectPool()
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
    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        var result = new Dictionary<string, Manifest>();
        string cache = Path.Combine(c.DataDir, "manifests");
        foreach (var client in c.ClientsInOrder.Select(x => x.Info).Append(c.Game.Client("cn")).DistinctBy(x => x.Id).OrderBy(x => x.Id == "cn" ? 0 : 1))
        {
            Log("获取正式资源清单：" + client.Name);
            var manifest = await official.Metadata(client.Id, c.Languages, cache, ct);
            if (c.Clients.FirstOrDefault(x => x.Id == client.Id) is { } installed)
                manifest = ResourceSelection.Apply(c.Game, client, installed.Directory, manifest);
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("未获取到 B服登录组件信息，请稍后重试。");
            result[client.Id] = manifest;
        }
        return result;
    }
    public object Check(bool full = false)
    {
        using var guard = Lock(c);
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
        using var guard = Lock(c);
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
        using var guard = Lock(c);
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
    public void Dispose() { patches.Dispose(); localChunks.Dispose(); reuse.Dispose(); resourceIndex?.Dispose(); official.Dispose(); }
}
