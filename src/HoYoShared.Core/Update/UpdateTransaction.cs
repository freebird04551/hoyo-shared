namespace HoYoShared.Core;

internal sealed class UpdateTransaction(WorkspaceContext context)
{
    Workspace c => context.Workspace;
    readonly Dictionary<string, ((string? Id, bool Empty) Directory, string? Version)> original = [];
    public string? InitialVersion(string id) => original[id].Version;
    Transaction? pending;
    Dictionary<Native.FileStamp, string>? blockChecks;
    internal HashSet<(string Id, string Name)> Probes { get; } = [];

    public async Task<UpdateResult> Run(Func<Task<UpdateResult>> execute)
    {
        c.Validate();
        using var guard = WorkspaceLease.Acquire(c);
        Library.EnsureCurrentOwner(c);
        context.Updating = true;
        try
        {
            context.BeforeWrite(true);
            pending = Transaction.Read(c.Layout);
            if (pending != null) Validate(pending);
            List<ClientInstall>? installs = null;
            foreach (var client in c.ClientsInOrder)
            {
                var identity = Preflight.ClientIdentity(client, Pending, out var version);
                original[client.Info.Id] = (identity, version);
                if (!Pending && (identity.Id == null || identity.Empty)) (installs ??= []).Add(client);
            }
            if (installs != null && context.ConfirmInstall is { } confirm)
            {
                confirm(installs);
                ConfirmClients();
            }
            Preflight.CheckSpace(context.FreeSpace(), 0, reclaim: required => Reclaim(required));
            Preflight.Check(c, context.Token, context.Progress.Report, Probes);
            return await execute();
        }
        catch (Preflight.Shortage error)
        {
            context.Progress.Notice(error.Message + " 正在核对可清理的下载缓存…");
            try
            {
                long bytes = CacheMaintenance.Reclaimable(c, context.Token, blockChecks);
                string size = bytes < 1048576 ? $"{bytes / 1024.0:F0} KiB" : $"{bytes / 1048576.0:F1} MiB";
                error.Hint = bytes > 0 ? $" 已校验的下载块约占 {size}，可点击“清理下载缓存”，之后可能需要重新下载。"
                    : " 未发现可释放空间的已校验下载块。";
            }
            catch (Exception e) when (Paths.IsFileError(e)) { /* Keep the original shortage. */ }
            throw;
        }
        finally { blockChecks = null; Probes.Clear(); original.Clear(); pending = null; context.Updating = false; }
    }

    internal long Reclaim(long required, IEnumerable<Manifest>? manifests = null)
    {
        if (manifests == null && Pending) return context.FreeSpace();
        if (Pending) Confirm();
        else ConfirmClients();
        long free = 0;
        CacheMaintenance.Run(c, manifests ?? [], false, context.Token, context.ReportCleanup,
            blockChecks ??= [], () => (free = context.FreeSpace()) >= required, installedVersion: manifests == null ? InitialVersion : null);
        return free >= required ? free : context.FreeSpace();
    }

    void ConfirmClients()
    {
        context.BeforeWrite(true);
        c.Validate();
        Library.EnsureCurrentOwner(c);
        foreach (var client in c.ClientsInOrder)
            if (Preflight.ClientIdentity(client, Pending, out _) != original[client.Info.Id].Directory)
                throw new IOException("更新期间游戏目录已变化，已停止操作：" + client.Directory);
    }

    void Validate(Transaction record)
    {
        if (record.GameId != c.GameId || record.Directories.Count != c.Clients.Count ||
            c.Clients.Any(x => !record.Directories.TryGetValue(x.Id, out string? id) || Native.DirectoryId(x.Directory) != id))
            throw new IOException("游戏目录与未完成的更新记录不符，请检查目录后重试。");
    }

    public bool Pending => pending != null;
    public void Begin()
    {
        ConfirmClients();
        if (pending != null) { Confirm(); return; }
        var ids = new Dictionary<string, string>();
        foreach (var client in c.Clients)
        {
            var id = original[client.Id].Directory.Id;
            if (id == null)
            {
                Directory.CreateDirectory(client.Directory);
                if (Directory.EnumerateFileSystemEntries(client.Directory).Any())
                    throw new IOException("安装目录已被占用：" + client.Directory);
                id = Native.DirectoryId(client.Directory) ?? throw new IOException("安装目录已移动。");
            }
            ids.Add(client.Id, id);
        }
        var record = new Transaction(c.GameId, ids);
        Json.WriteAtomic(c.Layout.TransactionFile, open =>
        {
            var output = open();
            record = record with { FileId = Native.ConfirmPrivateFile(output.SafeFileHandle, output.Name) };
            JsonSerializer.Serialize(output, record, Json.Options);
        }, durable: true, context.Token, overwrite: false);
        pending = record;
        Confirm();
        context.TransactionBoundary("building");
    }

    public void Confirm()
    {
        context.BeforeWrite(true);
        c.EnsureCurrent();
        if (Transaction.Read(c.Layout) is not { } current || current.FileId != pending?.FileId)
            throw new IOException("更新记录已变化，请检查资源目录。");
        Validate(current);
        Validate(pending!);
    }

    public SafeFileHandle Hold(ClientPath client) =>
        Native.HoldDirectory(client.Directory, pending!.Directories[client.Id]);

    public void Complete()
    {
        if (pending == null) return;
        Confirm();
        Native.DeleteName(c.Layout.TransactionFile, pending.FileId);
        pending = null;
    }
}
