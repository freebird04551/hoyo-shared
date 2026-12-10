using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace GenshinShared.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : default;
    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

public sealed record Settings
{
    public string GlobalDir { get; init; } = "";
    public string CnDir { get; init; } = "";
    public string SharedDir { get; init; } = "";
    public string CacheDir { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string DataDir { get; init; } = "";
    public string GlobalLauncher { get; init; } = "";
    public string CnLauncher { get; init; } = "";
    public string ResourceDownloadSource { get; init; } = "cn";
    public string[] Languages { get; init; } = ["zh-cn"];
    public int LayoutVersion { get; init; } = 2;
    [JsonIgnore] public string Root => Path.GetDirectoryName(DataDir)!;
    public static Settings Load(string root)
    {
        var c = Json.Read<Settings>(Path.Combine(root, "Data", "settings.json")) ?? throw new IOException("此工作目录尚未配置。");
        c.Validate();
        if (!Paths.Equal(c.DataDir, Path.Combine(root, "Data")))
            throw new IOException("配置中的 Data 目录与工作目录不一致。");
        return c;
    }
    public static Settings Create(string root, string global, string cn) => new() { GlobalDir = Paths.Canonical(global), CnDir = Paths.Canonical(cn), DataDir = Path.Combine(root, "Data"), CacheDir = Path.Combine(root, "Cache"), BackupDir = Path.Combine(root, "Backups"), SharedDir = Path.Combine(root, "Shared") };
    public void Validate()
    {
        string[] leaves = [GlobalDir, CnDir, SharedDir, CacheDir, BackupDir, DataDir, Path.Combine(Root, "Manager")];
        foreach (string p in leaves)
        {
            if (string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p) || Paths.Equal(p, Path.GetPathRoot(p)!))
                throw new IOException("请选择独立的绝对目录。");
            if (!Paths.Equal(p, Paths.Canonical(p)))
                throw new IOException("配置必须保存真实目录，不能保存目录联接别名：" + p);
        }
        for (int i = 0; i < leaves.Length; i++)
        for (int j = i + 1; j < leaves.Length; j++)
            if (Paths.Inside(leaves[i], leaves[j]) || Paths.Inside(leaves[j], leaves[i]))
                throw new IOException("游戏、共享池、缓存、备份及数据目录不能相互包含。");
        var volumes = leaves.Select(Native.Volume).ToArray();
        if (volumes.Any(x => x.Serial != volumes[0].Serial || x.Format != "NTFS"))
            throw new IOException("两服及管理目录需要位于同一 NTFS 分区。请先在官方启动器中迁移游戏。");
        if (ResourceDownloadSource != "cn")
            throw new IOException("此版本仅支持国服优先下载。");
        if (Languages.Length == 0 || Languages.Any(x => !new[] { "zh-cn", "en-us", "ja-jp", "ko-kr" }.Contains(x)))
            throw new IOException("语音分类无效。");
    }
}

public static class Paths
{
    public static bool Equal(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    public static bool Inside(string path, string root) => Equal(path, root) || Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    public static string Canonical(string path)
    {
        path = Path.GetFullPath(path);
        if (!string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase))
            path = path.TrimEnd('\\');
        if (Directory.Exists(path) || File.Exists(path))
            return Native.FinalPath(path);
        string? parent = Path.GetDirectoryName(path);
        return parent is null ? path : Path.Combine(Canonical(parent), Path.GetFileName(path));
    }
    public static string Safe(string root, string relative)
    {
        string[] bits = relative.Replace('\\', '/').Split('/');
        if (bits.Length == 0 || bits.Any(x => x.Length == 0 || x is "." or ".." || x.IndexOfAny([':', '\0', '*', '?', '"', '<', '>', '|']) >= 0 || x.EndsWith(' ') || x.EndsWith('.') || IsDevice(x)))
            throw new IOException("资源路径无效：" + relative);
        string dest = Path.Combine(root, Path.Combine(bits));
        if (!Inside(Canonical(dest), Canonical(root)))
            throw new IOException("资源路径越界：" + relative);
        // Reject all nested reparse points, including internal junctions, before mutation.
        string current = root;
        foreach (string bit in bits)
        {
            current = Path.Combine(current, bit);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("资源目录含目录链接：" + relative);
        }
        return dest;
    }
    private static bool IsDevice(string s)
    {
        string n = s.Split('.')[0].ToUpperInvariant();
        return n is "CON" or "PRN" or "AUX" or "NUL" || (n.Length == 4 && (n.StartsWith("COM") || n.StartsWith("LPT")) && n[3] is >= '0' and <= '9');
    }
    public static IEnumerable<string> Files(string root)
    {
        if (!Directory.Exists(root))
            yield break;
        foreach (var p in Directory.EnumerateFileSystemEntries(root))
        {
            var a = File.GetAttributes(p);
            if ((a & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录中存在链接，已停止：" + p);
            if ((a & FileAttributes.Directory) != 0)
            {
                foreach (var q in Files(p))
                    yield return q;
            }
            else
                yield return p;
        }
    }
    public static void DeleteTree(string path, string expectedParent)
    {
        if (!Paths.Equal(Path.GetDirectoryName(path)!, expectedParent) || !Paths.Equal(path, Canonical(path)))
            throw new IOException("清理目录超出预期范围。");
        _ = Files(path).Count(); // Check the complete tree before deleting anything.
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }
    public static string Version(string root)
    {
        string p = Path.Combine(root, "config.ini");
        if (!File.Exists(p))
            return "";
        bool general = false;
        foreach (var l in File.ReadLines(p))
        {
            string s = l.Trim().TrimStart('\uFEFF');
            if (s.StartsWith('['))
                general = s.Equals("[General]", StringComparison.OrdinalIgnoreCase);
            if (general && s.StartsWith("game_version", StringComparison.OrdinalIgnoreCase) && s.Contains('='))
                return s[(s.IndexOf('=') + 1)..].Trim();
        }
        return "";
    }
    public static string Normalize(string n) => n.Replace("GenshinImpact_Data/", "DATA/").Replace("YuanShen_Data/", "DATA/");
    public static bool Static(Entry e) => e.Name.Contains("/StreamingAssets/", StringComparison.Ordinal) && new[] { ".blk", ".usm", ".pck", ".chroma" }.Contains(Path.GetExtension(e.Name).ToLowerInvariant());
}

public static class Native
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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle h, out Info info);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, out Standard info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, out Identity info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, out Compression info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, System.Text.StringBuilder s, uint count, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateHardLinkW(string target, string source, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumeInformationW(string path, System.Text.StringBuilder? name, uint count, out uint serial, out uint max, out uint flags, System.Text.StringBuilder format, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumePathNameW(string path, System.Text.StringBuilder output, uint length);
    static SafeFileHandle Open(string p)
    {
        var h = CreateFileW(p, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (h.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), p);
        return h;
    }
    public static string FinalPath(string p)
    {
        using var h = Open(p);
        var b = new System.Text.StringBuilder(32768);
        if (GetFinalPathNameByHandleW(h, b, (uint)b.Capacity, 0) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        string s = b.ToString();
        return s.StartsWith("\\\\?\\UNC\\") ? "\\\\" + s[8..] : s.StartsWith("\\\\?\\") ? s[4..] : s;
    }
    public static (uint Serial, string Format) Volume(string p)
    {
        while (!Directory.Exists(p))
            p = Path.GetDirectoryName(p) ?? throw new IOException("找不到分区。");
        var b = new System.Text.StringBuilder(32768);
        if (!GetVolumePathNameW(p, b, (uint)b.Capacity))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var f = new System.Text.StringBuilder(64);
        if (!GetVolumeInformationW(b.ToString(), null, 0, out var serial, out _, out _, f, 64))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (serial, f.ToString());
    }
    public sealed record FileInfo(string Id, string Fingerprint, long Length, long Allocation, uint Links, string LegacyKey);
    public static FileInfo Stat(string p)
    {
        using var h = Open(p);
        if (!GetFileInformationByHandle(h, out var i) || !GetFileInformationByHandleEx(h, 1, out Standard s, (uint)Marshal.SizeOf<Standard>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long time = ((long)(uint)i.Write.dwHighDateTime << 32) | (uint)i.Write.dwLowDateTime;
        if (!GetFileInformationByHandleEx(h, 18, out Identity identity, (uint)Marshal.SizeOf<Identity>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        UInt128 index = ((UInt128)identity.High << 64) | identity.Low;
        string id = $"{identity.Volume}:{index}";
        if ((i.Attributes & 0xA00) != 0 && GetFileInformationByHandleEx(h, 8, out Compression compression, (uint)Marshal.SizeOf<Compression>()))
            s.Allocation = compression.Size;
        return new(id, $"{id}:{s.Length}:{time}", s.Length, s.Allocation, s.Links, $"{id}:{s.Length}:{(time - 116444736000000000L) * 100}");
    }
    public static void Link(string source, string target)
    {
        if (File.Exists(target) && Stat(source).Id == Stat(target).Id)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".link";
        try
        {
            if (!CreateHardLinkW(tmp, source, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            File.Move(tmp, target, true);
        }
        finally { File.Delete(tmp); }
    }
    public static void Copy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".copy";
        try
        {
            File.Copy(source, tmp);
            File.Move(tmp, target, true);
        }
        finally { File.Delete(tmp); }
    }
}

public sealed class Hashes
{
    readonly string path; readonly Dictionary<string, string> values; readonly Dictionary<string, string> legacy;
    public Hashes(string data)
    {
        path = Path.Combine(data, "csharp-hash-cache.json");
        values = Json.Read<Dictionary<string, string>>(path) ?? [];
        legacy = Json.Read<Dictionary<string, string>>(Path.Combine(data, "hash-cache.json")) ?? [];
    }
    public static string Digest(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));
    public static string Digest(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexStringLower(MD5.HashData(f));
    }
    public bool Matches(string p, Entry e, bool force = false)
    {
        if (!File.Exists(p))
            return false;
        var before = Native.Stat(p);
        if (before.Length != e.Size)
            return false;
        if (!force && values.TryGetValue(before.Fingerprint, out var cached))
            return cached == e.Md5;
        if (!force && legacy.TryGetValue(before.LegacyKey, out var imported))
        {
            values[before.Fingerprint] = imported;
            return imported == e.Md5;
        }
        string digest = Digest(p);
        if (Native.Stat(p).Fingerprint != before.Fingerprint)
            throw new IOException("校验期间文件发生变化：" + e.Name);
        values[before.Fingerprint] = digest;
        return digest == e.Md5;
    }
    public void Save() => Json.Write(path, values);
}
