using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HoYoShared.Core;

public static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    struct Info
    {
        public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Standard
    {
        public long Allocation, Length; public uint Links; public byte Delete, Directory;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Identity
    {
        public ulong Volume, Low, High;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Compression
    {
        public long Size; public ushort Format; public byte Unit, Chunk, Cluster, R0, R1, R2;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct RenameInfo
    {
        public uint Flags; public IntPtr Root; public uint Length; public char Name;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle h, out Info info);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, out Standard info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, out Identity info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, out Compression info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle h, int type, ref uint info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle h, int type, IntPtr info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, System.Text.StringBuilder s, uint count, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateHardLinkW(string target, string source, IntPtr security);
    delegate uint CopyProgress(long size, long transferred, long streamSize, long streamTransferred, uint stream, uint reason, IntPtr source, IntPtr target, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CopyFileExW(string source, string target, CopyProgress progress, IntPtr data, ref int cancel, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumeInformationW(string path, System.Text.StringBuilder? name, uint count, out uint serial, out uint max, out uint flags, System.Text.StringBuilder format, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumePathNameW(string path, System.Text.StringBuilder output, uint length);
    static SafeFileHandle Open(string p, uint access = 0, uint flags = 0x02000000, uint share = 7)
    {
        OperationMetrics.Active.Value?.Opened();
        // CreateFileW does not inherit the runtime's long-path handling.
        if (p.Length >= 248 && !p.StartsWith(@"\\?\"))
        {
            string full = Path.GetFullPath(p);
            p = full.StartsWith(@"\\") ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        }
        var h = CreateFileW(p, access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (h.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), p);
        return h;
    }
    internal static void CheckRenameAccess(string path)
    {
        try
        {
            using var handle = Open(path, 0x10000, 0x02200000);
            DirectoryId(handle, path);
        }
        catch (Win32Exception error)
        { throw new Win32Exception(error.NativeErrorCode, "无法切换游戏目录，请检查权限和文件占用：" + path); }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFileAttributesW(string path);
    internal static bool IsReparsePoint(string path)
    {
        OperationMetrics.Active.Value?.Metadata();
        uint attributes = GetFileAttributesW(path);
        if (attributes != uint.MaxValue) return (attributes & (uint)FileAttributes.ReparsePoint) != 0;
        if (Marshal.GetLastWin32Error() is 2 or 3) return false;
        // Let the runtime handle extended paths or surface an access error.
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
    public static string FinalPath(string p)
    {
        using var h = Open(p);
        return FinalPath(h);
    }
    internal static void ConfirmPath(SafeFileHandle handle, string expected)
    {
        if (!Paths.Equal(FinalPath(handle), expected))
            throw new IOException("文件实际路径发生变化：" + expected);
    }
    static string FinalPath(SafeFileHandle h)
    {
        var b = new System.Text.StringBuilder(256);
        while (true)
        {
            OperationMetrics.Active.Value?.Metadata();
            uint length = GetFinalPathNameByHandleW(h, b, (uint)b.Capacity, 0);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (length < b.Capacity) break;
            b.EnsureCapacity(checked((int)length + 1));
        }
        string s = b.ToString();
        return s.StartsWith("\\\\?\\UNC\\") ? "\\\\" + s[8..] : s.StartsWith("\\\\?\\") ? s[4..] : s;
    }
    public static string VolumeRoot(string p)
    {
        while (!Directory.Exists(p))
            p = Path.GetDirectoryName(p) ?? throw new IOException("找不到分区。");
        var b = new System.Text.StringBuilder(32768);
        if (!GetVolumePathNameW(p, b, (uint)b.Capacity))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return b.ToString();
    }
    public static (uint Serial, string Format) Volume(string p)
    {
        var f = new System.Text.StringBuilder(64);
        if (!GetVolumeInformationW(VolumeRoot(p), null, 0, out var serial, out _, out _, f, 64))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (serial, f.ToString());
    }
    public sealed record FileInfo(string Id, string Fingerprint, long Length, long Allocation, uint Links);
    internal static SafeFileHandle OpenReadFile(string path)
    {
        OperationMetrics.Active.Value?.Opened();
        var handle = CreateFileW(path, 0x80000000, 5, IntPtr.Zero, 3, 0x08200000, IntPtr.Zero);
        if (handle.IsInvalid) { int code = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(code, path); }
        return handle;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BasicInfo { public long Creation, Access, Write, Change; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, uint size);
    static long ChangeTime(SafeFileHandle file)
    {
        if (!GetFileInformationByHandleEx(file, 0, out BasicInfo info, (uint)Marshal.SizeOf<BasicInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return info.Change;
    }
    internal sealed record FileStamp(string Id, string ContentStamp, long Length, long Change)
    {
        // The persistent cache must also notice writes that restored LastWriteTime.
        public string Fingerprint => $"{ContentStamp}:{Change}";
    }
    internal static FileStamp Stamp(SafeFileHandle handle) => Stamp(handle, RegularFile(handle));
    internal static FileInfo Stat(SafeFileHandle handle) => Stat(handle, RegularFile(handle));
    internal static string ConfirmPrivateFile(SafeFileHandle handle, string path, string? expectedId)
    {
        ConfirmPath(handle, path);
        var info = RegularFile(handle);
        string id = PhysicalId(handle);
        if (info.Links != 1 || expectedId != null && id != expectedId)
            throw new IOException("重建缓存已被替换或存在硬链接：" + path);
        return id;
    }
    static Info ReadInfo(SafeFileHandle handle, string? path = null)
    {
        OperationMetrics.Active.Value?.Metadata();
        if (GetFileInformationByHandle(handle, out var info)) return info;
        int code = Marshal.GetLastWin32Error();
        throw path == null ? new Win32Exception(code) : new Win32Exception(code, path);
    }
    static Info RegularFile(SafeFileHandle handle)
    {
        var info = ReadInfo(handle);
        if ((info.Attributes & 0x410) != 0) throw new IOException("校验对象必须是普通文件。");
        return info;
    }
    public static FileInfo Stat(string p)
    {
        using var h = Open(p);
        return Stat(h, ReadInfo(h, p));
    }
    internal static FileInfo? TryStat(string p) => Query(p, Stat);
    internal static FileStamp? TryStamp(string path, bool confirmPath = false) => Query(path, Stamp, confirmPath);
    static T? Query<T>(string p, Func<SafeFileHandle, Info, T> read, bool confirmPath = false) where T : class
    {
        // Query existence and identity together; only missing files are optional.
        OperationMetrics.Active.Value?.Opened();
        using var h = CreateFileW(p, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int code = Marshal.GetLastWin32Error();
            if (code is 2 or 3) return null;
            throw new Win32Exception(code, p);
        }
        var i = ReadInfo(h, p);
        if ((i.Attributes & 0x400) != 0)
            throw new IOException("资源路径含链接：" + p);
        if ((i.Attributes & 0x10) != 0) return null;
        if (confirmPath) ConfirmPath(h, p);
        return read(h, i);
    }
    static string PhysicalId(SafeFileHandle h)
    {
        OperationMetrics.Active.Value?.Metadata();
        if (!GetFileInformationByHandleEx(h, 18, out Identity identity, (uint)Marshal.SizeOf<Identity>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        UInt128 index = ((UInt128)identity.High << 64) | identity.Low;
        return $"{identity.Volume}:{index}";
    }
    static FileStamp Stamp(SafeFileHandle h, Info i)
    {
        long length = ((long)i.SizeHigh << 32) | i.SizeLow;
        long time = ((long)(uint)i.Write.dwHighDateTime << 32) | (uint)i.Write.dwLowDateTime;
        string id = PhysicalId(h);
        return new(id, $"{id}:{length}:{time}", length, ChangeTime(h));
    }
    static FileInfo Stat(SafeFileHandle h, Info i)
    {
        var stamp = Stamp(h, i);
        OperationMetrics.Active.Value?.Metadata((i.Attributes & 0xA00) == 0 ? 1 : 2);
        if (!GetFileInformationByHandleEx(h, 1, out Standard s, (uint)Marshal.SizeOf<Standard>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (s.Length != stamp.Length) throw new IOException("查询期间文件长度发生变化。");
        if ((i.Attributes & 0xA00) != 0 && GetFileInformationByHandleEx(h, 8, out Compression compression, (uint)Marshal.SizeOf<Compression>()))
            s.Allocation = compression.Size;
        return new(stamp.Id, stamp.Fingerprint, s.Length, s.Allocation, s.Links);
    }
    public static void Link(string source, string target)
    {
        if (File.Exists(target) && Stat(source).Id == Stat(target).Id)
            return;
        LinkName(source, target);
    }
    internal static void LinkVerified(string source, string target, string identity)
    {
        if (TryStamp(target, confirmPath: true)?.Id == identity) return;
        LinkName(source, target, identity);
    }
    static void LinkName(string source, string target, string? expectedId = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".link";
        if (!CreateHardLinkW(tmp, source, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (expectedId != null && TryStamp(tmp, confirmPath: true)?.Id != expectedId)
                throw new IOException("共享来源在创建硬链接时发生变化。");
            Replace(tmp, target);
        }
        finally { if (File.Exists(tmp)) DeleteName(tmp); }
    }
    public static void Copy(string source, string target, CancellationToken token = default, Action<long, long>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".copy";
        try
        {
            Exception? callbackError = null;
            int cancel = 0;
            bool copied = CopyFileExW(source, tmp, (size, transferred, _, _, _, _, _, _, _) =>
            {
                if (token.IsCancellationRequested)
                    return 1;
                try { progress?.Invoke(transferred, size); return 0; }
                catch (Exception error) { callbackError = error; return 1; }
            }, IntPtr.Zero, ref cancel, 1);
            int code = Marshal.GetLastWin32Error();
            if (callbackError != null)
                ExceptionDispatchInfo.Capture(callbackError).Throw();
            token.ThrowIfCancellationRequested();
            if (!copied)
                throw new Win32Exception(code);
            Replace(tmp, target);
        }
        finally { if (File.Exists(tmp)) DeleteName(tmp); }
    }
    // A resumed stage may still have hard links into a live client. Never truncate them.
    internal static void WriteLines(string target, IEnumerable<string> lines)
    {
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var writer = new StreamWriter(output))
                foreach (string line in lines) writer.WriteLine(line);
            Replace(tmp, target);
        }
        finally { if (File.Exists(tmp)) DeleteName(tmp); }
    }
    internal static string CleanupId(string path)
    {
        using var handle = Open(path, flags: 0x02200000);
        ConfirmPath(handle, path);
        if ((ReadInfo(handle).Attributes & 0x400) != 0) throw new IOException("清理目录中存在链接：" + path);
        return PhysicalId(handle);
    }
    internal static string? DirectoryId(string path)
    {
        SafeFileHandle handle;
        try { handle = Open(path, flags: 0x02200000); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return null; }
        using (handle) return DirectoryId(handle, path);
    }
    static string DirectoryId(SafeFileHandle handle, string path)
    {
        ConfirmPath(handle, path);
        if ((ReadInfo(handle).Attributes & 0x410) != 0x10)
            throw new IOException("更新目录不是普通目录：" + path);
        return PhysicalId(handle);
    }
    // Deny renames while an asynchronous writer is populating this directory.
    internal static SafeFileHandle HoldDirectory(string path, string expectedId)
    {
        var handle = Open(path, 1, 0x02200000, share: 3);
        try
        {
            if (DirectoryId(handle, path) != expectedId)
                throw new IOException("写入前目录已被替换：" + path);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
    internal static void MovePrivateFile(string source, string target, string expectedId, bool replace)
    {
        using var handle = Open(source, 0x10000, 0x00200000);
        ConfirmPrivateFile(handle, source, expectedId);
        Rename(handle, target, replace ? 1 : 0);
    }
    internal static void MoveDirectory(string source, string target, string expectedId)
    {
        using var handle = Open(source, 0x10000, 0x02200000);
        if (DirectoryId(handle, source) != expectedId)
            throw new IOException("切换前目录已被替换：" + source);
        Rename(handle, target, 0); // Never replace an occupied destination.
    }
    internal static void DeleteName(string path, string? expectedId = null)
    {
        // Check the resolved path and identity on the same handle used for deletion.
        using var handle = Open(path, 0x10000, 0x02200000);
        ConfirmPath(handle, path);
        var attributes = (FileAttributes)ReadInfo(handle).Attributes;
        if (attributes.HasFlag(FileAttributes.ReparsePoint)
            || (expectedId == null ? attributes.HasFlag(FileAttributes.Directory) : PhysicalId(handle) != expectedId))
            throw new IOException("清理对象已被替换：" + path);
        // Remove only this name. Clearing the read-only attribute first would
        // also change every remaining hard link to the same file.
        uint flags = 0x13; // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
        if (!SetFileInformationByHandle(handle, 21, ref flags, 4))
            throw new Win32Exception(Marshal.GetLastWin32Error(), path);
    }
    static void Replace(string source, string target)
    {
        if (!File.Exists(target) || !File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
        { File.Move(source, target, true); return; }
        using var handle = Open(source, 0x10000, 0x00200000);
        Rename(handle, target, 0x41); // REPLACE_IF_EXISTS | IGNORE_READONLY_ATTRIBUTE
    }
    static void Rename(SafeFileHandle handle, string target, int flags)
    {
        byte[] name = System.Text.Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        int offset = (int)Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.Name));
        int size = checked(offset + name.Length + 2);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.WriteInt32(buffer, 0, flags);
            Marshal.WriteInt32(buffer, (int)Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.Length)), name.Length);
            Marshal.Copy(name, 0, IntPtr.Add(buffer, offset), name.Length);
            if (!SetFileInformationByHandle(handle, 22, buffer, (uint)size))
                throw new Win32Exception(Marshal.GetLastWin32Error(), target);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
