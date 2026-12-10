using System.Diagnostics;
using System.Text.Json;

namespace HoYoShared.Core;

public sealed record SwitchItem(string Region, string Root, string Stage, string Backup, bool Existed);
public sealed record Transaction(string Id, string Phase, string Version, List<SwitchItem> Items);
public sealed record PoolMarker(string Tool, int Schema, string GameId = "genshin");
public sealed record StageMarker(string Tool, string Transaction, string Region, string GameId = "genshin");
public sealed record LocalChunk(string Path, long Offset);

public sealed class Engine(Settings settings, Action<string> report, CancellationToken token = default, Official? source = null) : IDisposable
{
    readonly Settings c = settings; readonly Action<string> emit = report; readonly CancellationToken ct = token; readonly Official official = source ?? new(settings.Game);
    readonly WorkspaceLayout layout = new(settings);
    internal Action IdleCheck { get; init; } = () => EnsureIdle(settings.Game);
    internal Action<ProcessStartInfo> ProcessLauncher { get; init; } = info => Process.Start(info);
    string TransactionFile => layout.TransactionFile;
    string MetaPath(string region) => layout.Manifest(region);
    string ClientRoot(string region) => c.ClientsInOrder.Single(x => x.Info.Id == region).Directory;
    string StagePath(string region) => layout.Stage(region);
    void Log(string s)
    {
        ct.ThrowIfCancellationRequested();
        emit(s);
    }
    public static FileStream Lock(Settings c)
    {
        Directory.CreateDirectory(c.DataDir);
        var f = new FileStream(Path.Combine(c.DataDir, "manager.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            f.Lock(0, 1);
            return f;
        }
        catch { f.Dispose(); throw new IOException("另一个管理器正在工作，请稍后重试。"); }
    }
    public static void EnsureIdle() => EnsureIdle(null);
    public static void EnsureGameIdle(GameDefinition game) => EnsureProcessesIdle(game.Clients.Select(x => Path.GetFileNameWithoutExtension(x.Executable)), "请先退出此游戏的所有客户端：");
    static void EnsureIdle(GameDefinition? game)
    {
        var names = (game == null ? GameCatalog.All : [game]).SelectMany(profile => profile.Clients).Select(x => Path.GetFileNameWithoutExtension(x.Executable)).Concat(["launcher", "HYP"]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        EnsureProcessesIdle(names, "请先退出各服游戏和官方启动器（包括托盘）：");
    }
    static void EnsureProcessesIdle(IEnumerable<string> names, string message)
    {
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
            throw new IOException(message + string.Join("、", active.Distinct()));
    }
    public static Entry? Preferred(Entry e, IReadOnlyDictionary<string, Entry> cn, GameDefinition? game = null) => cn.TryGetValue((game ?? GameCatalog.Get("genshin")).Normalize(e.Name), out var other) && e.Size == other.Size && e.Md5 == other.Md5 ? other : null;
    public static Dictionary<(string, int), (Entry, Chunk)> Providers(Manifest cn)
    {
        var providers = new Dictionary<(string, int), (Entry, Chunk)>();
        foreach (var e in cn.Entries)
            foreach (var ch in e.Chunks)
                providers.TryAdd((ch.Md5, ch.Size), (e, ch));
        return providers;
    }
    public static void AddIndex(Dictionary<(string, int), List<LocalChunk>> index, Manifest? meta, string root)
    {
        if (meta is null)
            return;
        foreach (var e in meta.Entries)
        {
            string p = Paths.Safe(root, e.Name);
            if (!File.Exists(p))
                continue;
            foreach (var ch in e.Chunks)
            {
                if (ch.Offset < 0 || ch.Size < 0 || ch.Offset > e.Size - ch.Size || !Hashes.IsDigest(ch.Md5))
                    continue;
                if (!index.TryGetValue((ch.Md5, ch.Size), out var list))
                    index[(ch.Md5, ch.Size)] = list = [];
                if (list.Count < 4)
                    list.Add(new(p, ch.Offset));
            }
        }
    }
    async Task<byte[]> Fetch(Entry entry, Chunk chunk, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> cnProviders)
    {
        ct.ThrowIfCancellationRequested();
        if (index.TryGetValue((chunk.Md5, chunk.Size), out var locations))
        {
            foreach (var loc in locations)
            {
                try
                {
                    await using var f = new FileStream(loc.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    f.Position = loc.Offset;
                    byte[] raw = new byte[chunk.Size];
                    await f.ReadExactlyAsync(raw, ct);
                    if (Hashes.Digest(raw) == chunk.Md5)
                        return raw;
                }
                catch (IOException) { }
            }
        }
        string cached = Paths.Safe(c.CacheDir, "chunks/" + chunk.Md5 + ".chunk");
        if (File.Exists(cached) && new FileInfo(cached).Length == chunk.Size)
        {
            var raw = await File.ReadAllBytesAsync(cached, ct);
            if (Hashes.Digest(raw) == chunk.Md5)
                return raw;
        }
        var provider = cnProviders.GetValueOrDefault((chunk.Md5, chunk.Size), (entry, chunk));
        var (file, ch) = provider;
        byte[] compressed = await official.Get(file.Download.UrlPrefix.TrimEnd('/') + "/" + ch.Id + file.Download.UrlSuffix, checked((int)Math.Max(ch.CompressedSize + 1024, 16 * 1024 * 1024)), ct);
        if (ch.CompressedMd5.Length > 0 && Hashes.Digest(compressed) != ch.CompressedMd5)
            throw new InvalidDataException("下载资源块校验失败。");
        byte[] data = Official.Decode(compressed, file.Download, ch.Size);
        if (data.Length != chunk.Size || Hashes.Digest(data) != chunk.Md5)
            throw new InvalidDataException("解压资源块校验失败。");
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        string temp = cached + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await File.WriteAllBytesAsync(temp, data, ct);
            File.Move(temp, cached, true);
        }
        finally { File.Delete(temp); }
        return data;
    }
    public async Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers)
    {
        ManifestParser.Validate(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = target + ".csharp-part";
        try
        {
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, true))
            {
                file.SetLength(entry.Size);
                // Batches cap retained raw chunks at eight; large archives never enter memory.
                foreach (var batch in entry.Chunks.Chunk(8))
                {
                    var data = await Task.WhenAll(batch.Select(async ch => (ch.Offset, Bytes: await Fetch(entry, ch, index, providers))));
                    foreach (var part in data)
                    {
                        file.Position = part.Offset;
                        await file.WriteAsync(part.Bytes, ct);
                    }
                }
                await file.FlushAsync(ct);
                file.Flush(true);
            }
            if (Hashes.Digest(temp, ct) != entry.Md5)
                throw new InvalidDataException("重建文件校验失败：" + entry.Name);
            File.Move(temp, target, true);
        }
        finally { File.Delete(temp); }
    }
    void Pool()
    {
        string marker = Paths.Safe(c.SharedDir, layout.PoolMarker);
        if (File.Exists(marker))
        {
            if (Json.Read<PoolMarker>(marker) is not { } owned || owned.Tool is not ("GenshinSharedPool" or "HoYoSharedPool") || owned.GameId != c.GameId)
                throw new IOException("共享池所有权标记不匹配。");
        }
        else
        {
            if (Directory.Exists(c.SharedDir) && Directory.EnumerateFileSystemEntries(c.SharedDir).Any())
                throw new IOException("共享池包含未知内容。");
            Json.Write(marker, new PoolMarker(layout.Legacy ? "GenshinSharedPool" : "HoYoSharedPool", 1, c.GameId));
        }
    }
    string ObjectPath(Entry e) => Paths.Safe(c.SharedDir, "objects/" + e.Md5[..2] + "/" + e.Md5 + ".asset");
    string Publish(string source, Entry e, Hashes hashes)
    {
        string obj = ObjectPath(e);
        if (!hashes.Matches(obj, e))
        {
            if (!hashes.Matches(source, e))
                throw new IOException("共享源校验失败。");
            Native.Link(source, obj);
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
        if (!layout.Legacy)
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
    void Preserve(string root, string stage, Manifest? old, Manifest latest)
    {
        var tracked = (old?.TrackedFiles ?? []).Concat(latest.TrackedFiles).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        tracked.UnionWith(["config.ini", ".genshin-shared-managed.json", ".genshin-auto-global.json", ".genshin-csharp-stage.json", ".hoyo-shared-stage.json"]);
        foreach (string file in Paths.Files(root))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (tracked.Contains(name) || name.StartsWith("chunk/", StringComparison.OrdinalIgnoreCase) || name.StartsWith("staging/", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".csharp-part"))
                continue;
            string dest = Paths.Safe(stage, name);
            if (!File.Exists(dest))
                Native.Copy(file, dest);
        }
    }
    void ValidateTransaction(Transaction t)
    {
        if (!Guid.TryParseExact(t.Id, "N", out _) || t.Items.Count == 0 || t.Items.Count > c.ClientsInOrder.Count || t.Items.Select(x => x.Region).Distinct().Count() != t.Items.Count || t.Items.Any(x => !c.ClientsInOrder.Any(client => client.Info.Id == x.Region)))
            throw new IOException("更新恢复记录无效。");
        foreach (var x in t.Items)
        {
            if (!Paths.Equal(x.Root, ClientRoot(x.Region)) || !Paths.Equal(x.Stage, StagePath(x.Region)) || !Paths.Equal(x.Backup, layout.Backup(t.Id, x.Region)))
                throw new IOException("更新恢复路径不匹配。");
            foreach (var p in new[] { x.Root, x.Stage, x.Backup })
                if (!Paths.Equal(p, Paths.Canonical(p)))
                    throw new IOException("更新目录被链接替换。");
        }
    }
    bool IsNew(string path, Transaction t, string region) => Json.Read<StageMarker>(Path.Combine(path, layout.StageMarker)) is { } m && m.Tool == layout.MarkerTool && m.GameId == c.GameId && m.Transaction == t.Id && m.Region == region;
    public void Recover()
    {
        var t = Json.Read<Transaction>(TransactionFile);
        if (t is null)
            return;
        ValidateTransaction(t);
        if (t.Phase == "committed")
        {
            Cleanup(t);
            return;
        }
        if (t.Phase == "switching")
        {
            emit("正在恢复上次中断的目录切换…");
            // Roll back participating clients. Inspect per-directory transaction markers to
            // handle a crash between rename and journal write, without guessing.
            foreach (var x in t.Items.AsEnumerable().Reverse())
            {
                if (Directory.Exists(x.Root) && IsNew(x.Root, t, x.Region))
                {
                    if (Directory.Exists(x.Stage))
                        throw new IOException("恢复时新目录重复，请保留现场。");
                    Directory.Move(x.Root, x.Stage);
                }
                if (Directory.Exists(x.Backup))
                {
                    if (Directory.Exists(x.Root))
                        throw new IOException("恢复时旧目录重复，请保留现场。");
                    Directory.Move(x.Backup, x.Root);
                }
                if (x.Existed && !Directory.Exists(x.Root))
                    throw new IOException("找不到旧客户端，请保留备份并检查目录。");
            }
            Json.Write(TransactionFile, t with
            {
                Phase = "building"
            });
        }
        else if (t.Phase != "building")
            throw new IOException("未知更新恢复阶段。");
    }
    void Cleanup(Transaction t)
    {
        ValidateTransaction(t);
        foreach (var x in t.Items)
        {
            if (!IsNew(x.Root, t, x.Region))
                throw new IOException("已提交目录标记不匹配，已保留备份。");
            if (Directory.Exists(x.Backup))
                Paths.DeleteTree(x.Backup, c.BackupDir);
        }
        File.Delete(TransactionFile);
    }
    async Task Build(SwitchItem item, Transaction t, IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, Dictionary<(string, int), List<LocalChunk>> index, Dictionary<(string, int), (Entry, Chunk)> providers)
    {
        var latest = metadata[item.Region];
        var files = latest.Files.ToList();
        if (Directory.Exists(item.Stage) && Directory.EnumerateFileSystemEntries(item.Stage).Any() && !IsNew(item.Stage, t, item.Region))
            throw new IOException("暂存目录含其他文件，已停止。");
        if (Directory.Exists(item.Stage))
            Paths.DeleteTree(item.Stage, Path.GetDirectoryName(item.Stage)!);
        Directory.CreateDirectory(item.Stage);
        Json.Write(Path.Combine(item.Stage, layout.StageMarker), new StageMarker(layout.MarkerTool, t.Id, item.Region, c.GameId));
        var peers = metadata.Where(x => x.Key != item.Region).OrderBy(x => x.Key == "cn" ? 0 : 1)
            .Select(x => (Region: x.Key, Files: x.Value.Files.ToDictionary(e => c.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase))).ToArray();
        var sdkNames = (latest.Sdk?.Files ?? []).Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sdkCache = new SdkPackageCache(official, c.CacheDir, c.Game);
        var cnFiles = metadata["cn"].Entries.ToDictionary(x => c.Game.Normalize(x.Name), StringComparer.OrdinalIgnoreCase);
        int i = 0;
        foreach (var e in files)
        {
            Log($"准备{c.Game.Client(item.Region).Name} {++i}/{files.Count}：{e.Name}");
            string dest = Paths.Safe(item.Stage, e.Name), own = Paths.Safe(item.Root, e.Name);
            var matches = peers.Select(p => (p.Region, Entry: Preferred(e, p.Files, c.Game))).Where(p => p.Entry != null).ToArray();
            bool common = c.Game.CanShare(e) && matches.Any(p => c.Game.CanShare(p.Entry!));
            string? source = null;
            if (common && hashes.Matches(ObjectPath(e), e))
                source = ObjectPath(e);
            else if (hashes.Matches(own, e))
                source = own;
            else if (latest.Sdk is { } sdk && sdkNames.Contains(e.Name))
            {
                string cached = sdkCache.FilePath(sdk, e);
                if (!hashes.Matches(cached, e))
                    throw new IOException("SDK 缓存校验失败。");
                source = cached;
            }
            else
            {
                foreach (var peer in matches)
                {
                    var step = t.Items.SingleOrDefault(x => x.Region == peer.Region);
                    foreach (string root in step == null ? c.ClientsInOrder.Where(x => x.Info.Id == peer.Region).Select(x => x.Directory) : new[] { step.Stage, step.Root })
                    {
                        string path = Paths.Safe(root, peer.Entry!.Name);
                        if (hashes.Matches(path, e))
                        { source = path; break; }
                    }
                    if (source != null)
                        break;
                }
            }
            if (source != null)
            {
                if (c.Game.CanShare(e))
                    Native.Link(source, dest);
                else
                    Native.Copy(source, dest);
            }
            else
            {
                var cn = Preferred(e, cnFiles, c.Game);
                var provider = cn != null ? cn with { Name = e.Name } : e;
                await Reconstruct(provider, dest, index, providers);
            }
            if (!hashes.Matches(dest, e))
                throw new IOException("暂存文件校验失败：" + e.Name);
            if (common)
                Native.Link(Publish(dest, e, hashes), dest);
        }
        Preserve(item.Root, item.Stage, Json.Read<Manifest>(MetaPath(item.Region)), latest);
        WriteConfig(item.Root, item.Stage, item.Region, latest.Version, latest.Sdk?.Version);
        if (!layout.Legacy)
            c.Game.WriteAudioRecord(item.Stage, c.Game.Client(item.Region), latest.Files, c.Languages);
    }
    public async Task Update(string? launch = null)
    {
        c.Validate();
        using var guard = Lock(c);
        ClientManagement.EnsureCurrent(c);
        if (c.ClientsInOrder.Count == 0 || (launch != null && c.Management.IsDisabled(launch)))
            throw new IOException("目标客户端已暂停或停止管理，请在“官方卸载”中恢复管理后再检查更新。");
        IdleCheck();
        if (File.Exists(Path.Combine(c.DataDir, "auto-transaction.json")) || (Json.Read<JsonElement?>(Path.Combine(c.DataDir, "state.json")) is { } legacy && legacy.TryGetProperty("reason", out var reason) && reason.GetString() == "committing"))
            throw new IOException("旧版管理器有未完成的更新，请先使用旧版恢复后再接管。");
        Recover();
        Log($"获取{c.ScopeName}官方正式版本及官服下载清单…");
        var metadata = await ReadManifests();
        if (layout.Legacy && metadata.Values.Select(m => m.Version).Distinct().Count() != 1)
            throw new IOException("各服正式版本尚未同步，已保留当前客户端，稍后重试。");
        var sdkCache = new SdkPackageCache(official, c.CacheDir, c.Game);
        foreach (string id in metadata.Keys.ToArray())
            metadata[id] = await sdkCache.Resolve(metadata[id], Log, ct);
        string version = metadata.Values.Select(x => x.Version).Distinct().Count() == 1 ? metadata["cn"].Version : "mixed";
        var verification = new VerificationProgress(Log);
        using var hashes = new Hashes(c.DataDir, layout.HashCacheName, ct, verification.Read);
        Pool();
        bool Valid(ClientInstall client)
        {
            var manifest = metadata[client.Info.Id];
            var files = manifest.Files.ToList();
            verification.Start("核对" + client.Info.Name, files);
            try
            {
                foreach (var e in files)
                {
                    verification.Begin(e);
                    bool matches = hashes.Matches(Paths.Safe(client.Directory, e.Name), e);
                    verification.Complete();
                    if (!matches)
                    {
                        Log($"{client.Info.Name}需要补齐或修复：{e.Name}");
                        return false;
                    }
                }
                return Paths.Version(client.Directory) == manifest.Version && Paths.ConfigValue(client.Directory, "channel") == client.Info.Channel
                    && (manifest.Sdk == null || Paths.ConfigValue(client.Directory, "sdk_version") == manifest.Sdk.Version);
            }
            finally { verification.End(); }
        }
        Log("核对本地资源与官方清单…");
        var readiness = c.ClientsInOrder.ToDictionary(client => client.Info.Id, Valid);
        bool ready = readiness.Values.All(value => value);
        var tx = Json.Read<Transaction>(TransactionFile);
        if (!ready || tx != null)
        {
            string id = tx?.Id ?? Guid.NewGuid().ToString("N");
            var items = c.ClientsInOrder.Where(x => !readiness[x.Info.Id] || tx?.Items.Any(item => item.Region == x.Info.Id) == true).Select(x => new SwitchItem(x.Info.Id, x.Directory, StagePath(x.Info.Id), layout.Backup(id, x.Info.Id), Directory.Exists(x.Directory))).ToList();
            tx = new(id, "building", version, items);
            ValidateTransaction(tx);
            Json.Write(TransactionFile, tx);
            long need = 0;
            foreach (var client in c.ClientsInOrder.Where(client => items.Any(item => item.Region == client.Info.Id)))
            {
                var latest = metadata[client.Info.Id];
                var tracked = (Json.Read<Manifest>(MetaPath(client.Info.Id))?.TrackedFiles ?? []).Concat(latest.TrackedFiles).Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                verification.Start("核对暂存空间 · " + client.Info.Name, latest.Files.ToList());
                try
                {
                    foreach (var e in latest.Files)
                    {
                        verification.Begin(e);
                        if (!hashes.Matches(Paths.Safe(client.Directory, e.Name), e) || !c.Game.CanShare(e))
                            need = checked(need + e.Size);
                        verification.Complete();
                    }
                }
                finally { verification.End(); }
                foreach (var file in Paths.Files(client.Directory))
                    if (!tracked.Contains(Path.GetRelativePath(client.Directory, file).Replace('\\', '/')))
                        need = checked(need + new FileInfo(file).Length);
            }
            if (new DriveInfo(Path.GetPathRoot(c.CacheDir)!).AvailableFreeSpace < need + 2L * 1024 * 1024 * 1024)
                throw new IOException($"暂存空间不足，建议至少留出 {need / 1073741824.0 + 2:F1} GiB。");
            var index = new Dictionary<(string, int), List<LocalChunk>>();
            foreach (var client in c.ClientsInOrder.OrderBy(x => x.Info.Id == "cn" ? 0 : 1))
            {
                var latest = metadata[client.Info.Id];
                AddIndex(index, Json.Read<Manifest>(MetaPath(client.Info.Id)) ?? (Paths.Version(client.Directory) == latest.Version ? latest : null), client.Directory);
            }
            var providers = Providers(metadata["cn"]);
            foreach (var item in items)
            {
                await Build(item, tx, metadata, hashes, index, providers);
                hashes.Save();
                AddIndex(index, metadata[item.Region], item.Stage);
            }
            IdleCheck();
            ct.ThrowIfCancellationRequested();
            tx = tx with { Phase = "switching" };
            Json.Write(TransactionFile, tx);
            Directory.CreateDirectory(c.BackupDir);
            try
            {
                foreach (var item in items)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Root)!);
                    if (Directory.Exists(item.Root))
                        Directory.Move(item.Root, item.Backup);
                    Directory.Move(item.Stage, item.Root);
                }
            }
            catch { Recover(); throw; }
            tx = tx with { Phase = "committed" };
            Json.Write(TransactionFile, tx);
        }
        Log($"整理{c.ScopeName}共享资源关系…");
        var groups = c.ClientsInOrder.SelectMany(client => metadata[client.Info.Id].Files.Where(c.Game.CanShare).Select(entry => (Client: client, Entry: entry)))
            .GroupBy(x => (x.Entry.Md5, x.Entry.Size)).Where(g => g.Select(x => x.Client.Info.Id).Distinct().Count() > 1);
        int shared = 0;
        long bytes = 0, savedBytes = 0;
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var entries = group.ToList();
            var first = entries[0];
            foreach (var entry in entries)
                if (!hashes.Matches(Paths.Safe(entry.Client.Directory, entry.Entry.Name), entry.Entry))
                    throw new IOException("共享文件校验失败。");
            string obj = Publish(Paths.Safe(first.Client.Directory, first.Entry.Name), first.Entry, hashes);
            foreach (var entry in entries)
                Native.Link(obj, Paths.Safe(entry.Client.Directory, entry.Entry.Name));
            shared++;
            bytes += first.Entry.Size;
            savedBytes += (entries.Count - 1) * first.Entry.Size;
        }
        foreach (var client in c.ClientsInOrder)
            Json.Write(MetaPath(client.Info.Id), metadata[client.Info.Id]);
        hashes.Save();
        Json.Write(layout.StateFile, new { game_id = c.GameId, ready = true, version, shared_files = shared, shared_bytes = bytes, saved_bytes = savedBytes, clients = c.ClientsInOrder.Select(x => new { region = x.Info.Id, version = metadata[x.Info.Id].Version, sdk_version = metadata[x.Info.Id].Sdk?.Version }), checked_at = DateTimeOffset.Now });
        if (tx != null)
            Cleanup(tx);
        CollectPool();
        string versionLabel = version == "mixed" ? string.Join("、", c.ClientsInOrder.Select(x => x.Info.Name + " " + metadata[x.Info.Id].Version)) : version;
        Log($"{c.ScopeName}已就绪：{versionLabel}，共用 {shared} 个资源对象（{bytes / 1073741824.0:F2} GiB）。");
        if (launch != null)
            StartGame(launch);
    }
    void CollectPool()
    {
        string root = Path.Combine(c.SharedDir, "objects");
        if (!Directory.Exists(root))
            return;
        foreach (var file in Paths.Files(root))
        {
            ct.ThrowIfCancellationRequested();
            string md5 = Path.GetFileNameWithoutExtension(file);
            if (Path.GetExtension(file) == ".asset" && Hashes.IsDigest(md5) && Path.GetFileName(Path.GetDirectoryName(file)) == md5[..2] && Native.Stat(file).Links == 1)
                Native.DeleteName(file);
        }
    }
    public async Task<object> Probe()
    {
        using var guard = Lock(c);
        ClientManagement.EnsureCurrent(c);
        if (c.ClientsInOrder.Count == 0)
            throw new IOException("没有正在管理的客户端，请先恢复管理。");
        var metadata = await ReadManifests();
        var cn = metadata["cn"];
        var global = metadata.GetValueOrDefault("global");
        var catalog = cn.Entries.ToDictionary(e => c.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase);
        return new
        {
            cn_version = cn.Version,
            game_id = c.GameId,
            global_version = global?.Version,
            cn_files = cn.Entries.Count,
            global_files = global?.Entries.Count,
            common_static_files = global?.Entries.Count(e => c.Game.CanShare(e) && Preferred(e, catalog, c.Game) != null) ?? 0,
            download_source = "cn",
            synchronized = metadata.Values.Select(m => m.Version).Distinct().Count() == 1,
            clients = metadata.Select(x => new { region = x.Key, version = x.Value.Version, files = x.Value.Entries.Count, sdk_version = x.Value.Sdk?.Version })
        };
    }
    async Task<Dictionary<string, Manifest>> ReadManifests()
    {
        var result = new Dictionary<string, Manifest>();
        string cache = Path.Combine(c.DataDir, "manifests");
        foreach (var client in c.ClientsInOrder.Select(x => x.Info).Append(c.Game.Client("cn")).DistinctBy(x => x.Id).OrderBy(x => x.Id == "cn" ? 0 : 1))
        {
            var manifest = await official.Metadata(client.Id, c.Languages, cache, ct);
            if (c.ClientsInOrder.FirstOrDefault(x => x.Info.Id == client.Id) is { } installed)
                manifest = ResourceSelection.Apply(c.Game, client, installed.Directory, manifest);
            if (client.NeedsChannelSdk && manifest.Sdk == null)
                throw new IOException("B服渠道 SDK 清单缺失，已停止。");
            result[client.Id] = manifest;
        }
        return result;
    }
    public object Check(bool full = false)
    {
        using var guard = Lock(c);
        ClientManagement.EnsureCurrent(c);
        var verification = new VerificationProgress(Log);
        using var hashes = new Hashes(c.DataDir, layout.HashCacheName, ct, verification.Read);
        List<object> results = [];
        foreach (var client in c.ClientsInOrder.OrderBy(x => x.Info.Id == "cn" ? 0 : 1))
        {
            var meta = Json.Read<Manifest>(MetaPath(client.Info.Id));
            if (meta == null)
            {
                results.Add(new
                {
                    region = client.Info.Id,
                    version = Paths.Version(client.Directory),
                    status = "尚未建立官方清单，请先检查更新"
                });
                continue;
            }
            int ok = 0;
            List<string> failed = [];
            var files = meta.Files.ToList();
            verification.Start((full ? "完整校验" : "本地检查") + client.Info.Name, files);
            try
            {
                foreach (var e in files)
                {
                    verification.Begin(e);
                    if (hashes.Matches(Paths.Safe(client.Directory, e.Name), e, full))
                        ok++;
                    else
                        failed.Add(e.Name);
                    verification.Complete();
                }
            }
            finally { verification.End(); }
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
            management = c.Management,
            pending_transaction = File.Exists(TransactionFile),
            state = Json.Read<JsonElement?>(layout.StateFile)
        };
    }
    public object Usage()
    {
        using var guard = Lock(c);
        var seen = new HashSet<string>();
        long logical = 0, unique = 0, allocation = 0;
        int files = 0;
        var roots = c.ConfiguredClients.Select(x => x.Directory).Append(c.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var top = roots.Where(p => !roots.Any(q => !Paths.Equal(p, q) && Paths.Inside(p, q))).ToArray();
        foreach (var root in top)
            foreach (var path in Paths.Files(root))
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
            }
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
        ClientManagement.EnsureCurrent(c);
        if (c.Management.Entries.Any(x => x.Phase == "pending"))
            throw new IOException("请先确认或取消官方卸载，再清理缓存。");
        if (File.Exists(TransactionFile) || File.Exists(Path.Combine(c.DataDir, "auto-transaction.json")))
            throw new IOException("有未完成的更新，请先继续更新。");
        long size = 0;
        string dir = Paths.Safe(c.CacheDir, "chunks");
        if (Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(f);
                if (name.Length == 38 && name.EndsWith(".chunk") && Hashes.IsDigest(name[..32]))
                {
                    _ = Paths.Safe(dir, name);
                    size += new FileInfo(f).Length;
                    File.Delete(f);
                }
            }
        return size;
    }
    public void StartGame(string region)
    {
        ct.ThrowIfCancellationRequested();
        ClientManagement.EnsureCurrent(c);
        var client = c.ClientsInOrder.SingleOrDefault(x => x.Info.Id == region) ?? throw new ArgumentException("该客户端尚未配置。", nameof(region));
        string root = client.Directory;
        string name = client.Info.Name;
        Log($"资源已就绪，正在启动{name}；如有 Windows 权限提示，请确认。");
        ProcessLauncher(new ProcessStartInfo(Path.Combine(root, client.Info.Executable)) { WorkingDirectory = root, UseShellExecute = true });
        // Once ShellExecute returns the request has been submitted. This is not
        // a claim that the game has reached its login screen.
        emit($"{name}启动请求已提交。");
    }
    public void Dispose() => official.Dispose();
}
