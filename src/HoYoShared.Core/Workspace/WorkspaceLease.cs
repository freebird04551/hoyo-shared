using System.Security.Cryptography;
using System.Text;

namespace HoYoShared.Core;

internal sealed class WorkspaceLease : IDisposable
{
    readonly List<FileStream> handles = [];
    internal static string DirectoryPath => Path.Combine(Library.DirectoryPath, "locks");

    public static WorkspaceLease Acquire(Workspace settings)
    {
        var lease = new WorkspaceLease();
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var paths = settings.Clients.Select(x => x.Directory).Concat([settings.Root, settings.SharedDir, settings.CacheDir, settings.BackupDir, settings.DataDir]);
            var keys = paths.Select(path => Paths.Canonical(path).TrimEnd('\\').ToUpperInvariant())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            foreach (string path in keys)
            {
                string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
                lease.handles.Add(new FileStream(Path.Combine(DirectoryPath, key + ".lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
            }
            return lease;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            lease.Dispose();
            throw new IOException("另一个窗口正在处理相同的游戏或资源目录，请等待完成后重试。", error);
        }
        catch { lease.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var handle in handles.AsEnumerable().Reverse()) handle.Dispose();
        handles.Clear();
    }
}
