namespace HoYoShared.Core;

internal static class Preflight
{
    internal const long Reserve = 64L * 1024 * 1024;
    internal const long ManifestPlanningThreshold = 4 * Reserve;
    internal static long Allocated(long bytes, long unit) => bytes == 0 ? 0 : checked((1 + (bytes - 1) / unit) * unit);

    internal static (string? Id, bool Empty) ClientIdentity(ClientInstall client, bool resuming, out string? version)
    {
        version = null;
        string path = client.Directory;
        if (Native.DirectoryId(path) is not { } id) return default;
        if (!Directory.EnumerateFileSystemEntries(path).Any()) return (id, true);
        if (resuming && !File.Exists(Path.Combine(path, "config.ini"))) return (id, false);
        version = Discovery.ChannelVersion(path, client.Info, partial: true)
            ?? throw new IOException("现有游戏目录与所选游戏或渠道不匹配，请重新识别：" + path);
        return (id, false);
    }

    internal static long AvailableSpace(string path) => new DriveInfo(Native.VolumeRoot(path)).AvailableFreeSpace;
    internal static long Required(long bytes, long journal = 0) => checked(bytes + journal + Reserve);
    internal sealed class Shortage(string message) : IOException(message)
    {
        public string Hint { get; set; } = "";
        public override string Message => base.Message + Hint;
    }
    internal static long SerialRequired(long bytes, long journal) => checked(bytes + Math.Max(Reserve, journal));
    internal static void CheckSpace(long free, long bytes, long journal = 0, Func<long, long>? reclaim = null)
    {
        // A single writer may use the reserve for its journal. Parallel writers budget each one separately.
        long required = SerialRequired(bytes, journal);
        if (free < required && reclaim != null) free = reclaim(required);
        if (free < required)
            throw new Shortage($"磁盘空间不足，计入 {Reserve >> 20} MiB 预留后还需腾出 {Math.Ceiling((required - free) / 1048576.0):F0} MiB，再点击“检查并更新”继续。");
    }

    public static void Check(Workspace settings, CancellationToken token, Action<string> report, HashSet<(string Id, string Name)>? probes = null)
    {
        token.ThrowIfCancellationRequested();
        var folders = settings.Clients.SelectMany(x => new[] { x.Directory, Path.GetDirectoryName(x.Directory)! })
            .Concat(settings.Layout.ManagedDirectories);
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
                owned = Native.DirectoryId(probe) ?? throw new IOException("检测目录已丢失。");
                string file = Path.Combine(probe, "source");
                File.WriteAllBytes(file, [1, 2, 3, 4]);
                Native.Link(file, Path.Combine(probe, "linked"));
                Native.MoveDirectory(probe, renamed, owned);
                Native.MoveDirectory(renamed, probe, owned);
            }
            catch (Exception error) when (Paths.IsFileError(error))
            { throw new IOException("无法准备更新目录，请检查文件夹权限和文件占用：" + parent, error); }
            finally
            {
                if (owned != null)
                    foreach (var path in new[] { probe, renamed })
                        if (Native.DirectoryId(path) == owned)
                        {
                            Paths.DeleteTree(path, parent, default, null, owned);
                            // Only a successfully removed probe of this exact identity can be ignored.
                            probes?.Add((owned, Path.GetFileName(probe)));
                            probes?.Add((owned, Path.GetFileName(renamed)));
                        }
            }
        }
    }
}
