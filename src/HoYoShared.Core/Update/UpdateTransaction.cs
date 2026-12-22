using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;

namespace HoYoShared.Core;

// Owns the complete write lifetime: lease, preparation, directory commit,
// patch finalization and failure recovery all use the same durable transaction.
internal sealed class UpdateTransaction(WorkspaceContext context, ResourcePreparation resources) : IDisposable
{
    readonly SharedPatches patches = new(context.Workspace);
    readonly Dictionary<string, (string? Id, bool Empty)> originalClients = [];
    Workspace c => context.Workspace;
    CancellationToken ct => context.Token;
    StageProgress progress => context.Progress;
    public async Task<UpdateResult> Run(Func<Task<UpdateResult>> execute)
    {
        c.Validate();
        using var guard = WorkspaceLease.Acquire(c);
        c.EnsureCurrent();
        Library.ValidateOwnership(c);
        bool recovered = false;
        context.Updating = true;
        try
        {
            context.BeforeWrite(true);
            var previous = Read();
            Recover(previous);
            recovered = true;
            List<ClientInstall> installs = [];
            foreach (var client in c.ClientsInOrder)
            {
                string id = client.Info.Id;
                var identity = Preflight.ClientIdentity(client, c.GameId);
                originalClients[id] = identity;
                if ((identity.Id == null || identity.Empty) && previous?.Items.Any(x => x.Region == id) != true)
                    installs.Add(client);
            }
            if (installs.Count > 0 && context.ConfirmInstall != null)
            {
                context.ConfirmInstall(installs);
                context.BeforeWrite(true);
                c.Validate();
                c.EnsureCurrent();
                Library.ValidateOwnership(c);
                ConfirmClients();
            }
            Preflight.Check(c, ct, message => progress.Report(message));
            return await execute();
        }
        catch (Exception error) when (recovered)
        {
            try
            {
                resources.ClearReaders();
                var transaction = Read();
                // Directory recovery must finish before any patch backups can be retired.
                if (transaction?.Phase is "switching" or "committed")
                    patches.Dispose();
                else
                    patches.Finish(transaction?.Id, false, context.IdleCheck, context.TransactionBoundary);
            }
            catch (Exception recovery)
            { throw new IOException("共享资源更新尚未恢复，请保留恢复文件并重新打开管理器完成更新。", new AggregateException(error, recovery)); }
            throw;
        }
        finally { originalClients.Clear(); context.Updating = false; }
    }
    public void CheckSpace(long bytes)
    {
        context.SpaceEstimate(bytes);
        long required = checked(bytes + Preflight.Reserve);
        if (context.AvailableSpace() < required)
            throw new IOException($"暂存空间不足，建议至少留出 {required / 1073741824.0:F1} GiB。");
    }
    public Task<IReadOnlyList<PatchPlan>> ApplyPatches(Transaction transaction,
        IReadOnlyList<PatchPlan> plans, Hashes hashes, Manifest official)
    {
        if (plans.Count == 0) return Task.FromResult(plans);
        var wanted = plans.SelectMany(plan => plan.Changes).Select(chunk => (chunk.Md5, chunk.Size)).ToHashSet();
        var providers = ResourcePreparation.Providers(official, wanted);
        return patches.Apply(plans, transaction.Id, hashes, resources.Scheduler,
            (entry, chunk, write, token) => resources.Resolver.TransferPatch(entry, chunk, write, providers, token),
            () => context.BeforeWrite(true), context.TransactionBoundary, progress, ct);
    }
    void Validate(Transaction t, bool checkJournal = false)
    {
        if (checkJournal)
        {
            c.EnsureCurrent();
            if (Native.TryStat(c.Layout.TransactionFile, confirmPath: true) is not { Links: 1 } file || file.Id != t.FileId)
                throw new IOException("更新期间事务记录发生变化，已停止操作。");
        }
        const string invalid = "更新恢复信息无法读取，已停止操作。请保留备份和恢复记录，反馈此错误提示。";
        if (!Guid.TryParseExact(t.Id, "N", out _) || t.Items is not { Count: > 0 } || t.Items.Count > c.Clients.Count)
            throw new IOException(invalid);
        var remaining = c.Clients.ToDictionary(client => client.Id, client => client.Directory);
        foreach (var x in t.Items)
        {
            if (x?.Region == null || !remaining.Remove(x.Region, out var root)) throw new IOException(invalid);
            string[] paths = [x.Root, x.Stage, x.Backup];
            if (paths.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
                throw new IOException("更新记录中的路径无效，已保留现有文件。");
            if (!Paths.Equal(x.Root, root) || !Paths.Equal(x.Stage, c.Layout.Stage(x.Region))
                || !Paths.Equal(x.Backup, c.Layout.Backup(t.Id, x.Region)))
                throw new IOException("更新记录中的目录与当前设置不一致，请确认资源目录。");
            if (paths.Any(p => File.Exists(p) || Native.IsReparsePoint(p) || !Paths.Equal(p, Paths.Canonical(p))))
                throw new IOException("更新目录的实际位置发生变化，请重新选择游戏目录。");
            if (!x.Existed && Directory.Exists(x.Backup))
                throw new IOException("新安装的客户端不应有备份，已保留现有目录。");
        }
    }
    void ConfirmTransaction(Transaction expected, FileStream? pin = null)
    {
        if (pin != null) Native.ConfirmPrivateFile(pin.SafeFileHandle, c.Layout.TransactionFile, expected.FileId);
        if (Read() is not { } current || current.Id != expected.Id || current.Phase != expected.Phase
            || current.FileId != expected.FileId
            || current.Schema != expected.Schema || current.ProofDigest != expected.ProofDigest
            || !current.Items.SequenceEqual(expected.Items))
            throw new IOException("更新期间事务记录发生变化，已停止操作。");
    }
    static string? BackupIdentity(SwitchItem item)
    {
        string? id = Native.DirectoryId(item.Backup);
        if (id != null && id != item.OriginalId)
            throw new IOException("备份目录与事务中的原目录身份不符，已停止操作。");
        return id;
    }
    (bool Switched, string? BackupId) RollbackState(Transaction t, SwitchItem item)
    {
        string? root = Native.DirectoryId(item.Root), stage = Native.DirectoryId(item.Stage);
        string? backup = BackupIdentity(item);
        bool switched = root == item.StageId;
        // Between the two renames the root is absent. Never infer ownership from a marker alone.
        bool consistent = switched
            ? stage == null && backup == item.OriginalId
            : stage == item.StageId && root == (backup == null ? item.OriginalId : null);
        if (!consistent || !t.OwnsStage(switched ? item.Root : item.Stage, item.Region, c.GameId))
            throw new IOException("恢复时无法确认游戏目录、暂存目录或备份，已停止切换并保留恢复记录。");
        return (switched, backup);
    }
    public void Recover() => Recover(Read());
    void Recover(Transaction? t)
    {
        if (t?.Phase == "committed")
        {
            Complete(t);
            return;
        }
        if (t?.Phase == "switching") RollbackDirectories(t);
        patches.Finish(t?.Id, false, context.IdleCheck, context.TransactionBoundary);
    }
    // A crash may leave any prefix of the prepared manifests already published.
    IEnumerable<Entry> CheckManifest(SwitchItem item, ClientProof proof, ManifestCatalog? catalog = null, List<FileStream>? published = null)
    {
        string pending = c.Layout.PendingManifest(item.Region), installed = c.Layout.Manifest(item.Region);
        using var prepared = Native.TryOpenReadFile(pending);
        string path = prepared == null ? installed : pending;
        using var input = prepared == null ? Json.OpenExisting(installed) ?? throw new IOException("缺少恢复清单：" + installed)
            : new FileStream(prepared, FileAccess.Read);
        string id = Native.ConfirmPrivateFile(input.SafeFileHandle, path, null);
        if (Convert.ToHexStringLower(SHA256.HashData(input)) != proof.ManifestDigest)
            throw new IOException("更新清单已变化，已保留恢复记录：" + path);
        if (catalog == null) input.Position = 0;
        var files = catalog?.Files(item.Region) ?? Manifest.ReadInstalled(input, c.Game.Client(item.Region)).Files;
        if (published == null) return files;
        if (prepared != null)
        {
            if (Directory.Exists(installed)) throw new IOException("清单路径被目录占用：" + installed);
            Native.MovePrivateFile(pending, installed, id, replace: true);
        }
        var pin = File.OpenRead(installed);
        published.Add(pin);
        Native.ConfirmPrivateFile(pin.SafeFileHandle, installed, id);
        context.TransactionBoundary("manifest-published");
        return files;
    }
    void CheckRollback(Transaction t, SwitchItem item, Dictionary<string, Native.FileStamp> verified,
        (bool Switched, string? BackupId)? before = null, Hashes? hashes = null)
    {
        string root = before?.Switched == true ? item.Root : item.Stage;
        string original = before?.BackupId != null ? item.Backup : item.Root;
        using var guard = Native.HoldDirectory(root, item.StageId);
        using var sourceGuard = item.OriginalId == null ? null : Native.HoldDirectory(original, item.OriginalId);
        var proof = t.Proofs?[item.Region];
        var files = proof == null || before == null ? null : CheckManifest(item, proof)
            .ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        foreach (string path in Paths.Files(root))
        {
            string name = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (name == WorkspaceLayout.StageMarker) continue;
            if (proof == null) throw new IOException("旧事务缺少切换前的文件记录，请保留目录并用原版本恢复。");
            bool intact;
            if (files?.GetValueOrDefault(name) is { } entry)
            {
                var stamp = Native.TryStamp(path, confirmPath: true) ?? throw new IOException("恢复时文件已移走：" + path);
                verified.Add(name, stamp);
                intact = stamp.Length == entry.Size && (hashes?.RecoveryDigest(path, stamp) ?? Hashes.Digest(path, ct)) == entry.Md5;
            }
            else if (verified.TryGetValue(name, out var prior))
                intact = Native.TryStamp(path, confirmPath: true) == prior;
            else
            {
                bool config = name.Equals("config.ini", StringComparison.OrdinalIgnoreCase);
                string source = Paths.ReadPath(original, name);
                using var old = item.OriginalId == null ? null : Native.TryOpenReadFile(source);
                string? stamp = old == null ? null : ClientProof.Stamp(old, source);
                using var copy = config ? null : Native.TryOpenReadFile(path);
                string? expected = config
                    ? proof.Originals.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value
                    : proof.Originals.GetValueOrDefault(name);
                intact = config ? stamp == expected && ClientProof.ConfigHash(root) == proof.ConfigDigest
                    : copy != null && stamp + "|" + ClientProof.Stamp(copy, path) == expected;
            }
            if (!intact) throw new IOException("恢复时原件或副本发生变化，请先另存并移出此副本：" + path);
        }
    }
    void RollbackDirectories(Transaction t, Hashes? hashes = null)
    {
        patches.ValidateJournal(t.Id);
        var plan = t.Items.AsEnumerable().Reverse()
            .Select(x => (x, RollbackState(t, x), new Dictionary<string, Native.FileStamp>())).ToArray();
        progress.Report("正在恢复上次未完成的更新，请稍候…", true);
        foreach (var (x, state, verified) in plan)
        {
            progress.Report("恢复目录：" + c.Game.Client(x.Region).Name, true);
            if (RollbackState(t, x) != state) throw new IOException("恢复期间目录发生变化，已停止切换。");
            CheckRollback(t, x, verified, state, hashes);
        }
        // Check the whole group before any rename, then recheck each client at the move.
        foreach (var (x, state, _) in plan)
        {
            // Cancellation can initiate rollback. Only the game process guard may stop it.
            context.IdleCheck();
            ConfirmTransaction(t);
            if (RollbackState(t, x) != state) throw new IOException("恢复期间目录发生变化，已停止切换。");
            if (state.Switched)
            {
                Native.MoveDirectory(x.Root, x.Stage, x.StageId);
                context.TransactionBoundary("restaged");
                ConfirmTransaction(t);
            }
            if (state.BackupId != null)
            {
                Native.MoveDirectory(x.Backup, x.Root, state.BackupId);
                context.TransactionBoundary("restored");
            }
        }
        // Catch late writes before dropping the proofs, without hashing game assets twice.
        foreach (var (x, _, verified) in plan) CheckRollback(t, x, verified);
        ValidateBuilding(t);
        Publish(t, t with { Phase = "building", Proofs = null, ProofDigest = null });
    }
    bool Prepared(string root, Transaction expected, SwitchItem item, Hashes? hashes, bool checkCopies = false)
    {
        var client = c.Game.Client(item.Region);
        // Keep the directory identity stable across all checks of its direct children.
        using var guard = Native.HoldDirectory(root, item.StageId);
        string exe = Paths.ReadPath(root, client.Executable);
        if (!expected.OwnsStage(root, item.Region, c.GameId)
            || Native.TryStamp(exe, confirmPath: true) is not { Length: > 0 } program
            || Native.DirectoryId(Paths.ReadPath(root, client.DataDirectory)) is not { } data
            || Native.TryStamp(Paths.ReadPath(root, "config.ini"), confirmPath: true) == null) return false;
        var config = Paths.ReadConfig(root);
        if (config.GetValueOrDefault("channel") != client.Channel || config.GetValueOrDefault("game_biz") != client.RecordBiz
            || !Discovery.MatchesChannel(config, client)) return false;
        if (expected.Proofs == null) return expected.Schema == 3;
        var proof = expected.Proofs[item.Region];
        if (data != proof.DataId || program.Length != proof.ProgramSize || config.GetValueOrDefault("game_version") != proof.Version
            || ClientProof.ConfigHash(root) != proof.ConfigDigest
            || proof.Patches.Any(p => Native.TryStamp(Paths.Safe(root, p.Key), confirmPath: true)?.Id != p.Value)) return false;
        if (checkCopies)
        {
            void CheckCopy(KeyValuePair<string, string> file)
            {
                ct.ThrowIfCancellationRequested();
                var (name, evidence) = file;
                int split = evidence.IndexOf('|');
                if (split >= 0 && !evidence.AsSpan(split + 1).SequenceEqual(ClientProof.CopyStamp(root, name)))
                    throw new IOException("运行文件副本已变化，已停止提交：" + name);
            }
            var io = resources.Scheduler;
            int degree = proof.Originals.Values.Count(value => value.Contains('|')) < 64 || io.HasSeekPenalty(root)
                ? 1 : Math.Min(io.Policy.Files, io.Policy.Decode);
            if (degree == 1)
                foreach (var file in proof.Originals) CheckCopy(file);
            else
            {
                // Join every reader before releasing the directory guard or starting rollback.
                var options = new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct };
                try { Parallel.ForEach(proof.Originals, options, CheckCopy); }
                catch (AggregateException error)
                {
                    if (error.InnerExceptions is [var single])
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(single);
                    var failures = error.InnerExceptions.Where(e => e is not OperationCanceledException);
                    throw new IOException("运行文件副本复核失败：" + string.Join("；", failures.Select(e => e.Message)), error);
                }
            }
        }
        return hashes == null ? Hashes.Digest(exe, ct) == proof.ProgramMd5
            : hashes.Matches(exe, new Entry { Name = client.Executable, Size = proof.ProgramSize, Md5 = proof.ProgramMd5 });
    }
    void ValidateCommitted(Transaction t, Dictionary<string, string?> backups, Hashes? hashes)
    {
        Validate(t, checkJournal: true);
        foreach (var x in t.Items)
        {
            if (Native.DirectoryId(x.Stage) != null || !Prepared(x.Root, t, x, hashes))
                throw new IOException("无法确认更新后的游戏目录，备份已保留。请保留恢复记录，反馈此错误提示。");
            string? id = BackupIdentity(x);
            if (id != null && !backups.ContainsKey(x.Backup)) Transaction.StageOwner(x.Backup, x.Region, c.GameId);
            // A previous process may already have removed some committed backups.
            if (!backups.ContainsKey(x.Backup) && originalClients.ContainsKey(x.Region) && id != x.OriginalId)
                throw new IOException("更新备份在提交后丢失，已停止清理。");
            if (!backups.TryAdd(x.Backup, id) && backups[x.Backup] != id)
                throw new IOException("备份目录在更新期间被替换，已停止清理。");
        }
    }
    public void Complete(Transaction t, Hashes? hashes = null, ManifestCatalog? catalog = null)
    {
        context.BeforeWrite(true);
        // Pin the checked journal instead of parsing every original filename again for each client.
        using var journal = Json.OpenExisting(c.Layout.TransactionFile) ?? throw new IOException("更新事务记录丢失。");
        ConfirmTransaction(t, journal);
        var backups = new Dictionary<string, string?>();
        ValidateCommitted(t, backups, hashes);
        var published = new List<FileStream>();
        var targets = new Dictionary<string, (Entry Entry, Native.FileStamp Stamp)>(StringComparer.OrdinalIgnoreCase);
        var verification = new VerificationProgress(context.Log);
        bool VerifyRecovered(string path, Entry entry)
        {
            verification.Begin(entry);
            if (Hashes.Digest(path, ct, bytes => verification.Read(entry, bytes)) != entry.Md5) return false;
            verification.Complete(entry);
            return true;
        }
        try
        {
            if (t.Schema >= 5)
                foreach (var item in t.Items)
                {
                    context.BeforeWrite(true);
                    string client = c.Game.Client(item.Region).Name;
                    progress.Report("保存已安装资源清单：" + client, true);
                    var files = CheckManifest(item, t.Proofs![item.Region], catalog, published);
                    var entries = files as IReadOnlyCollection<Entry> ?? files.ToArray();
                    if (hashes == null) verification.Start("复核已提交资源 · " + client, entries);
                    foreach (var entry in entries)
                    {
                        string path = Paths.ReadPath(item.Root, entry.Name);
                        if (Native.TryStamp(path, confirmPath: true) is not { } stamp ||
                            !(hashes?.Matches(path, entry) ?? VerifyRecovered(path, entry)))
                            throw new IOException("已提交的资源校验失败，备份已保留：" + entry.Name);
                        targets.Add(path, (entry, stamp));
                    }
                }
            RetireBackups(t, hashes, backups, targets);
        }
        finally { foreach (var pin in published) pin.Dispose(); }
        journal.Dispose();
        Native.DeleteName(c.Layout.TransactionFile, t.FileId);
        if (t.Schema == Transaction.CurrentSchema) progress.Report("本次更新备份已清理。", true);
    }
    void RetireBackups(Transaction t, Hashes? hashes, Dictionary<string, string?> backups,
        Dictionary<string, (Entry Entry, Native.FileStamp Stamp)> targets)
    {
        patches.Finish(t.Id, true, () => context.BeforeWrite(true), context.TransactionBoundary);
        context.BeforeWrite(true);
        bool cleanup = t.Schema == Transaction.CurrentSchema;
        if (!cleanup) progress.Report("旧事务缺少清理依据，已保留备份：" + c.BackupDir, true);
        var unlinked = new Dictionary<string, string>();
        byte[] streamInfo = new byte[4096];
        Dictionary<string, (string Root, string Name)>? aliases = null;
        void CheckTarget(string path, (Entry Entry, Native.FileStamp Stamp) target, Native.FileStamp? current)
        {
            ct.ThrowIfCancellationRequested();
            if (current == target.Stamp) return;
            // Retiring a pool or backup name can change ChangeTime on every surviving link.
            if (current == null || current.ContentStamp != target.Stamp.ContentStamp ||
                !(hashes?.Matches(path, target.Entry) ?? (Hashes.Digest(path, ct) == target.Entry.Md5)))
                throw new IOException("清理前已提交资源发生变化，已保留备份：" + path);
            targets[path] = (target.Entry, current);
        }
        bool checkedGroup = false;
        void BeforeDelete()
        {
            context.BeforeWrite(true);
            ValidateCommitted(t, backups, hashes);
            if (checkedGroup) return;
            foreach (var (path, target) in targets) CheckTarget(path, target, Native.TryStamp(path, confirmPath: true));
            checkedGroup = true;
        }
        foreach (var item in t.Items)
        {
            string backup = item.Backup;
            string? id = backups[backup];
            if (id == null || !cleanup) continue;
            var proof = t.Proofs![item.Region];
            // Include backups completed on this pass, even if a crash had already removed some files.
            HashSet<string>? removed = null;
            ILookup<string, string>? local = null;
            static string Original(string value)
            {
                int split = value.IndexOf('|');
                return split < 0 ? value : value[..split];
            }
            bool LostAlias(string original, string name)
            {
                removed ??= t.Items.TakeWhile(x => x != item).Where(x => x.OriginalId != null && backups[x.Backup] == null)
                    .SelectMany(x => t.Proofs[x.Region].Originals.Values).Select(Original).ToHashSet();
                if (removed.Contains(original)) return true;
                local ??= proof.Originals.Where(p => !p.Value.StartsWith("id:", StringComparison.Ordinal)
                        || proof.Retired?.ContainsKey(p.Value) == true)
                    .ToLookup(p => Original(p.Value), p => p.Key);
                return local[original].Any(key => !key.Equals(name, StringComparison.OrdinalIgnoreCase)
                    && !Native.IsReparsePoint(Paths.ReadPath(backup, key), out bool exists) && !exists);
            }
            void RetireFile(string path, string fileId, bool shared, SafeFileHandle? inventory)
            {
                string name = path[(backup.Length + 1)..].Replace('\\', '/');
                if (!proof.Originals.TryGetValue(name, out var expected))
                    throw new IOException("备份中有新增文件，请先另存：" + path);
                using var opened = inventory == null ? Native.TryOpenReadFile(path) : null;
                var held = inventory ?? opened ?? throw new IOException("备份文件丢失：" + path);
                if (expected.StartsWith("id:", StringComparison.Ordinal))
                {
                    Native.ConfirmPath(held, path);
                    var stamp = Native.Stamp(held);
                    string live = Path.Join(item.Root, path.AsSpan(backup.Length));
                    bool present = targets.TryGetValue(live, out var asset);
                    bool same = present && asset.Stamp.Id == fileId;
                    if (stamp.Id != fileId || !expected.StartsWith($"id:{fileId}:{stamp.Length}:{stamp.LastWrite}:", StringComparison.Ordinal))
                        throw new IOException("备份文件已被替换或修改，请先另存：" + path);
                    // Only a surviving hard link retains all streams of the original resource.
                    if (!same && Native.NamedStreams(held, streamInfo).Any())
                        throw new IOException("旧资源含附加数据流，请先另存备份：" + path);
                    // A broken link changes the backup's ChangeTime too. Require a verified surviving copy.
                    if (!same && expected != "id:" + stamp.Fingerprint && unlinked.GetValueOrDefault(expected) != stamp.Fingerprint)
                    {
                        string digest = Hashes.Digest(path, ct);
                        if ((!present || digest != asset.Entry.Md5)
                            && (proof.Retired?.GetValueOrDefault(expected) != digest || !LostAlias(expected, name)))
                            throw new IOException("备份内容已变化，请先另存：" + path);
                    }
                    if (inventory != null) return;
                    using var guard = present ? File.OpenHandle(live, FileMode.Open, FileAccess.Read,
                        same ? FileShare.Read | FileShare.Delete : FileShare.Read) : null;
                    if (guard != null)
                    {
                        Native.ConfirmPath(guard, live);
                        CheckTarget(live, asset, Native.Stamp(guard));
                    }
                    if (same)
                    {
                        held.Dispose(); // Close the retiring name before transferring its cache key.
                        if (hashes != null) hashes.RetireBackup(path, fileId, live, guard!);
                        else Native.DeleteName(path, fileId);
                        return;
                    }
                    // A second backup may be the only surviving link to an obsolete resource.
                    if (shared && aliases == null)
                    {
                        aliases = [];
                        foreach (var other in t.Items)
                            foreach (var pair in t.Proofs![other.Region].Originals)
                                if (pair.Value.StartsWith("id:", StringComparison.Ordinal))
                                    aliases[pair.Value] = (other.Backup, pair.Key);
                    }
                    string? alias = shared && aliases!.TryGetValue(expected, out var last) ? Paths.ReadPath(last.Root, last.Name) : null;
                    using var pin = alias == null || Paths.Equal(alias, path) ? null : Native.TryOpenReadFile(alias);
                    if (pin != null)
                    {
                        Native.ConfirmPath(pin, alias!);
                        if (Native.Stamp(pin).Id != fileId) throw new IOException("备份硬链接已被替换：" + alias);
                        held.Dispose();
                    }
                    Native.DeleteName(path, fileId);
                    if (pin != null) unlinked[expected] = Native.Stamp(pin).Fingerprint;
                    return;
                }
                bool config = name.Equals("config.ini", StringComparison.OrdinalIgnoreCase);
                string copy = config ? Paths.Safe(item.Root, name) : Paths.ReadPath(item.Root, name);
                // For runtime files Stamp confirms the final path on the same handle that guards deletion.
                if (!config && (Native.IsReparsePoint(copy) || !Paths.Equal(Paths.Canonical(item.Root), item.Root)))
                    throw new IOException("运行文件路径异常：" + copy);
                using var target = config ? File.OpenHandle(copy, FileMode.Open, FileAccess.Read, FileShare.Read)
                    : Native.TryOpenReadFile(copy, allowRename: false) ?? throw new IOException("运行文件丢失：" + copy);
                string current = ClientProof.Stamp(held, path);
                int split = expected.IndexOf('|');
                bool copyIntact = config ? ClientProof.ConfigHash(item.Root) == proof.ConfigDigest
                    : split > 0 && expected.AsSpan(split + 1).SequenceEqual(ClientProof.Stamp(target, copy));
                if (!copyIntact) throw new IOException("运行文件或配置已变化，请先另存备份：" + path);
                // Older committed updates could have recorded a valid digest after lossy UTF-8 decoding.
                if (config && Paths.ConfigText(copy, out _).AsSpan().Count('\uFFFD')
                    > Paths.ConfigText(path, out _).AsSpan().Count('\uFFFD'))
                    throw new IOException("现用配置存在解码损失，请先另存备份：" + path);
                if (config ? current != expected : !expected.AsSpan(0, split).SequenceEqual(current))
                {
                    var stamp = Native.Stamp(held);
                    string original = Original(expected);
                    bool intact = stamp.Id == fileId && original.StartsWith($"{fileId}:{stamp.Length}:{stamp.LastWrite}:", StringComparison.Ordinal)
                        && LostAlias(original, name)
                        && (config ? proof.Retired?.GetValueOrDefault(original) == ClientProof.ConfigHash(backup, fileId)
                            : SameBytes(held, target, stamp.Length, ct));
                    if (!intact) throw new IOException("备份文件已变化，请先另存备份：" + path);
                }
                foreach (string stream in Native.NamedStreams(held, streamInfo))
                {
                    using var saved = Native.TryOpenReadFile(path + stream, allowRename: false);
                    using var live = Native.TryOpenReadFile(copy + stream, allowRename: false);
                    if (saved == null || live == null || Native.Stamp(saved).Id != fileId
                        || Native.Stamp(live).Id != Native.Stamp(target).Id
                        || !SameBytes(saved, live, RandomAccess.GetLength(saved), ct))
                        throw new IOException("备份附加数据流与现用文件不符，请先另存备份：" + path);
                }
                if (inventory == null) Native.DeleteName(path, fileId);
            }
            progress.Report("核对备份文件：" + c.Game.Client(item.Region).Name, true);
            Paths.DeleteTree(backup, c.BackupDir, ct, message => { context.BeforeWrite(); progress.Report(message); }, id,
                () => { progress.Report("清理本次更新备份…", true); BeforeDelete(); }, RetireFile);
            backups[backup] = null;
            context.TransactionBoundary("backup-removed");
        }
        BeforeDelete();
    }
    static bool SameBytes(SafeFileHandle original, SafeFileHandle copy, long length, CancellationToken token)
    {
        if (RandomAccess.GetLength(copy) != length) return false;
        Span<byte> a = stackalloc byte[32768], b = stackalloc byte[32768];
        for (long offset = 0; offset < length; offset += a.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(a.Length, length - offset);
            if (RandomAccess.Read(original, a[..count], offset) != count || RandomAccess.Read(copy, b[..count], offset) != count
                || !a[..count].SequenceEqual(b[..count])) return false;
        }
        return true;
    }
    bool ValidateStage(SwitchItem item, Transaction transaction)
    {
        if (Native.DirectoryId(item.Stage) == item.StageId)
        {
            if (!Directory.EnumerateFileSystemEntries(item.Stage).Any()) return false;
            if (transaction.OwnsStage(item.Stage, item.Region, c.GameId)) return true;
        }
        throw new IOException("暂存目录已被替换或包含无法识别的文件，已停止操作。");
    }
    void ValidateBuilding(Transaction transaction)
    {
        foreach (var item in transaction.Items)
        {
            if (Native.DirectoryId(item.Root) != item.OriginalId || Native.DirectoryId(item.Backup) != null)
                throw new IOException("原客户端或备份目录发生变化，已保留恢复记录。");
            ValidateStage(item, transaction);
        }
    }
    public Transaction? Read()
    {
        var transaction = Transaction.Read(c.Layout);
        if (transaction != null) Validate(transaction);
        if (transaction?.Phase == "building") ValidateBuilding(transaction);
        return transaction;
    }
    public Transaction Begin(IReadOnlyDictionary<string, bool> readiness, Transaction? previous)
    {
        string id = previous?.Id ?? Guid.NewGuid().ToString("N");
        var items = new List<SwitchItem>();
        foreach (var client in c.ClientsInOrder)
        {
            string region = client.Info.Id;
            var prior = previous?.Items.SingleOrDefault(x => x.Region == region);
            if (prior != null) items.Add(prior);
            else if (!readiness[region])
            {
                string? original = originalClients[region].Id;
                items.Add(new(region, client.Directory, c.Layout.Stage(region), c.Layout.Backup(id, region), original != null)
                    { OriginalId = original });
            }
        }
        if (previous != null) ConfirmTransaction(previous);
        var transaction = new Transaction(id, "building", items);
        Validate(transaction);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.StageId.Length != 0) continue;
            Directory.CreateDirectory(item.Stage);
            string stageId = Native.DirectoryId(item.Stage) ?? throw new IOException("无法确认暂存目录身份。");
            items[i] = item with { StageId = stageId };
        }
        ValidateBuilding(transaction);
        transaction = Publish(previous, transaction);
        context.TransactionBoundary("building");
        return transaction;
    }
    Transaction Publish(Transaction? previous, Transaction next)
    {
        string path = c.Layout.TransactionFile;
        // Keep the old record pinned through serialization and durable flush.
        using var pin = previous == null ? null : Json.OpenExisting(path) ?? throw new IOException("更新事务记录丢失。");
        if (previous != null) ConfirmTransaction(previous, pin);
        Json.WriteAtomic(path, open =>
        {
            var file = open();
            next = next with { FileId = Native.ConfirmPrivateFile(file.SafeFileHandle, file.Name, null) };
            System.Text.Json.JsonSerializer.Serialize(file, next, Json.Options);
        }, durable: true, publish: temp =>
        {
            pin?.Dispose();
            if (previous != null && Native.TryStamp(path, confirmPath: true)?.Id != previous.FileId)
                throw new IOException("发布前事务记录已被替换，已停止操作。");
            File.Move(temp, path, previous != null);
        });
        if (Native.TryStat(path, confirmPath: true) is not { Links: 1 } current || current.Id != next.FileId)
            throw new IOException("发布的事务记录已被替换，已停止操作。");
        return next;
    }
    public void MarkStage(SwitchItem item, Transaction transaction)
    {
        if (ValidateStage(item, transaction)) return;
        Json.Write(Path.Combine(item.Stage, WorkspaceLayout.StageMarker),
            new StageMarker(WorkspaceLayout.MarkerTool, transaction.Id, item.Region, c.GameId), durable: true);
    }
    void ConfirmClients()
    {
        foreach (var client in c.ClientsInOrder)
            if (Preflight.ClientIdentity(client, c.GameId) != originalClients[client.Info.Id])
                throw new IOException("更新期间游戏目录已变化，已停止操作：" + client.Directory);
    }
    public Transaction Commit(Transaction transaction, Dictionary<string, ClientProof> proofs, Hashes hashes)
    {
        context.BeforeWrite(true);
        c.EnsureCurrent();
        ConfirmTransaction(transaction);
        ConfirmClients();
        var committed = transaction with { Phase = "committed", Proofs = proofs, ProofDigest = CatalogSignatures.Digest(proofs) };
        foreach (var item in transaction.Items)
            if (Directory.Exists(item.Backup) || !Prepared(item.Stage, committed, item, hashes, checkCopies: true))
                throw new IOException("暂存客户端不完整或归属不符，已停止切换。");
        Directory.CreateDirectory(c.BackupDir);
        progress.Report("正在应用已校验的更新，请稍候…", true);
        var switching = Publish(transaction, committed with { Phase = "switching" });
        try
        {
            using var journal = Json.OpenExisting(c.Layout.TransactionFile) ?? throw new IOException("更新事务记录丢失。");
            ConfirmTransaction(switching, journal);
            foreach (var item in switching.Items)
            {
                context.BeforeWrite(true);
                var client = c.ClientsInOrder.Single(x => x.Info.Id == item.Region);
                progress.Report("切换目录：" + client.Info.Name, true);
                Validate(switching, checkJournal: true);
                if (Preflight.ClientIdentity(client, c.GameId) != originalClients[item.Region] || Directory.Exists(item.Backup)
                    || !Prepared(item.Stage, committed, item, hashes))
                    throw new IOException("切换前游戏目录或暂存目录已变化，已停止操作。");
                Directory.CreateDirectory(Path.GetDirectoryName(item.Root)!);
                if (item.OriginalId != null) Native.MoveDirectory(item.Root, item.Backup, item.OriginalId);
                context.TransactionBoundary("backed-up");
                ct.ThrowIfCancellationRequested();
                if (!Prepared(item.Stage, committed, item, hashes, checkCopies: true))
                    throw new IOException("切换时暂存客户端发生变化，已停止操作。");
                Native.MoveDirectory(item.Stage, item.Root, item.StageId);
                context.TransactionBoundary("switched");
                ct.ThrowIfCancellationRequested();
            }
            Validate(switching, checkJournal: true);
            foreach (var item in switching.Items)
                if (!Prepared(item.Root, committed, item, hashes, checkCopies: true) || BackupIdentity(item) != item.OriginalId)
                    throw new IOException("提交前目录身份发生变化，已停止操作。");
            journal.Dispose();
            committed = Publish(switching, committed);
        }
        catch
        {
            // Run handles patch rollback once the directory journal is back in building.
            ConfirmTransaction(switching);
            RollbackDirectories(switching, hashes);
            throw;
        }
        context.TransactionBoundary("committed");
        return committed;
    }
    public void Dispose() => patches.Dispose();
}
