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
    internal readonly record struct Identity(ulong Volume, ulong Low, ulong High)
    {
        public UInt128 Number => ((UInt128)High << 64) | Low;
        public override string ToString() => $"{Volume}:{Number}";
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
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle h, int type, byte[] info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, [Out] char[] s, uint count, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateHardLinkW(string target, string source, IntPtr security);
    delegate uint CopyProgress(long size, long transferred, long streamSize, long streamTransferred, uint stream, uint reason, IntPtr source, IntPtr target, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CopyFileExW(string source, string target, CopyProgress progress, IntPtr data, ref int cancel, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumeInformationW(string path, StringBuilder? name, uint count, out uint serial, out uint max, out uint flags, StringBuilder format, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumePathNameW(string path, [Out] char[] output, uint length);
    internal static void CheckWin32(bool success, string? path = null)
    {
        if (success) return;
        int code = Marshal.GetLastWin32Error();
        throw path == null ? new Win32Exception(code) : new Win32Exception(code, path);
    }
    static SafeFileHandle Open(string path, uint access = 0, uint flags = 0x02000000, uint share = 7) =>
        TryOpen(path, access, flags, share, required: true)!;

    // Win32 calls do not inherit System.IO's long-path handling.
    const int LongPathThreshold = 248;
    static string NativePath(string path)
    {
        if (path.Length < LongPathThreshold || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    // Only a missing file or parent is optional. Preserve the native code for required opens.
    static SafeFileHandle? TryOpen(string path, uint access = 0, uint flags = 0x02200000, uint share = 7, bool required = false)
    {
        OperationMetrics.Current?.Opened();
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (!required && error is 2 or 3) return null;
        throw new Win32Exception(error, path);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFileAttributesW([In] char[] path);
    internal static bool IsReparsePoint(string path) => IsReparsePoint(path, out _);
    internal static bool IsReparsePoint(string path, out bool exists, int prefix = -1)
    {
        exists = true;
        OperationMetrics.Current?.Metadata();
        uint attributes;
        // Reuse only the buffer, never the directory attributes. Keep long paths on NativePath.
        if (prefix is >= 0 and < LongPathThreshold)
        {
            var buffer = PathBuffer;
            path.AsSpan(0, prefix).CopyTo(buffer);
            buffer[prefix] = '\0';
            attributes = GetFileAttributesW(buffer);
        }
        else attributes = GetFileAttributesW(NativePath(prefix < 0 ? path : path[..prefix]));
        if (attributes != uint.MaxValue) return (attributes & (uint)FileAttributes.ReparsePoint) != 0;
        if (Marshal.GetLastWin32Error() is 2 or 3) { exists = false; return false; }
        // Let the runtime handle extended paths or surface an access error.
        return (File.GetAttributes(prefix < 0 ? path : path[..prefix]) & FileAttributes.ReparsePoint) != 0;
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
    static char[] PathBuffer => pathBuffer ??= new char[512];
    // Consume the span before the next path lookup on this thread.
    static ReadOnlySpan<char> FinalPath(SafeFileHandle h)
    {
        var buffer = PathBuffer;
        while (true)
        {
            OperationMetrics.Current?.Metadata();
            uint length = GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Length, 0);
            CheckWin32(length != 0);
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
        using var rented = new RentedArray<char>(32768);
        var buffer = rented.Buffer;
        CheckWin32(GetVolumePathNameW(p, buffer, (uint)buffer.Length));
        return new string(buffer, 0, Array.IndexOf(buffer, '\0'));
    }
    public static (uint Serial, string Format) Volume(string p)
    {
        var f = new StringBuilder(64);
        CheckWin32(GetVolumeInformationW(VolumeRoot(p), null, 0, out var serial, out _, out _, f, 64));
        return (serial, f.ToString());
    }
    internal interface IHashStamp
    {
        long Length { get; }
        string Fingerprint { get; }
    }
    public sealed record FileInfo(string Id, string Fingerprint, long Length, long Allocation, uint Links) : IHashStamp;
    internal static SafeFileHandle? TryOpenReadFile(string path, bool allowRename = true) =>
        TryOpen(path, 0x80000000, 0x08200000, share: allowRename ? 5u : 1u);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, [Out] byte[] info, uint size);
    [ThreadStatic] static byte[]? streamBuffer;
    internal static bool HasStreams(string path, string? missing = null)
    {
        using var file = TryOpenReadFile(path) ?? throw new IOException(missing ?? "游戏文件已移动：" + path);
        return HasStreams(file);
    }

    static bool HasStreams(SafeFileHandle file)
    {
        var info = streamBuffer ??= new byte[4096];
        // FileStreamInfo returns linked FILE_STREAM_INFO records. Never trust a partial list.
        if (!GetFileInformationByHandleEx(file, 7, info, (uint)info.Length))
            throw new IOException("无法完整读取文件数据流，已保留原文件。", new Win32Exception());
        // Only a single unnamed data stream is safe to replace.
        var name = info.AsSpan(24, BitConverter.ToInt32(info, 4));
        return BitConverter.ToInt32(info) != 0 || !name.SequenceEqual(MemoryMarshal.AsBytes("::$DATA".AsSpan()));
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BasicInfo { public long Creation, Access, Write, Change; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, uint size);
    static long ChangeTime(SafeFileHandle file)
    {
        CheckWin32(GetFileInformationByHandleEx(file, 0, out BasicInfo info, (uint)Marshal.SizeOf<BasicInfo>()));
        return info.Change;
    }
    internal readonly record struct Content(Identity Identity, long Length, long LastWrite)
    {
        public string Id => Identity.ToString();
    }
    internal sealed record FileStamp(Identity Identity, long Length, long LastWrite, long Change) : IHashStamp
    {
        public string Id => Identity.ToString();
        public Content ContentStamp => new(Identity, Length, LastWrite);
        public string Fingerprint => $"{Identity.Volume}:{Identity.Number}:{Length}:{LastWrite}:{Change}";
    }
    internal static FileStamp Stamp(SafeFileHandle handle) => Stamp(handle, RegularFile(handle));
    internal static FileInfo Stat(SafeFileHandle handle) => Stat(handle, RegularFile(handle));
    internal static string ConfirmPrivateFile(SafeFileHandle handle, string path, string? expectedId = null)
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
        OperationMetrics.Current?.Metadata();
        CheckWin32(GetFileInformationByHandle(handle, out var info), path);
        return info;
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
    internal static FileInfo? TryStat(string p, bool confirmPath = false) =>
        Query(p, Stat, confirmPath, static (h, i) =>
            new FileInfo(i.Identity.ToString(), i.Stamp.Fingerprint, i.Length, i.StoredBytes(h), i.Links));
    internal static FileStamp? TryStamp(string path, bool confirmPath = false) => Query(path, Stamp, confirmPath, static (_, info) => info.Stamp);
    internal static (FileStamp Stamp, uint Links)? LinkedStamp(string path) =>
        Query<(FileStamp, uint)?>(path, static (handle, info) => (Stamp(handle, info), info.Links), true,
            static (_, info) => (info.Stamp, info.Links));
    // Link checks compare content identity only. ChangeTime is needed for cache keys, not link membership.
    static Content? ContentStamp(SafeFileHandle handle, Info info) => new(ReadIdentity(handle), info.Length, info.LastWrite);
    internal static Content? ContentStamp(string path, bool confirmPath = false) =>
        Query<Content?>(path, ContentStamp, confirmPath, static (_, info) => info.Content);
    internal static Content? SharedStamp(string path)
    {
        using var handle = TryOpenReadFile(path);
        if (handle == null) return null;
        ConfirmPath(handle, path);
        return TryScanInfo(handle, out var info) ? info.Content : ContentStamp(handle, RegularFile(handle));
    }
    // FILE_STAT_BASIC_INFORMATION, shared by handle queries and guarded name rechecks.
    [StructLayout(LayoutKind.Sequential)]
    struct StatInfo
    {
        public long FileId, Creation, Access, Write, Change, Allocation, Length;
        public uint Attributes, ReparseTag, Links, Device, Characteristics, Reserved;
        public Identity Identity;
        // Sparse and compressed files need the separate on-disk size query.
        public readonly long StoredBytes(SafeFileHandle h) => Allocated(h, Attributes, Allocation);
        public readonly Content Content => new(Identity, Length, Write);
        public readonly FileStamp Stamp => new(Identity, Length, Write, Change);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoStatus { public nint Status; public nuint Bytes; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus status, out StatInfo info, uint length, int kind);
    // Only synchronous handles. Older volumes can use the separate handle queries.
    static bool TryScanInfo(SafeFileHandle file, out StatInfo info)
    {
        OperationMetrics.Current?.Metadata();
        uint size = (uint)Marshal.SizeOf<StatInfo>();
        return NtQueryInformationFile(file, out var status, out info, size, 77) == 0 && status.Bytes == size
            && (info.Attributes & 0x410) == 0 && info.Allocation >= 0 && info.Links > 0 && info.Identity.Volume != 0 && info.Identity.Number != 0;
    }
    internal static (FileStamp Stamp, uint Links) ScanStamp(SafeFileHandle file)
    {
        if (TryScanInfo(file, out var info)) return (info.Stamp, info.Links);
        var fallback = RegularFile(file);
        return (Stamp(file, fallback), fallback.Links);
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("api-ms-win-core-file-l2-1-4.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool GetFileInformationByName(string path, int kind, out StatInfo info, uint size);
    static volatile bool byName = true;
    internal static bool StillNamed(string path, Content expected)
    {
        if (byName)
        {
            try
            {
                OperationMetrics.Current?.Metadata();
                if (GetFileInformationByName(NativePath(path), 3, out var info, (uint)Marshal.SizeOf<StatInfo>())
                    && (info.Attributes & 0x410) == 0 && info.Content == expected)
                    return true;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { byName = false; }
        }
        return ContentStamp(path) == expected;
    }
    internal static string? CandidateId(string path)
    {
        try { return ContentStamp(path)?.Id; }
        catch (Exception error) when (Paths.IsFileError(error)) { return null; }
    }
    static T? Query<T>(string p, Func<SafeFileHandle, Info, T> read, bool confirmPath, Func<SafeFileHandle, StatInfo, T> fast)
    {
        using var h = TryOpen(p);
        if (h == null) return default;
        if (TryScanInfo(h, out var info))
        {
            if (confirmPath) ConfirmPath(h, p);
            return fast(h, info);
        }
        var i = ReadInfo(h, p);
        if ((i.Attributes & 0x400) != 0)
            throw new IOException("资源路径含链接：" + p);
        if ((i.Attributes & 0x10) != 0) return default;
        if (confirmPath) ConfirmPath(h, p);
        return read(h, i);
    }
    static Identity ReadIdentity(SafeFileHandle h)
    {
        OperationMetrics.Current?.Metadata();
        CheckWin32(GetFileInformationByHandleEx(h, 18, out Identity identity, (uint)Marshal.SizeOf<Identity>()));
        return identity;
    }
    internal static Identity FileIdentity(string path)
    {
        using var handle = Open(path);
        return ReadIdentity(handle);
    }
    static string PhysicalId(SafeFileHandle h) => ReadIdentity(h).ToString();
    static FileStamp Stamp(SafeFileHandle h, Info i) => new(ReadIdentity(h), i.Length, i.LastWrite, ChangeTime(h));
    static FileInfo Stat(SafeFileHandle h, Info i)
    {
        var stamp = Stamp(h, i);
        var size = StorageSize(h, i);
        return new(stamp.Id, stamp.Fingerprint, size.Length, size.Allocation, size.Links);
    }
    internal static (long Length, long? Allocation) Usage(string path, HashSet<Identity> seen)
    {
        using var h = Open(path, flags: 0x02200000);
        bool First(Identity id) { lock (seen) return seen.Add(id); }
        // A file with only one name cannot appear under another non-overlapping scan root.
        if (TryScanInfo(h, out var stat))
            return (stat.Length, stat.Links == 1 || First(stat.Identity) ? stat.StoredBytes(h) : null);
        var info = RegularFile(h);
        return (info.Length, info.Links == 1 || First(ReadIdentity(h)) ? StorageSize(h, info).Allocation : null);
    }
    static Standard StorageSize(SafeFileHandle h, Info i)
    {
        OperationMetrics.Current?.Metadata();
        CheckWin32(GetFileInformationByHandleEx(h, 1, out Standard s, (uint)Marshal.SizeOf<Standard>()));
        if (s.Length != i.Length) throw new IOException("查询期间文件长度发生变化。");
        s.Allocation = Allocated(h, i.Attributes, s.Allocation);
        return s;
    }
    static long Allocated(SafeFileHandle h, uint attributes, long allocation)
    {
        if ((attributes & 0xA00) == 0) return allocation;
        OperationMetrics.Current?.Metadata();
        return GetFileInformationByHandleEx(h, 8, out Compression compression, (uint)Marshal.SizeOf<Compression>())
            ? compression.Size : allocation;
    }
    internal static string TemporaryName(string target, string suffix) => target + "." + Guid.NewGuid().ToString("N") + suffix;
    public static void Link(string source, string target) => LinkVerified(source, target, Stat(source).Id);
    internal static void LinkVerified(string source, string target, string expectedId, bool replace = true, FileStamp? expectedTarget = null)
    {
        if (ContentStamp(target, confirmPath: true)?.Id == expectedId) return;
        string tmp = TemporaryName(target, ".link");
        if (!CreateHardLinkW(NativePath(tmp), NativePath(source), IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 3) throw new Win32Exception(error);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CheckWin32(CreateHardLinkW(NativePath(tmp), NativePath(source), IntPtr.Zero));
        }
        try
        {
            // Rename the exact link we inspected, including when replacing a read-only target.
            using var handle = Open(tmp, 0x10000, 0x00200000);
            ConfirmPath(handle, tmp);
            if (ContentStamp(handle, RegularFile(handle))?.Id != expectedId)
                throw new IOException("共享来源在创建硬链接时发生变化。");
            // Relinking a sibling can change ChangeTime without changing this file's contents.
            if (expectedTarget != null && ContentStamp(target, confirmPath: true) != expectedTarget.ContentStamp)
                throw new IOException("共享目标在校验后发生变化：" + target);
            Rename(handle, target, replace);
        }
        catch
        {
            if (File.Exists(tmp)) DeleteName(tmp, expectedId);
            throw;
        }
    }
    public static void Copy(string source, string target, CancellationToken token = default, Action<long, long>? progress = null,
        Action<SafeFileHandle>? published = null) =>
        Copy(source, target, token, progress, published, null, File.Exists(target));

    internal static void Copy(string source, string target, CancellationToken token, Action<long, long>? progress,
        Action<SafeFileHandle>? published, string? clientRoot, bool replace, FileStamp? expectedTarget = null)
    {
        token.ThrowIfCancellationRequested();
        // Engine already holds the client directory. Pin each child before creating anything below it.
        target = Path.GetFullPath(target);
        if (clientRoot != null && !target.StartsWith(clientRoot + '\\', StringComparison.OrdinalIgnoreCase))
            throw new IOException("复制目标不在客户端目录内：" + target);
        List<SafeFileHandle>? parents = null;
        string? tmp = TemporaryName(target, ".copy");
        string? copiedId = null;
        try
        {
            int start = clientRoot == null ? Path.GetPathRoot(target)!.Length : clientRoot.Length + 1;
            for (int i = target.IndexOf('\\', start); i >= 0; i = target.IndexOf('\\', i + 1))
            {
                string parent = target[..i];
                var handle = TryOpen(parent, 1, share: 3)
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
            ConfirmPrivateFile(copy, tmp, copiedId ?? throw new IOException("无法确认复制文件身份：" + target));
            if (expectedTarget != null && TryStamp(target, confirmPath: true) != expectedTarget)
                throw new IOException("复制期间目标已被替换：" + target);
            Rename(copy, target, replace);
            tmp = null;
            if (published == null) return;
            // NTFS finalizes the rename USN on last close. Reopen only the exact file we published.
            var expected = Stamp(copy);
            copy.Dispose();
            using var pin = TryOpenReadFile(target, allowRename: false) ?? throw new IOException("复制文件已移动：" + target);
            if (Stamp(pin) != expected)
                throw new IOException("复制文件在发布时发生变化：" + target);
            published(pin);
        }
        finally
        {
            try { if (copiedId != null && File.Exists(tmp)) DeleteName(tmp, copiedId); }
            finally { if (parents != null) foreach (var parent in parents) parent.Dispose(); }
        }
    }
    // Replace only the configuration name, never truncate a linked file.
    internal static void WriteLines(string target, IEnumerable<string> lines, Encoding? encoding, FileStamp? expected)
    {
        using var content = new MemoryStream();
        using (var writer = new StreamWriter(content, encoding, leaveOpen: true))
            foreach (string line in lines) writer.WriteLine(line);
        var bytes = content.GetBuffer().AsSpan(0, (int)content.Length);
        if (expected?.Length == bytes.Length)
        {
            using var current = File.OpenRead(target);
            var handle = current.SafeFileHandle;
            ConfirmPath(handle, target);
            if (PrivateAllocation(handle, expected) != null)
            {
                using var rented = new RentedArray<byte>(bytes.Length);
                var previous = rented.Buffer.AsSpan(0, bytes.Length);
                current.ReadExactly(previous);
                if (bytes.SequenceEqual(previous)) return;
            }
        }
        string tmp = TemporaryName(target, ".part");
        var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) output.Write(bytes);
            if (TryStamp(target, confirmPath: true) != expected)
                throw new IOException("配置写入前文件发生变化，已保留原文件：" + target);
            if (expected != null && HasStreams(target, "配置已被移走。"))
                throw new IOException("配置包含附加数据流，已保留原文件：" + target);
            if (expected != null && File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
            {
                using var handle = Open(tmp, 0x10000, 0x00200000);
                Rename(handle, target, replace: true);
            }
            else File.Move(tmp, target, overwrite: expected != null);
        }
        finally { if (File.Exists(tmp)) DeleteName(tmp); }
    }
    internal static string CleanupId(string path, out FileAttributes attributes)
    {
        using var handle = Open(path, flags: 0x02200000);
        ConfirmPath(handle, path);
        attributes = (FileAttributes)ReadInfo(handle).Attributes;
        return PhysicalId(handle);
    }
    internal static string? DirectoryId(string path)
    {
        using var handle = TryOpen(path);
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
        Rename(handle, target, replace);
    }
    internal static void MoveDirectory(string source, string target, string expectedId)
    {
        using var handle = Open(source, 0x10000, 0x02200000);
        if (DirectoryId(handle, source) != expectedId)
            throw new IOException("切换前目录已被替换：" + source);
        Rename(handle, target, replace: false);
    }
    // Keep the validated file pinned against writes and renames until deletion.
    internal static SafeFileHandle OpenForDeletion(string path) =>
        Open(path, 0x80010000, 0x00200000, share: 1); // GENERIC_READ | DELETE, FILE_SHARE_READ
    internal static long? PrivateAllocation(SafeFileHandle handle, FileStamp expected)
    {
        var info = RegularFile(handle);
        return Stamp(handle, info) == expected && StorageSize(handle, info) is { Links: 1 } size
            && !HasStreams(handle) ? size.Allocation : null;
    }
    internal static long? TryDeletePrivate(string path, FileStamp expected, SafeFileHandle? held = null, CancellationToken token = default)
    {
        using var opened = held == null ? OpenForDeletion(path) : null;
        var handle = held ?? opened!;
        if (PrivateAllocation(handle, expected) is not long size) return null;
        token.ThrowIfCancellationRequested();
        DeleteName(path, expected.Id, handle);
        return size;
    }
    internal static long DeleteName(string path, string? expectedId = null, SafeFileHandle? held = null, bool measure = false)
    {
        using var owned = held == null ? Open(path, 0x10000, 0x02200000) : null;
        var handle = held ?? owned!;
        ConfirmPath(handle, path);
        var info = ReadInfo(handle);
        var attributes = (FileAttributes)info.Attributes;
        if (attributes.HasFlag(FileAttributes.ReparsePoint)
            || (expectedId == null ? attributes.HasFlag(FileAttributes.Directory) : PhysicalId(handle) != expectedId))
            throw new IOException("清理对象已被替换：" + path);
        long released = measure && info.Links == 1 && !attributes.HasFlag(FileAttributes.Directory)
            ? StorageSize(handle, info).Allocation : 0;
        // Remove only this name. Clearing the read-only attribute first would
        // also change every remaining hard link to the same file.
        uint flags = 0x13; // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
        CheckWin32(SetFileInformationByHandle(handle, 21, ref flags, 4), path);
        return released;
    }
    static void Rename(SafeFileHandle handle, string target, bool replace)
    {
        string name = NativePath(Path.GetFullPath(target));
        int offset = (int)Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.Name));
        var buffer = new byte[checked(offset + (name.Length + 1) * sizeof(char))];
        int length = Encoding.Unicode.GetBytes(name, buffer.AsSpan(offset));
        BitConverter.TryWriteBytes(buffer, replace ? 0x41 : 0); // REPLACE_IF_EXISTS | IGNORE_READONLY_ATTRIBUTE
        BitConverter.TryWriteBytes(buffer.AsSpan((int)Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.Length))), length);
        CheckWin32(SetFileInformationByHandle(handle, 22, buffer, (uint)buffer.Length), target);
    }
}
