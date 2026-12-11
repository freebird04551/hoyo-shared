namespace HoYoShared.Core;

internal static class Preflight
{
    internal const long Reserve = 2L * 1024 * 1024 * 1024;

    public static void Check(Settings settings, CancellationToken token, Action<string> report)
    {
        token.ThrowIfCancellationRequested();
        if (new DriveInfo(Native.VolumeRoot(settings.CacheDir)).AvailableFreeSpace < Reserve)
            throw new IOException("可用空间不足，请至少腾出 2 GiB 后重试。");
        var folders = settings.ClientsInOrder.SelectMany(x => new[] { x.Directory, Path.GetDirectoryName(x.Directory)! })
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
            try
            {
                Directory.CreateDirectory(probe);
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
                if (Directory.Exists(probe)) Paths.DeleteTree(probe, parent);
                if (Directory.Exists(renamed)) Paths.DeleteTree(renamed, parent);
            }
        }
        foreach (var client in settings.ClientsInOrder)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(client.Directory)) Native.CheckRenameAccess(client.Directory);
        }
    }
}
