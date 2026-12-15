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
                // A committed update keeps its recovery material until every client passes validation.
                if (transaction?.Phase == "committed")
                    patches.Dispose();
                else
                    patches.Finish(transaction?.Id, false, context.IdleCheck, context.TransactionBoundary);
            }
            catch (Exception recovery)
            { throw new IOException("共享资源更新尚未恢复，请保留恢复文件并重新打开管理器完成更新。", new AggregateException(error, recovery)); }
            throw;
        }
        finally { context.Updating = false; }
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
            foreach (var p in paths)
                if (!Paths.Equal(p, Paths.Canonical(p)))
                    throw new IOException("更新目录的实际位置发生变化，请重新选择游戏目录。");
        }
    }
    bool IsNew(string path, Transaction t, string region) =>
        Json.Read<StageMarker>(Paths.Safe(path, WorkspaceLayout.StageMarker)) is { } m
        && m.Tool == WorkspaceLayout.MarkerTool && m.GameId == c.GameId && m.Transaction == t.Id && m.Region == region;
    public void Recover()
    {
        var t = Read();
        if (t is null)
        { patches.Finish(null, false, () => context.IdleCheck()); return; }
        if (t.Phase == "committed")
        {
            Complete(t);
            return;
        }
        if (t.Phase == "switching")
        {
            patches.ValidateJournal(t.Id);
            progress.Report("正在恢复上次未完成的更新，请稍候…", true);
            // Roll back participating clients. Inspect per-directory transaction markers to
            // handle a crash between rename and journal write, without guessing.
            foreach (var x in t.Items.AsEnumerable().Reverse())
            {
                // Cancellation can initiate rollback. Only the game process guard may stop it.
                context.IdleCheck();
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
        patches.Finish(t.Id, false, () => context.IdleCheck(), context.TransactionBoundary);
    }
    bool Prepared(string root, Transaction transaction, string region)
    {
        var client = c.Game.Client(region);
        if (!IsNew(root, transaction, region)
            || Native.TryStamp(Paths.Safe(root, client.Executable)) is not { Length: > 0 }
            || !Directory.Exists(Paths.Safe(root, client.DataDirectory))
            || !File.Exists(Paths.Safe(root, "config.ini"))) return false;
        var config = Paths.ReadConfig(root);
        return config.GetValueOrDefault("channel") == client.Channel
            && config.GetValueOrDefault("game_biz") == client.RecordBiz
            && Discovery.MatchesChannel(config, client);
    }
    public void Complete(Transaction t)
    {
        context.BeforeWrite(true);
        Validate(t);
        foreach (var x in t.Items)
            if (!Prepared(x.Root, t, x.Region))
                throw new IOException("无法确认更新后的游戏目录，备份已保留。请提供错误日志。");
        patches.Finish(t.Id, true, () => context.BeforeWrite(true), context.TransactionBoundary);
        context.BeforeWrite(true);
        progress.Report("清理本次更新备份…", true);
        foreach (var x in t.Items)
        {
            if (Directory.Exists(x.Backup))
                Paths.DeleteTree(x.Backup, c.BackupDir, ct, message => { context.BeforeWrite(); progress.Report(message); });
        }
        File.Delete(layout.TransactionFile);
        progress.Report("本次更新备份已清理。", true);
    }
    void ValidateStage(SwitchItem item, Transaction transaction)
    {
        if (Directory.Exists(item.Stage) && Directory.EnumerateFileSystemEntries(item.Stage).Any() && !IsNew(item.Stage, transaction, item.Region))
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
        Validate(transaction);
        foreach (var client in c.ClientsInOrder)
            if (Preflight.ClientIdentity(client) != originalClients[client.Info.Id])
                throw new IOException("更新期间游戏目录已变化，已停止切换：" + client.Directory);
        foreach (var item in transaction.Items)
            if (!Prepared(item.Stage, transaction, item.Region))
                throw new IOException("暂存客户端不完整或归属不符，已停止切换。");
        var switching = transaction with { Phase = "switching" };
        Json.Write(layout.TransactionFile, switching, durable: true);
        Directory.CreateDirectory(c.BackupDir);
        progress.Report("正在应用已校验的更新，请稍候…", true);
        try
        {
            foreach (var item in switching.Items)
            {
                context.BeforeWrite(true);
                progress.Report("切换目录：" + c.Game.Client(item.Region).Name, true);
                Directory.CreateDirectory(Path.GetDirectoryName(item.Root)!);
                if (Directory.Exists(item.Root)) Directory.Move(item.Root, item.Backup);
                context.TransactionBoundary("backed-up");
                ct.ThrowIfCancellationRequested();
                Directory.Move(item.Stage, item.Root);
                context.TransactionBoundary("switched");
                ct.ThrowIfCancellationRequested();
            }
        }
        catch { Recover(); throw; }
        var committed = switching with { Phase = "committed" };
        Json.Write(layout.TransactionFile, committed, durable: true);
        context.TransactionBoundary("committed");
        return committed;
    }
    public void Dispose() => patches.Dispose();
}
