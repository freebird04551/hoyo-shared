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
        public readonly long Length => ((long)SizeHigh << 32) | SizeLow;
        public readonly long LastWrite => ((long)(uint)Write.dwHighDateTime << 32) | (uint)Write.dwLowDateTime;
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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, [Out] char[] s, uint count, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateHardLinkW(string target, string source, IntPtr security);
    delegate uint CopyProgress(long size, long transferred, long streamSize, long streamTransferred, uint stream, uint reason, IntPtr source, IntPtr target, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CopyFileExW(string source, string target, CopyProgress progress, IntPtr data, ref int cancel, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumeInformationW(string path, System.Text.StringBuilder? name, uint count, out uint serial, out uint max, out uint flags, System.Text.StringBuilder format, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumePathNameW(string path, System.Text.StringBuilder output, uint length);
    static SafeFileHandle Open(string path, uint access = 0, uint flags = 0x02000000, uint share = 7) =>
        TryOpen(path, out int error, access, flags, share) ?? throw new Win32Exception(error, path);

    // Win32 calls do not inherit System.IO's long-path handling.
    static string NativePath(string path)
    {
        if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    // Only a missing file or parent is optional. Preserve the native code for required opens.
    static SafeFileHandle? TryOpen(string p, out int error, uint access = 0, uint flags = 0x02200000, uint share = 7)
    {
        OperationMetrics.Active.Value?.Opened();
        error = 0;
        var handle = CreateFileW(NativePath(p), access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (error is 2 or 3) return null;
        throw new Win32Exception(error, p);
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
    internal static bool IsReparsePoint(string path) => IsReparsePoint(path, out _);
    internal static bool IsReparsePoint(string path, out bool exists)
    {
        exists = true;
        OperationMetrics.Active.Value?.Metadata();
        uint attributes = GetFileAttributesW(NativePath(path));
        if (attributes != uint.MaxValue) return (attributes & (uint)FileAttributes.ReparsePoint) != 0;
        if (Marshal.GetLastWin32Error() is 2 or 3) { exists = false; return false; }
        // Let the runtime handle extended paths or surface an access error.
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
    public static string FinalPath(string p)
    {
        using var h = Open(p);
        return FinalPath(h).ToString();
    }
    internal static void ConfirmPath(SafeFileHandle handle, string expected)
    {
        var actual = FinalPath(handle);
        if (!actual.SequenceEqual(expected) && !Paths.Equal(actual.ToString(), expected))
            throw new IOException("文件实际路径发生变化：" + expected);
    }
    [ThreadStatic] static char[]? pathBuffer;
    // Consume the span before the next path lookup on this thread.
    static ReadOnlySpan<char> FinalPath(SafeFileHandle h)
    {
        var buffer = pathBuffer ??= new char[512];
        while (true)
        {
            OperationMetrics.Active.Value?.Metadata();
            uint length = GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Length, 0);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (length >= buffer.Length) { buffer = new char[checked((int)length + 1)]; continue; }
            ReadOnlySpan<char> path = buffer.AsSpan(0, (int)length);
            if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return string.Concat(@"\\", path[8..]);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            return path;
        }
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
    internal static SafeFileHandle? TryOpenReadFile(string path, bool allowRename = true) =>
        TryOpen(path, out _, 0x80000000, 0x08200000, share: allowRename ? 5u : 1u);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, [Out] byte[] info, uint size);
    internal static IEnumerable<string> NamedStreams(SafeFileHandle file, byte[] info)
    {
        // FileStreamInfo returns linked FILE_STREAM_INFO records. Never trust a partial list.
        if (!GetFileInformationByHandleEx(file, 7, info, (uint)info.Length))
            throw new IOException("无法完整读取备份数据流，已保留备份。", new Win32Exception());
        for (int offset = 0; ; )
        {
            int next = BitConverter.ToInt32(info, offset);
            var name = MemoryMarshal.Cast<byte, char>(info.AsSpan(offset + 24, BitConverter.ToInt32(info, offset + 4)));
            if (!name.SequenceEqual("::$DATA")) yield return name.ToString();
            if (next == 0) yield break;
            offset += next;
        }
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
    internal sealed record FileStamp(string Id, long Length, long LastWrite, long Change)
    {
        public (string, long, long) ContentStamp => (Id, Length, LastWrite);
        public string Fingerprint => Key(Change);
        string Key(long change) => $"{Id}:{Length}:{LastWrite}:{change}";

        // Only for the same continuously held, writer-excluding handle that supplied this stamp.
        internal string? FingerprintAfterUnlink(SafeFileHandle held)
        {
            var after = RegularFile(held);
            return after.Length == Length && after.LastWrite == LastWrite ? Key(ChangeTime(held)) : null;
        }
    }
    internal static FileStamp Stamp(SafeFileHandle handle) => Stamp(handle, RegularFile(handle));
    internal static FileInfo Stat(SafeFileHandle handle) => Stat(handle, RegularFile(handle));
    internal static string ConfirmPrivateFile(SafeFileHandle handle, string path, string? expectedId)
    {
        ConfirmPath(handle, path);
        var info = RegularFile(handle);
        string id = PhysicalId(handle);
        if (info.Links != 1 || expectedId != null && id != expectedId)
            throw new IOException("缓存文件已被替换或存在硬链接：" + path);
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
    internal static FileInfo? TryStat(string p, bool confirmPath = false) => Query(p, Stat, confirmPath);
    internal static FileStamp? TryStamp(string path, bool confirmPath = false) => Query(path, Stamp, confirmPath);
    static T? Query<T>(string p, Func<SafeFileHandle, Info, T> read, bool confirmPath) where T : class
    {
        using var h = TryOpen(p, out _);
        if (h == null) return null;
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
    static FileStamp Stamp(SafeFileHandle h, Info i) => new(PhysicalId(h), i.Length, i.LastWrite, ChangeTime(h));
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
    public static void Link(string source, string target) => LinkVerified(source, target, Stat(source).Id);
    internal static void LinkVerified(string source, string target, string expectedId, bool replace = true, FileStamp? expectedTarget = null)
    {
        if (TryStamp(target, confirmPath: true)?.Id == expectedId) return;
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".link";
        if (!CreateHardLinkW(NativePath(tmp), NativePath(source), IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 3) throw new Win32Exception(error);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!CreateHardLinkW(NativePath(tmp), NativePath(source), IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        try
        {
            // Rename the exact link we inspected, including when replacing a read-only target.
            using var handle = Open(tmp, 0x10000, 0x00200000);
            ConfirmPath(handle, tmp);
            if (Stamp(handle).Id != expectedId)
                throw new IOException("共享来源在创建硬链接时发生变化。");
            // Relinking a sibling can change ChangeTime without changing this file's contents.
            if (expectedTarget != null && TryStamp(target, confirmPath: true)?.ContentStamp != expectedTarget.ContentStamp)
                throw new IOException("共享目标在校验后发生变化：" + target);
            Rename(handle, target, replace ? 0x41 : 0);
        }
        catch
        {
            if (File.Exists(tmp)) DeleteName(tmp, expectedId);
            throw;
        }
    }
    public static void Copy(string source, string target, CancellationToken token = default, Action<long, long>? progress = null,
        Action<SafeFileHandle>? published = null) =>
        Copy(source, target, token, progress, published == null ? null : (file, _) => published(file), null, File.Exists(target));

    internal static void Copy(string source, string target, CancellationToken token, Action<long, long>? progress,
        Action<SafeFileHandle, FileStamp>? published, string? stage, bool replace)
    {
        token.ThrowIfCancellationRequested();
        // Engine already holds the stage. Pin each child before creating anything below it.
        target = Path.GetFullPath(target);
        if (stage != null && !target.StartsWith(stage + '\\', StringComparison.OrdinalIgnoreCase))
            throw new IOException("复制目标不在暂存目录内：" + target);
        List<SafeFileHandle>? parents = null;
        string? tmp = target + "." + Guid.NewGuid().ToString("N") + ".copy";
        string? copiedId = null;
        try
        {
            int start = stage == null ? Path.GetPathRoot(target)!.Length : stage.Length + 1;
            for (int i = target.IndexOf('\\', start); i >= 0; i = target.IndexOf('\\', i + 1))
            {
                string parent = target[..i];
                var handle = TryOpen(parent, out _, 1, share: 3)
                    ?? Open(Directory.CreateDirectory(parent).FullName, 1, 0x02200000, share: 3);
                (parents ??= []).Add(handle);
                ConfirmDirectory(handle, parent);
            }
            Exception? callbackError = null;
            int cancel = 0;
            bool copied = CopyFileExW(NativePath(source), NativePath(tmp), (size, transferred, _, _, _, _, _, destination, _) =>
            {
                if (token.IsCancellationRequested)
                    return 1;
                try
                {
                    if (copiedId == null)
                    {
                        using var handle = new SafeFileHandle(destination, ownsHandle: false);
                        copiedId = PhysicalId(handle);
                    }
                    progress?.Invoke(transferred, size);
                    return 0;
                }
                catch (Exception error) { callbackError = error; return 1; }
            }, IntPtr.Zero, ref cancel, 1);
            int code = Marshal.GetLastWin32Error();
            if (callbackError != null)
                ExceptionDispatchInfo.Throw(callbackError);
            token.ThrowIfCancellationRequested();
            if (!copied)
                throw new Win32Exception(code);
            // Require read access before replacing an existing file. Never overwrite a late arrival.
            using var copy = replace ? OpenForDeletion(tmp) : Open(tmp, 0x10080, 0x00200000, share: 1);
            string id = ConfirmPrivateFile(copy, tmp, copiedId ?? throw new IOException("无法确认复制文件身份：" + target));
            Rename(copy, target, replace ? 0x41 : 0);
            tmp = null;
            if (published == null) return;
            // NTFS finalizes the rename USN on last close. Reopen only the exact file we published.
            var info = RegularFile(copy);
            long change = ChangeTime(copy);
            copy.Dispose();
            using var pin = TryOpenReadFile(target, allowRename: false) ?? throw new IOException("复制文件已移动：" + target);
            var stamp = Stamp(pin);
            if (stamp.ContentStamp != (id, info.Length, info.LastWrite) || stamp.Change != change)
                throw new IOException("复制文件在发布时发生变化：" + target);
            published(pin, stamp);
        }
        finally
        {
            try { if (copiedId != null && File.Exists(tmp)) DeleteName(tmp, copiedId); }
            finally { if (parents != null) foreach (var parent in parents) parent.Dispose(); }
        }
    }
    // A resumed stage may still have hard links into a live client. Never truncate them.
    internal static void WriteLines(string target, IEnumerable<string> lines, System.Text.Encoding? encoding = null)
    {
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var writer = new StreamWriter(output, encoding))
                foreach (string line in lines) writer.WriteLine(line);
            Replace(tmp, target);
        }
        finally { if (File.Exists(tmp)) DeleteName(tmp); }
    }
    internal static string CleanupId(string path, out FileAttributes attributes, out bool shared,
        Action<string, string, bool, SafeFileHandle?>? inspect)
    {
        using var handle = inspect == null ? Open(path, flags: 0x02200000) : Open(path, 0x80000000, 0x02200000, share: 5);
        ConfirmPath(handle, path);
        var info = ReadInfo(handle);
        attributes = (FileAttributes)info.Attributes;
        shared = info.Links > 1;
        string id = PhysicalId(handle);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
            inspect?.Invoke(path, id, shared, handle);
        return id;
    }
    internal static string? DirectoryId(string path)
    {
        using var handle = TryOpen(path, out _);
        return handle == null ? null : DirectoryId(handle, path);
    }
    static string DirectoryId(SafeFileHandle handle, string path)
    {
        ConfirmDirectory(handle, path);
        return PhysicalId(handle);
    }
    static void ConfirmDirectory(SafeFileHandle handle, string path)
    {
        ConfirmPath(handle, path);
        if ((ReadInfo(handle).Attributes & 0x410) != 0x10)
            throw new IOException("更新目录不是普通目录：" + path);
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
    // Keep the validated file pinned against writes and renames until deletion.
    internal static SafeFileHandle OpenForDeletion(string path) =>
        Open(path, 0x80010000, 0x00200000, share: 1); // GENERIC_READ | DELETE, FILE_SHARE_READ
    internal static void DeleteName(string path, string? expectedId = null, SafeFileHandle? held = null)
    {
        using var owned = held == null ? Open(path, 0x10000, 0x02200000) : null;
        var handle = held ?? owned!;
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
        byte[] name = System.Text.Encoding.Unicode.GetBytes(NativePath(Path.GetFullPath(target)));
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
