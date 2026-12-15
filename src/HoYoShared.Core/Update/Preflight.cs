namespace HoYoShared.Core;

internal static class Preflight
{
    internal const long Reserve = 2L * 1024 * 1024 * 1024;

    internal static (string? Id, bool Empty) ClientIdentity(ClientInstall client)
    {
        string path = client.Directory;
        if (!Directory.Exists(path))
        {
            if (File.Exists(path)) throw new IOException("游戏目录已被文件占用：" + path);
            return default;
        }
        string id = Native.Stat(path).Id;
        if (!Directory.EnumerateFileSystemEntries(path).Any()) return (id, true);
        if (!Discovery.IsChannel(path, client.Info, partial: true))
            throw new IOException("现有游戏目录与所选游戏或渠道不匹配，请重新识别：" + path);
        return (id, false);
    }

    public static void Check(Workspace settings, CancellationToken token, Action<string> report)
    {
        token.ThrowIfCancellationRequested();
        if (new DriveInfo(Native.VolumeRoot(settings.CacheDir)).AvailableFreeSpace < Reserve)
            throw new IOException("可用空间不足，请至少腾出 2 GiB 后重试。");
        var folders = settings.Clients.SelectMany(x => new[] { x.Directory, Path.GetDirectoryName(x.Directory)! })
            .Concat([settings.SharedDir, settings.CacheDir, settings.DataDir, settings.BackupDir]);
        var checkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            token.ThrowIfCancellationRequested();
            string parent = folder;
            while (!Directory.Exists(parent)) parent = Path.GetDirectoryName(parent) ?? throw new IOException("找不到可用的更新目录。");
            if (!checkedFolders.Add(parent)) continue;
            report("检查目录权限：" + parent);
            string probe = Paths.Safe(parent, ".hoyo-preflight-" + Guid.NewGuid().ToString("N"));
            string renamed = probe + "-renamed";
            string? owned = null;
            try
            {
                if (Path.Exists(probe) || Path.Exists(renamed)) throw new IOException("检测目录已被占用。");
                Directory.CreateDirectory(probe);
                owned = Native.CleanupId(probe);
                string file = Path.Combine(probe, "source");
                File.WriteAllBytes(file, [1, 2, 3, 4]);
                Native.Link(file, Path.Combine(probe, "linked"));
                Directory.Move(probe, renamed);
                Directory.Move(renamed, probe);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { throw new IOException("无法准备更新目录，请检查文件夹权限和文件占用：" + parent, error); }
            finally
            {
                if (owned != null)
                    foreach (var path in new[] { probe, renamed })
                        if (Directory.Exists(path) && Native.CleanupId(path) == owned) Paths.DeleteTree(path, parent);
            }
        }
        foreach (var client in settings.Clients)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(client.Directory)) Native.CheckRenameAccess(client.Directory);
        }
    }
}
