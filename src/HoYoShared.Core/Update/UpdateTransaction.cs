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
    WorkspaceLayout layout => context.Layout;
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
            Recover();
            recovered = true;
            foreach (var client in c.ClientsInOrder)
                originalClients[client.Info.Id] = Preflight.ClientIdentity(client);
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
        if (context.AvailableSpace() < checked(bytes + Preflight.Reserve))
            throw new IOException($"暂存空间不足，建议至少留出 {bytes / 1073741824.0 + 2:F1} GiB。");
    }
    public Task<IReadOnlyList<PatchPlan>> ApplyPatches(Transaction transaction,
        IReadOnlyList<PatchPlan> plans, Hashes hashes, Manifest official)
    {
        var wanted = plans.SelectMany(plan => plan.Changes).Select(chunk => (chunk.Md5, chunk.Size)).ToHashSet();
        var providers = ResourcePreparation.Providers(official, wanted);
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        return patches.Apply(plans, transaction.Id, hashes, resources.Scheduler,
            (entry, chunk, write, token) => resources.Resolver.TransferPatch(entry, chunk, write, index, providers, token),
            () => context.BeforeWrite(true), context.TransactionBoundary, progress, ct);
    }
    void Validate(Transaction t)
    {
        const string invalid = "更新恢复信息无法读取。为保护现有文件，已停止操作，请提供错误日志。";
        if (!Guid.TryParseExact(t.Id, "N", out _) || t.Items is not { Count: > 0 } || t.Items.Count > c.Clients.Count)
            throw new IOException(invalid);
        var remaining = c.Clients.ToDictionary(client => client.Id, client => client.Directory);
        foreach (var x in t.Items)
        {
            if (x?.Region == null || !remaining.Remove(x.Region, out var root)) throw new IOException(invalid);
            string[] paths = [x.Root, x.Stage, x.Backup];
            if (paths.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
                throw new IOException("更新记录中的路径无效，已保留现有文件。");
            if (!Paths.Equal(x.Root, root) || !Paths.Equal(x.Stage, layout.Stage(x.Region))
                || !Paths.Equal(x.Backup, layout.Backup(t.Id, x.Region)))
                throw new IOException("更新记录中的目录与当前设置不一致，请确认资源目录。");
            if (paths.Any(p => File.Exists(p) || Native.IsReparsePoint(p) || !Paths.Equal(p, Paths.Canonical(p))))
                throw new IOException("更新目录的实际位置发生变化，请重新选择游戏目录。");
            if (!x.Existed && Directory.Exists(x.Backup))
                throw new IOException("新安装的客户端不应有备份，已保留现有目录。");
        }
    }
    void ConfirmTransaction(Transaction expected)
    {
        if (Read() is not { } current || current.Id != expected.Id || current.Phase != expected.Phase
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
    public void Recover()
    {
        var t = Read();
        if (t?.Phase == "committed")
        {
            Complete(t);
            return;
        }
        if (t?.Phase == "switching") RollbackDirectories(t);
        patches.Finish(t?.Id, false, context.IdleCheck, context.TransactionBoundary);
    }
    void RollbackDirectories(Transaction t)
    {
        patches.ValidateJournal(t.Id);
        var states = t.Items.ToDictionary(x => x.Region, x => RollbackState(t, x));
        progress.Report("正在恢复上次未完成的更新，请稍候…", true);
        // Roll back participating clients. Inspect per-directory transaction markers to
        // handle a crash between rename and journal write, without guessing.
        foreach (var x in t.Items.AsEnumerable().Reverse())
        {
            // Cancellation can initiate rollback. Only the game process guard may stop it.
            context.IdleCheck();
            progress.Report("恢复目录：" + c.Game.Client(x.Region).Name, true);
            ConfirmTransaction(t);
            var state = RollbackState(t, x);
            if (state != states[x.Region]) throw new IOException("恢复期间目录发生变化，已停止切换。");
            if (state.Switched)
            {
                Native.MoveDirectory(x.Root, x.Stage, x.StageId);
                context.TransactionBoundary("restaged");
            }
            if (state.BackupId != null)
            {
                Native.MoveDirectory(x.Backup, x.Root, state.BackupId);
                context.TransactionBoundary("restored");
            }
        }
        ConfirmTransaction(t);
        ValidateBuilding(t);
        Json.Write(layout.TransactionFile, t with { Phase = "building" }, durable: true);
    }
    bool Prepared(string root, Transaction transaction, SwitchItem item)
    {
        var client = c.Game.Client(item.Region);
        if (Native.DirectoryId(root) != item.StageId || !transaction.OwnsStage(root, item.Region, c.GameId)
            || Native.TryStamp(Paths.Safe(root, client.Executable)) is not { Length: > 0 }
            || !Directory.Exists(Paths.Safe(root, client.DataDirectory))
            || !File.Exists(Paths.Safe(root, "config.ini"))) return false;
        var config = Paths.ReadConfig(root);
        return config.GetValueOrDefault("channel") == client.Channel
            && config.GetValueOrDefault("game_biz") == client.RecordBiz
            && Discovery.MatchesChannel(config, client);
    }
    void ValidateCommitted(Transaction t, Dictionary<string, string?> backups)
    {
        c.EnsureCurrent();
        ConfirmTransaction(t);
        foreach (var x in t.Items)
        {
            if (Native.DirectoryId(x.Stage) != null || !Prepared(x.Root, t, x))
                throw new IOException("无法确认更新后的游戏目录，备份已保留。请提供错误日志。");
            string? id = BackupIdentity(x);
            // A previous process may already have removed some committed backups.
            if (!backups.ContainsKey(x.Backup) && originalClients.ContainsKey(x.Region) && id != x.OriginalId)
                throw new IOException("更新备份在提交后丢失，已停止清理。");
            if (!backups.TryAdd(x.Backup, id) && backups[x.Backup] != id)
                throw new IOException("备份目录在更新期间被替换，已停止清理。");
        }
    }
    public void Complete(Transaction t)
    {
        context.BeforeWrite(true);
        var backups = new Dictionary<string, string?>();
        ValidateCommitted(t, backups);
        patches.Finish(t.Id, true, () => context.BeforeWrite(true), context.TransactionBoundary);
        context.BeforeWrite(true);
        progress.Report("清理本次更新备份…", true);
        foreach (var item in t.Items)
        {
            string backup = item.Backup;
            string? id = backups[backup];
            if (id == null) continue;
            Paths.DeleteTree(backup, c.BackupDir, ct, message => { context.BeforeWrite(); progress.Report(message); }, id,
                () => { context.BeforeWrite(true); ValidateCommitted(t, backups); });
            backups[backup] = null;
            context.TransactionBoundary("backup-removed");
        }
        ValidateCommitted(t, backups);
        File.Delete(layout.TransactionFile);
        progress.Report("本次更新备份已清理。", true);
    }
    void ValidateStage(SwitchItem item, Transaction transaction)
    {
        if (Native.DirectoryId(item.Stage) != item.StageId ||
            Directory.EnumerateFileSystemEntries(item.Stage).Any() && !transaction.OwnsStage(item.Stage, item.Region, c.GameId))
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
        var transaction = Transaction.Read(layout);
        if (transaction != null) Validate(transaction);
        if (transaction?.Phase == "building") ValidateBuilding(transaction);
        return transaction;
    }
    public Transaction Begin(IReadOnlyDictionary<string, bool> readiness, Transaction? previous)
    {
        if (previous != null) ConfirmTransaction(previous);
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
                items.Add(new(region, client.Directory, layout.Stage(region), layout.Backup(id, region), original != null)
                    { OriginalId = original });
            }
        }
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
        Json.Write(layout.TransactionFile, transaction, durable: true);
        context.TransactionBoundary("building");
        return transaction;
    }
    public async Task PrepareClient(SwitchItem item, Transaction transaction, Func<Task> prepare)
    {
        using (Native.HoldDirectory(item.Stage, item.StageId))
        {
            ValidateStage(item, transaction);
            Json.Write(Path.Combine(item.Stage, WorkspaceLayout.StageMarker),
                new StageMarker(WorkspaceLayout.MarkerTool, transaction.Id, item.Region, c.GameId), durable: true);
            await prepare();
        }
        context.TransactionBoundary("prepared");
    }
    public Transaction Commit(Transaction transaction)
    {
        context.BeforeWrite(true);
        c.EnsureCurrent();
        ConfirmTransaction(transaction);
        foreach (var client in c.ClientsInOrder)
            if (Preflight.ClientIdentity(client) != originalClients[client.Info.Id])
                throw new IOException("更新期间游戏目录已变化，已停止切换：" + client.Directory);
        foreach (var item in transaction.Items)
            if (Directory.Exists(item.Backup) || !Prepared(item.Stage, transaction, item))
                throw new IOException("暂存客户端不完整或归属不符，已停止切换。");
        var switching = transaction with { Phase = "switching" };
        var committed = switching with { Phase = "committed" };
        Directory.CreateDirectory(c.BackupDir);
        progress.Report("正在应用已校验的更新，请稍候…", true);
        ConfirmTransaction(transaction);
        Json.Write(layout.TransactionFile, switching, durable: true);
        try
        {
            foreach (var item in switching.Items)
            {
                context.BeforeWrite(true);
                var client = c.ClientsInOrder.Single(x => x.Info.Id == item.Region);
                progress.Report("切换目录：" + client.Info.Name, true);
                c.EnsureCurrent();
                ConfirmTransaction(switching);
                if (Preflight.ClientIdentity(client) != originalClients[item.Region] || Directory.Exists(item.Backup)
                    || !Prepared(item.Stage, switching, item))
                    throw new IOException("切换前游戏目录或暂存目录已变化，已停止操作。");
                Directory.CreateDirectory(Path.GetDirectoryName(item.Root)!);
                if (item.OriginalId != null) Native.MoveDirectory(item.Root, item.Backup, item.OriginalId);
                context.TransactionBoundary("backed-up");
                ct.ThrowIfCancellationRequested();
                if (!Prepared(item.Stage, switching, item))
                    throw new IOException("切换时暂存客户端发生变化，已停止操作。");
                Native.MoveDirectory(item.Stage, item.Root, item.StageId);
                context.TransactionBoundary("switched");
                ct.ThrowIfCancellationRequested();
            }
            c.EnsureCurrent();
            ConfirmTransaction(switching);
            foreach (var item in switching.Items)
                if (Native.DirectoryId(item.Root) != item.StageId || BackupIdentity(item) != item.OriginalId)
                    throw new IOException("提交前目录身份发生变化，已停止操作。");
            Json.Write(layout.TransactionFile, committed, durable: true);
        }
        catch
        {
            // Run handles patch rollback once the directory journal is back in building.
            ConfirmTransaction(switching);
            RollbackDirectories(switching);
            throw;
        }
        context.TransactionBoundary("committed");
        return committed;
    }
    public void Dispose() => patches.Dispose();
}
