using Microsoft.Win32.SafeHandles;
using System.Text;

namespace HoYoShared.Core;

public static class Paths
{
    public static string UserDirectory(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
            value = value[1..^1].Trim();
        value = value.Replace('/', '\\');
        if (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\' || !Path.IsPathFullyQualified(value))
            throw new IOException("请输入本地磁盘上的完整文件夹路径，例如 E:\\HoYoShared\\Games\\Genshin。");
        if (value.IndexOfAny(['"', '<', '>', '|', '*', '?']) >= 0 || value.Any(char.IsControl) || value[2..].Contains(':') ||
            value[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(x => x is not "." and not ".." && (x.EndsWith(' ') || x.EndsWith('.') || IsDevice(x))))
            throw new IOException("文件夹路径包含无效字符，请重新选择目录。");
        string path = Path.GetFullPath(char.ToUpperInvariant(value[0]) + value[1..]);
        if (Equal(path, Path.GetPathRoot(path)!))
            throw new IOException("请选择一个文件夹，不要直接使用磁盘根目录。");
        if (File.Exists(path))
            throw new IOException("请选择文件夹，而不是文件。");
        path = Canonical(path);
        if (Equal(path, Path.GetPathRoot(path)!))
            throw new IOException("请选择一个文件夹，不要直接使用磁盘根目录。");
        return path;
    }
    public static bool Equal(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    public static bool Inside(string path, string root) => Equal(path, root) || Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    public static string Canonical(string path)
    {
        path = Path.GetFullPath(path);
        if (!string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase))
            path = path.TrimEnd('\\');
        if (Path.Exists(path))
            return Native.FinalPath(path);
        string? parent = Path.GetDirectoryName(path);
        return parent is null ? path : Path.Combine(Canonical(parent), Path.GetFileName(path));
    }
    internal static string[] RelativeParts(string relative)
    {
        string[] bits = relative.Replace('\\', '/').Split('/');
        if (bits.Any(x => x.Length == 0 || x is "." or ".." || x.IndexOfAny([':', '\0', '*', '?', '"', '<', '>', '|']) >= 0 || x.EndsWith(' ') || x.EndsWith('.') || IsDevice(x)))
            throw new IOException("资源路径无效：" + relative);
        return bits;
    }
    public static string Safe(string root, string relative) => Safe(root, relative, out _);
    internal static string Safe(string root, string relative, out bool exists)
    {
        string dest = ReadPath(root, relative);
        if (Native.IsReparsePoint(dest, out exists))
            throw new IOException("资源目录含目录链接：" + relative);
        if (!exists)
        {
            // An exact resolved parent also confirms the root prefix for a missing leaf.
            string parent = Path.GetDirectoryName(dest)!;
            if (Equal(Canonical(parent), parent)) return dest;
        }
        if (!Equal(Canonical(root), root) || !Inside(Canonical(dest), root))
            throw new IOException("资源路径越界：" + relative);
        return dest;
    }
    // Read guards open the leaf with OPEN_REPARSE_POINT and check it on the handle.
    internal static string ReadPath(string root, string relative)
    {
        var bits = RelativeParts(relative);
        string current = root;
        for (int i = 0; i < bits.Length; i++)
        {
            current = Path.Combine(current, bits[i]);
            if (i < bits.Length - 1 && Native.IsReparsePoint(current))
                throw new IOException("资源目录含目录链接：" + relative);
        }
        return current;
    }
    private static bool IsDevice(string s)
    {
        string n = s.Split('.')[0].ToUpperInvariant();
        return n is "CON" or "PRN" or "AUX" or "NUL" || (n.Length == 4 && (n.StartsWith("COM") || n.StartsWith("LPT")) && n[3] is >= '0' and <= '9');
    }
    public static IEnumerable<string> Files(string root, CancellationToken token = default, Action<string>? visited = null)
    {
        foreach (var (path, directory, _, _) in Walk(root, token, identify: false))
        {
            visited?.Invoke(path);
            if (!directory) yield return path;
        }
    }
    static IEnumerable<(string Path, bool Directory, string? Id, bool Shared)> Walk(string root, CancellationToken token, bool identify,
        Action<string, string, bool, SafeFileHandle?>? retireFile = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
            yield break;
        if (Native.IsReparsePoint(root))
            throw new IOException("目录中存在链接，已停止：" + root);
        OperationMetrics.Active.Value?.Scan();
        foreach (var p in Directory.EnumerateFileSystemEntries(root))
        {
            token.ThrowIfCancellationRequested();
            FileAttributes attributes;
            string? id = null;
            bool shared = false;
            if (identify) id = Native.CleanupId(p, out attributes, out shared, retireFile);
            else attributes = File.GetAttributes(p);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录中存在链接，已停止：" + p);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            yield return (p, directory, id, shared);
            if (directory)
                foreach (var q in Walk(p, token, identify, retireFile)) yield return q;
        }
    }
    public static void DeleteTree(string path, string expectedParent, CancellationToken token = default, Action<string>? progress = null)
        => DeleteTree(path, expectedParent, token, progress, null);
    internal static void DeleteTree(string path, string expectedParent, CancellationToken token, Action<string>? progress,
        string? expectedId, Action? beforeDelete = null, Action<string, string, bool, SafeFileHandle?>? retireFile = null)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(path) is not { } parent || !Equal(parent, expectedParent))
            throw new IOException("清理目录超出预期范围。");
        token.ThrowIfCancellationRequested();
        string? rootId = Native.DirectoryId(path);
        if (expectedId != null && rootId != expectedId) throw new IOException("清理目录已被替换：" + path);
        if (rootId == null)
        {
            if (!Equal(path, Canonical(path))) throw new IOException("清理目录超出预期范围。");
            return;
        }
        var directories = new List<(string Path, string Id)> { (path, rootId) };
        var files = new List<(string Path, string Id, bool Shared)>();
        // Check every backup under its inventory handle. Reopen each file for the deletion pass.
        foreach (var (entry, directory, id, shared) in Walk(path, token, identify: true, retireFile))
        {
            if (directory) directories.Add((entry, id!));
            else files.Add((entry, id!, shared));
            progress?.Invoke("检查清理目录：" + entry);
        }
        beforeDelete?.Invoke();
        // A parent may have been replaced while walking its children.
        foreach (var (directory, id) in directories)
        {
            token.ThrowIfCancellationRequested();
            if (Native.DirectoryId(directory) != id) throw new IOException("清理目录已被替换：" + directory);
        }
        foreach (var (file, id, shared) in files)
        {
            token.ThrowIfCancellationRequested();
            if (retireFile == null) Native.DeleteName(file, id);
            else retireFile(file, id, shared, null);
            progress?.Invoke("清理文件：" + file);
        }
        directories.Reverse();
        foreach (var (directory, id) in directories)
        {
            token.ThrowIfCancellationRequested();
            Native.DeleteName(directory, id);
            progress?.Invoke("清理目录：" + directory);
        }
    }
    public static string Version(string root) => ConfigValue(root, "game_version");
    public static string ConfigValue(string root, string key) => ReadConfig(root).GetValueOrDefault(key, "");

    internal static string ConfigText(string path, out Encoding encoding)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false));
        string text = reader.ReadToEnd();
        encoding = reader.CurrentEncoding;
        // Only BOM-less input may fall back to GBK. Never publish a lossy conversion.
        if (encoding.Preamble.IsEmpty && !System.Text.Unicode.Utf8.IsValid(bytes))
        {
            encoding = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
            text = encoding.GetString(bytes);
        }
        if (text.Contains('\0') || !encoding.GetBytes(text).AsSpan().SequenceEqual(bytes.AsSpan(encoding.Preamble.Length)))
            throw new IOException("配置文件编码无法无损读取，已保留原件：" + path);
        return text;
    }

    internal static Dictionary<string, string> ReadConfig(string root)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(root, "config.ini");
        if (!File.Exists(path)) return values;
        bool general = false;
        foreach (string line in File.ReadLines(path))
        {
            string text = line.Trim().TrimStart('\uFEFF');
            if (text.StartsWith('['))
                general = text.Equals("[General]", StringComparison.OrdinalIgnoreCase);
            if (!general) continue;
            int equal = text.IndexOf('=');
            // The first occurrence wins, including an empty value.
            if (equal >= 0) values.TryAdd(text[..equal].Trim(), text[(equal + 1)..].Trim());
        }
        return values;
    }
}
