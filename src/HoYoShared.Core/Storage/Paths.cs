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
    public static string Safe(string root, string relative)
    {
        string dest = ReadPath(root, relative);
        if (!Inside(Canonical(dest), Canonical(root)))
            throw new IOException("资源路径越界：" + relative);
        return dest;
    }
    // For read guards only. Confirm the resolved name on the opened handle before reading.
    internal static string ReadPath(string root, string relative)
    {
        var bits = RelativeParts(relative);
        string current = root;
        foreach (string bit in bits)
        {
            current = Path.Combine(current, bit);
            if (Native.IsReparsePoint(current))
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
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
            yield break;
        OperationMetrics.Active.Value?.Scan();
        foreach (var p in Directory.EnumerateFileSystemEntries(root))
        {
            token.ThrowIfCancellationRequested();
            var a = File.GetAttributes(p);
            if ((a & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录中存在链接，已停止：" + p);
            visited?.Invoke(p);
            if ((a & FileAttributes.Directory) != 0)
            {
                foreach (var q in Files(p, token, visited))
                    yield return q;
            }
            else
                yield return p;
        }
    }
    public static void DeleteTree(string path, string expectedParent, CancellationToken token = default, Action<string>? progress = null)
    {
        if (!Paths.Equal(Path.GetDirectoryName(path)!, expectedParent) || !Paths.Equal(path, Canonical(path)))
            throw new IOException("清理目录超出预期范围。");
        var directories = new List<string>();
        var files = Files(path, token, entry =>
        {
            progress?.Invoke("检查清理目录：" + entry);
            if (Directory.Exists(entry))
                directories.Add(entry);
        }).ToList(); // Validate the complete tree before mutation.
        if (!Directory.Exists(path))
            return;
        directories.Add(path);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            Native.DeleteName(file);
            progress?.Invoke("清理文件：" + file);
        }
        foreach (var directory in directories.OrderByDescending(x => x.Length))
        {
            token.ThrowIfCancellationRequested();
            File.SetAttributes(directory, File.GetAttributes(directory) & ~FileAttributes.ReadOnly);
            Directory.Delete(directory);
            progress?.Invoke("清理目录：" + directory);
        }
    }
    public static string Version(string root) => ConfigValue(root, "game_version");
    public static string ConfigValue(string root, string key)
    {
        foreach (var (name, value) in GeneralSettings(root))
            if (name.Equals(key, StringComparison.OrdinalIgnoreCase)) return value;
        return "";
    }

    internal static IEnumerable<(string Key, string Value)> GeneralSettings(string root)
    {
        string path = Path.Combine(root, "config.ini");
        if (!File.Exists(path)) yield break;
        bool general = false;
        foreach (string line in File.ReadLines(path))
        {
            string text = line.Trim().TrimStart('\uFEFF');
            if (text.StartsWith('['))
                general = text.Equals("[General]", StringComparison.OrdinalIgnoreCase);
            if (!general) continue;
            int equal = text.IndexOf('=');
            if (equal >= 0) yield return (text[..equal].Trim(), text[(equal + 1)..].Trim());
        }
    }
}

// A snapshot for multi-key checks. Keep the first occurrence, even if its value is empty.
internal sealed class ClientConfig
{
    readonly Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
    public string this[string key] => values.GetValueOrDefault(key, "");

    public ClientConfig(string root)
    {
        foreach (var (key, value) in Paths.GeneralSettings(root))
            values.TryAdd(key, value);
    }
}
