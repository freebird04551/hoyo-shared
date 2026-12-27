using System.IO.Enumeration;

namespace HoYoShared.Core;

public static class Paths
{
    internal static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception;

    public static bool HasEntries(string directory) =>
        Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any();

    public static string UserDirectory(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
            value = value[1..^1].Trim();
        value = value.Replace('/', '\\');
        if (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\')
            throw new IOException("请输入本地磁盘上的完整文件夹路径，例如 E:\\HoYoShared\\Games\\Genshin。");
        if (value.AsSpan(3).ContainsAny(InvalidPart) || value.Any(char.IsControl) ||
            value[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(x => x is not "." and not ".." && InvalidName(x)))
            throw new IOException("文件夹路径包含无效字符，请重新选择目录。");
        static string RequireFolder(string path) => Equal(path, Path.GetPathRoot(path)!)
            ? throw new IOException("请选择一个文件夹，不要直接使用磁盘根目录。") : path;

        string path = RequireFolder(Path.GetFullPath(char.ToUpperInvariant(value[0]) + value[1..]));
        if (File.Exists(path)) throw new IOException("请选择文件夹，而不是文件。");
        return RequireFolder(Canonical(path));
    }
    internal static string ComparisonPath(string path) => Path.GetFullPath(path).TrimEnd('\\');
    public static bool Equal(string a, string b) => ComparisonPath(a).Equals(ComparisonPath(b), StringComparison.OrdinalIgnoreCase);
    public static bool Inside(string path, string root) => Within(ComparisonPath(path), ComparisonPath(root));
    static bool Within(string path, string root) => path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
        && (path.Length == root.Length || path[root.Length] == '\\');
    internal static bool Overlap(string a, string b)
    {
        a = ComparisonPath(a);
        b = ComparisonPath(b);
        return a.Length >= b.Length ? Within(a, b) : Within(b, a);
    }
    internal static bool IsCanonical(string path) => Equal(Canonical(path), path);
    public static string Canonical(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.Exists(path))
            return Native.FinalPath(path);
        string? parent = Path.GetDirectoryName(path);
        return parent is null ? path : Path.Combine(Canonical(parent), Path.GetFileName(path));
    }
    static readonly SearchValues<char> InvalidPart = SearchValues.Create(":\0*?\"<>|");
    internal static void ValidateRelative(string relative, HashSet<string>? personal = null)
    {
        var path = relative.AsSpan();
        var protectedNames = personal?.GetAlternateLookup<ReadOnlySpan<char>>();
        bool protectedPath = false;
        foreach (var range in path.SplitAny("/\\"))
        {
            var part = path[range];
            if (part.IsEmpty || part.ContainsAny(InvalidPart) || InvalidName(part))
                throw new IOException("资源路径无效：" + relative);
            protectedPath |= protectedNames?.Contains(part) == true;
        }
        if (protectedPath) throw new InvalidDataException("资源清单包含个人目录或重复路径，已停止操作：" + relative);
    }
    public static string Safe(string root, string relative) => Safe(root, relative, out _);
    internal static string Safe(string root, string relative, out bool exists) => Safe(root, relative, out exists, out _, false);
    internal static string Safe(string root, string relative, out bool exists, out Native.FileInfo? file, bool inspect = true, bool installed = false)
    {
        string dest = ReadPath(root, relative);
        // Prefer the confirmed handle for installed files and the cheaper existence probe for new targets.
        file = installed ? Native.TryStat(dest, confirmPath: true) : null;
        exists = file != null;
        if (!exists && Native.IsReparsePoint(dest, out exists))
            throw new IOException("资源目录含目录链接：" + relative);
        if (file == null && exists && inspect) file = Native.TryStat(dest, confirmPath: true);
        // An exact resolved parent also confirms the root prefix for a missing leaf.
        if (file != null || !exists && IsCanonical(Path.GetDirectoryName(dest)!)) return dest;
        if (!IsCanonical(root) || !Inside(Canonical(dest), root))
            throw new IOException("资源路径越界：" + relative);
        return dest;
    }
    // Read guards open the leaf with OPEN_REPARSE_POINT and check it on the handle.
    internal static string ReadPath(string root, string relative)
    {
        ValidateRelative(relative);
        Span<char> name = relative.Length <= 512 ? stackalloc char[relative.Length] : new char[relative.Length];
        relative.AsSpan().Replace(name, '/', '\\');
        string path = Path.Join(root, name);
        return CheckParents(path, path.Length - relative.Length);
    }
    internal static string CheckParents(string path, int start)
    {
        for (int i = start; i < path.Length; i++)
            if (path[i] == '\\' && Native.IsReparsePoint(path, out _, i))
                throw new IOException("资源目录含目录链接：" + path[start..]);
        return path;
    }
    static bool InvalidName(ReadOnlySpan<char> part)
    {
        if (part[^1] is ' ' or '.') return true;
        int dot = part.IndexOf('.');
        if (dot >= 0) part = part[..dot];
        if (part.Length is not (3 or 4)) return false;
        Span<char> name = stackalloc char[4];
        if (part.ToUpperInvariant(name) != part.Length) return false;
        return part.Length == 3 ? name[..3] is "CON" or "PRN" or "AUX" or "NUL"
            : name[..3] is "COM" or "LPT" && name[3] is >= '0' and <= '9';
    }
    public static IEnumerable<string> Files(string root, CancellationToken token = default)
    {
        foreach (var (path, directory, _) in Walk(root, token, identify: false))
            if (!directory) yield return path;
    }
    internal static IEnumerable<(string Path, bool Directory, string? Id)> Walk(string root, CancellationToken token, bool identify)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) yield break;
        if (Native.IsReparsePoint(root))
            throw new IOException("目录中存在链接，已停止：" + root);
        OperationMetrics.Current?.Scan();
        var entries = new FileSystemEnumerable<(string, FileAttributes)>(root,
            static (ref file) => (file.ToSpecifiedFullPath(), file.Attributes),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
        foreach (var (p, listed) in entries)
        {
            token.ThrowIfCancellationRequested();
            // Deletion inventories still require fresh attributes and identity on the same handle.
            var attributes = listed;
            string? id = identify ? Native.CleanupId(p, out attributes) : null;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录中存在链接，已停止：" + p);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            yield return (p, directory, id);
            if (directory)
                foreach (var q in Walk(p, token, identify)) yield return q;
        }
    }
    public static void DeleteTree(string path, string expectedParent, CancellationToken token = default, Action<string>? progress = null)
        => DeleteTree(path, expectedParent, token, progress, null);
    internal static long DeleteTree(string path, string expectedParent, CancellationToken token, Action<string>? progress,
        string? expectedId, Action? beforeDelete = null,
        (string Marker, Func<string, string, bool> Owns)? inventory = null)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(path) is not { } parent || !Equal(parent, expectedParent))
            throw new IOException("清理目录超出预期范围。");
        token.ThrowIfCancellationRequested();
        string? rootId = Native.DirectoryId(path);
        if (expectedId != null && rootId != expectedId) throw new IOException("清理目录已被替换：" + path);
        if (rootId == null)
        {
            if (!IsCanonical(path)) throw new IOException("清理目录超出预期范围。");
            return 0;
        }
        var directories = new List<(string Path, string Id)> { (path, rootId) };
        var files = new List<(string Path, string Id)>();
        string? markerId = null;
        // Check every file under its inventory handle. Reopen each file for the deletion pass.
        foreach (var (entry, directory, id) in Walk(path, token, identify: true))
        {
            if (!directory && inventory is { } list && !list.Owns(entry, id!)) throw new IOException("暂存文件归属发生变化：" + entry);
            if (!directory && entry == inventory?.Marker) markerId = id;
            else (directory ? directories : files).Add((entry, id!));
            progress?.Invoke("检查清理目录：" + entry);
        }
        // Keep the ownership record through interrupted cleanup.
        if (inventory is { } tracked)
            files.Add((tracked.Marker, markerId ?? throw new IOException("暂存记录已丢失。")));
        beforeDelete?.Invoke();
        // A parent may have been replaced while walking its children.
        foreach (var (directory, id) in directories)
        {
            token.ThrowIfCancellationRequested();
            if (Native.DirectoryId(directory) != id) throw new IOException("清理目录已被替换：" + directory);
        }
        long Delete((string Path, string Id) item, string label)
        {
            token.ThrowIfCancellationRequested();
            long bytes = Native.DeleteName(item.Path, item.Id, measure: true);
            progress?.Invoke(label + item.Path);
            return bytes;
        }
        long removed = 0;
        foreach (var file in files) removed += Delete(file, "清理文件：");
        directories.Reverse();
        foreach (var directory in directories) Delete(directory, "清理目录：");
        return removed;
    }
    public static string Version(string root) => ConfigValue(root, "game_version");
    public static string ConfigValue(string root, string key) => ReadConfig(root, key).GetValueOrDefault(key, "");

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

    internal static string? ConfigKey(string raw, ref bool general, out ReadOnlySpan<char> value)
    {
        var line = raw.AsSpan().Trim().TrimStart('\uFEFF');
        value = default;
        if (line is ['[', ..]) general = line.Equals("[General]", StringComparison.OrdinalIgnoreCase);
        int equal = general ? line.IndexOf('=') : -1;
        if (equal < 0) return null;
        value = line[(equal + 1)..].Trim();
        return line[..equal].Trim().ToString();
    }

    internal static Dictionary<string, string> ReadConfig(string root, string? only = null)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(root, "config.ini");
        if (!File.Exists(path)) return values;
        bool general = false;
        foreach (string line in File.ReadLines(path))
        {
            string? key = ConfigKey(line, ref general, out var value);
            if (key == null || only != null && !key.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            values.TryAdd(key, value.ToString()); // First occurrence wins, even if empty.
            if (only != null) break;
        }
        return values;
    }
}
