namespace HoYoShared.Core;

// Owns the complete write lifetime: lease, preparation, directory commit,
// patch finalization and failure recovery all use the same durable transaction.
internal sealed class UpdateTransaction(WorkspaceContext context, ResourcePreparation resources) : IDisposable
{
    readonly SharedPatches patches = new(context.Workspace);
    readonly Dictionary<string, string?> originalClients = [];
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
        if (!Guid.TryParseExact(t.Id, "N", out _) || t.Items is not { Count: > 0 } || t.Items.Count > c.Clients.Count || t.Items.Any(x => x == null) || t.Items.Select(x => x.Region).Distinct().Count() != t.Items.Count || t.Items.Any(x => !c.Clients.Any(client => client.Id == x.Region)))
            throw new IOException("更新恢复信息无法读取。为保护现有文件，已停止操作，请提供错误日志。");
        foreach (var x in t.Items)
        {
            string[] paths = [x.Root, x.Stage, x.Backup];
            if (paths.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
                throw new IOException("更新记录中的路径无效，已保留现有文件。");
            if (!Paths.Equal(x.Root, c.ClientDirectory(x.Region)) || !Paths.Equal(x.Stage, layout.Stage(x.Region)) || !Paths.Equal(x.Backup, layout.Backup(t.Id, x.Region)))
                throw new IOException("更新记录中的目录与当前设置不一致，请确认资源目录。");
            ValidatePaths(x);
        }
    }
    static void ValidatePaths(SwitchItem item)
    {
        foreach (var path in new[] { item.Root, item.Stage, item.Backup })
            if (File.Exists(path) || Native.IsReparsePoint(path) || !Paths.Equal(path, Paths.Canonical(path)))
                throw new IOException("更新目录的实际位置发生变化，请重新选择游戏目录。");
        if (!item.Existed && Directory.Exists(item.Backup))
            throw new IOException("新安装的客户端不应有备份，已保留现有目录。");
    }
    void ConfirmTransaction(Transaction expected)
    {
        if (Read() is not { } current || current.Id != expected.Id || current.Phase != expected.Phase
            || !current.Items.SequenceEqual(expected.Items))
            throw new IOException("更新期间事务记录发生变化，已停止操作。");
    }
    string? BackupIdentity(SwitchItem item, bool committed)
    {
        string? id = Directory.Exists(item.Backup) ? Native.CleanupId(item.Backup) : null;
        if ((committed || id != null) && originalClients.TryGetValue(item.Region, out var original)
            && original != id && original != id + ":empty")
            throw new IOException("备份与原客户端目录不匹配，已停止操作。");
        return id;
    }
    (bool Switched, string? BackupId) RollbackState(Transaction t, SwitchItem item)
    {
        ValidatePaths(item);
        bool root = Directory.Exists(item.Root), stage = Directory.Exists(item.Stage);
        string? backup = BackupIdentity(item, committed: false);
        bool switched = root && t.OwnsStage(item.Root, item.Region, c.GameId);
        // The new client must be in exactly one place. The old one, if any, must also be accounted for.
        bool originalAtRoot = root && !switched;
        if (switched == stage || stage && !t.OwnsStage(item.Stage, item.Region, c.GameId)
            || originalAtRoot != (item.Existed && backup == null))
            throw new IOException("恢复时无法确认游戏目录、暂存目录或备份，已停止切换并保留恢复记录。");
        return (switched, backup);
    }
    public void Recover()
    {
        var t = Read();
        if (t is null)
        { patches.Finish(null, false, context.IdleCheck); return; }
        if (t.Phase == "committed")
        {
            Complete(t);
            return;
        }
        if (t.Phase == "switching")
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
                if (state.Switched) Directory.Move(x.Root, x.Stage);
                if (state.BackupId != null) Directory.Move(x.Backup, x.Root);
            }
            Json.Write(layout.TransactionFile, t with
            {
                Phase = "building"
            }, durable: true);
        }
        patches.Finish(t.Id, false, context.IdleCheck, context.TransactionBoundary);
    }
    bool Prepared(string root, Transaction transaction, string region)
    {
        var client = c.Game.Client(region);
        if (!transaction.OwnsStage(root, region, c.GameId)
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
            if (!Prepared(x.Root, t, x.Region))
                throw new IOException("无法确认更新后的游戏目录，备份已保留。请提供错误日志。");
            string? id = BackupIdentity(x, committed: true);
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
        ValidateCommitted(t, backups);
        foreach (var (backup, id) in backups)
        {
            if (id == null) continue;
            if (Native.CleanupId(backup) != id) throw new IOException("备份目录已变化，已停止清理。");
            Paths.DeleteTree(backup, c.BackupDir, ct, message => { context.BeforeWrite(); progress.Report(message); });
        }
        ConfirmTransaction(t);
        File.Delete(layout.TransactionFile);
        progress.Report("本次更新备份已清理。", true);
    }
    void ValidateStage(SwitchItem item, Transaction transaction)
    {
        if (Directory.Exists(item.Stage) && Directory.EnumerateFileSystemEntries(item.Stage).Any()
            && !transaction.OwnsStage(item.Stage, item.Region, c.GameId))
            throw new IOException("更新缓存中包含无法识别的文件，已停止操作以保护现有文件。");
    }
    public Transaction? Read()
    {
        var transaction = Transaction.Read(layout);
        if (transaction != null) Validate(transaction);
        return transaction;
    }
    public Transaction Create(IReadOnlyDictionary<string, bool> readiness, Transaction? previous)
    {
        string id = previous?.Id ?? Guid.NewGuid().ToString("N");
        var items = c.ClientsInOrder.Where(x => !readiness[x.Info.Id] || previous?.Items.Any(item => item.Region == x.Info.Id) == true)
            .Select(x => new SwitchItem(x.Info.Id, x.Directory, layout.Stage(x.Info.Id), layout.Backup(id, x.Info.Id), Directory.Exists(x.Directory))).ToList();
        return new(id, "building", items);
    }
    public void Begin(Transaction transaction)
    {
        Validate(transaction);
        if (transaction.Items.Any(x => Directory.Exists(x.Backup)))
            throw new IOException("更新备份目录已被占用，已停止操作。");
        Json.Write(layout.TransactionFile, transaction, durable: true);
        context.TransactionBoundary("building");
        foreach (var item in transaction.Items) ValidateStage(item, transaction);
    }
    public async Task PrepareClient(SwitchItem item, Transaction transaction, Func<Task> prepare)
    {
        ValidateStage(item, transaction);
        Directory.CreateDirectory(item.Stage);
        Json.Write(Path.Combine(item.Stage, WorkspaceLayout.StageMarker),
            new StageMarker(WorkspaceLayout.MarkerTool, transaction.Id, item.Region, c.GameId), durable: true);
        await prepare();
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
            if (Directory.Exists(item.Backup) || !Prepared(item.Stage, transaction, item.Region))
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
                progress.Report("切换目录：" + c.Game.Client(item.Region).Name, true);
                c.EnsureCurrent();
                ConfirmTransaction(switching);
                var client = c.ClientsInOrder.Single(x => x.Info.Id == item.Region);
                if (Preflight.ClientIdentity(client) != originalClients[item.Region] || Directory.Exists(item.Backup)
                    || !Prepared(item.Stage, switching, item.Region))
                    throw new IOException("切换前游戏目录或暂存目录已变化，已停止操作。");
                Directory.CreateDirectory(Path.GetDirectoryName(item.Root)!);
                if (item.Existed) Directory.Move(item.Root, item.Backup);
                context.TransactionBoundary("backed-up");
                ct.ThrowIfCancellationRequested();
                if (!Prepared(item.Stage, switching, item.Region))
                    throw new IOException("切换时暂存客户端发生变化，已停止操作。");
                Directory.Move(item.Stage, item.Root);
                context.TransactionBoundary("switched");
                ct.ThrowIfCancellationRequested();
            }
            c.EnsureCurrent();
            ConfirmTransaction(switching);
            Json.Write(layout.TransactionFile, committed, durable: true);
        }
        catch { ConfirmTransaction(switching); Recover(); throw; }
        context.TransactionBoundary("committed");
        return committed;
    }
    public void Dispose() => patches.Dispose();
}
