using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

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
    public string GameId { get; init; } = "genshin";
    public List<ClientPath> Clients { get; init; } = [];
    public string GlobalDir { get; init; } = "";
    public string CnDir { get; init; } = "";
    public string BiliDir { get; init; } = "";
    public string SharedDir { get; init; } = "";
    public string CacheDir { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string DataDir { get; init; } = "";
    public string ResourceDownloadSource { get; init; } = "cn";
    public string[] Languages { get; init; } = ["zh-cn"];
    public int LayoutVersion { get; init; } = 2;
    [JsonIgnore] public string Root => Path.GetDirectoryName(DataDir)!;
    [JsonIgnore] public GameDefinition Game => GameCatalog.Get(GameId);
    [JsonIgnore] public string ScopeName => ClientsInOrder.Count switch { 0 => "无管理客户端", 1 => "客户端", 2 => "两服", 3 => "三服", int count => count + "个客户端" };
    [JsonIgnore]
    public IReadOnlyList<ClientInstall> ClientsInOrder => Clients.Count > 0
        ? Clients.Select(x => new ClientInstall(Game.Client(x.Id), x.Directory)).ToArray()
        : GameId == "genshin" ? BiliDir.Length == 0
            ? [new(Game.Client("global"), GlobalDir), new(Game.Client("cn"), CnDir)]
            : [new(Game.Client("global"), GlobalDir), new(Game.Client("cn"), CnDir), new(Game.Client("bili"), BiliDir)]
        : [];
    public static Settings Load(string root)
    {
        var c = Json.Read<Settings>(Path.Combine(root, "Data", "settings.json")) ?? throw new IOException("此管理目录尚未设置，请先选择游戏目录并保存。");
        c.Validate();
        if (!Paths.Equal(c.DataDir, Path.Combine(root, "Data")))
            throw new IOException("保存的目录设置与当前管理目录不一致，请确认所选目录。");
        string legacy = Path.Combine(c.DataDir, "client-management.json");
        if (File.Exists(legacy))
        {
            using var record = JsonDocument.Parse(File.ReadAllText(legacy));
            if (record.RootElement.ValueKind != JsonValueKind.Object || !record.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != 0)
                throw new IOException("工作区仍含旧版暂停记录，请先使用旧版处理后再升级，避免误补回客户端。");
        }
        return c;
    }
    public static void EnsureCurrent(Settings settings)
    {
        if (File.Exists(Path.Combine(settings.DataDir, "settings.json")) && JsonSerializer.Serialize(Load(settings.Root), Json.Options) != JsonSerializer.Serialize(settings, Json.Options))
            throw new IOException("工作区配置已变化，请重新识别后重试。");
    }
    public static Settings Create(string root, string global, string cn) => new() { GlobalDir = Paths.Canonical(global), CnDir = Paths.Canonical(cn), DataDir = Path.Combine(root, "Data"), CacheDir = Path.Combine(root, "Cache"), BackupDir = Path.Combine(root, "Backups"), SharedDir = Path.Combine(root, "Shared") };
    public static Settings Create(string root, string game, IEnumerable<ClientPath> clients) => new()
    {
        GameId = game,
        Clients = clients.Select(x => x with { Directory = Paths.Canonical(x.Directory) }).ToList(),
        DataDir = Path.Combine(root, "Data"), CacheDir = Path.Combine(root, "Cache"), BackupDir = Path.Combine(root, "Backups"), SharedDir = Path.Combine(root, "Shared"),
        LayoutVersion = 3
    };
    public void Validate()
    {
        var clients = ClientsInOrder;
        if (clients.Count == 0 || clients.Select(x => x.Info.Id).Distinct().Count() != clients.Count)
            throw new IOException("请至少填写一个区服的游戏目录，同一区服不能重复配置。");
        string[] leaves = [.. clients.Select(x => x.Directory), SharedDir, CacheDir, BackupDir, DataDir, Path.Combine(Root, "Manager")];
        foreach (string p in leaves)
        {
            if (string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p) || Paths.Equal(p, Path.GetPathRoot(p)!))
                throw new IOException("请选择独立的文件夹，不要直接使用磁盘根目录。");
            if (!Paths.Equal(p, Paths.Canonical(p)))
                throw new IOException("请选择文件夹的实际位置，不要使用目录链接：" + p);
        }
        for (int i = 0; i < leaves.Length; i++)
            for (int j = i + 1; j < leaves.Length; j++)
                if (Paths.Inside(leaves[i], leaves[j]) || Paths.Inside(leaves[j], leaves[i]))
                    throw new IOException("游戏目录与共享资源、缓存、备份目录不能重叠。");
        var volumes = leaves.Select(Native.Volume).ToArray();
        if (volumes.Any(x => x.Serial != volumes[0].Serial || x.Format != "NTFS"))
            throw new IOException("各服及管理目录需要位于同一 NTFS 分区。请先在官方启动器中迁移游戏。");
        if (ResourceDownloadSource != "cn")
            throw new IOException("此版本仅支持官服优先下载。");
        if (Languages.Length == 0 || Languages.Any(x => !new[] { "zh-cn", "en-us", "ja-jp", "ko-kr" }.Contains(x)))
            throw new IOException("语音设置无效，请检查配置中的语音选项。");
    }
}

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
    public static IEnumerable<string> Files(string root, CancellationToken token = default, Action<string>? visited = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
            yield break;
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
            if (Directory.Exists(entry)) directories.Add(entry);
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
    public static string ConfigValue(string root, string key, string section = "General")
    {
        string p = Path.Combine(root, "config.ini");
        if (!File.Exists(p))
            return "";
        bool general = false;
        foreach (var l in File.ReadLines(p))
        {
            string s = l.Trim().TrimStart('\uFEFF');
            if (s.StartsWith('['))
                general = s.Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase);
            int equal = s.IndexOf('=');
            if (general && equal >= 0 && s[..equal].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return s[(equal + 1)..].Trim();
        }
        return "";
    }
}

public sealed class Hashes : IDisposable
{
    public static bool IsDigest(string value) => value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    readonly string path; readonly Dictionary<string, string> values; readonly Dictionary<string, string> legacy;
    readonly CancellationToken token;
    readonly Action<Entry, long>? progress;
    readonly Stopwatch checkpoint = Stopwatch.StartNew();
    int unsaved;
    public Hashes(string data, string cacheName = "csharp-hash-cache.json", CancellationToken token = default, Action<Entry, long>? progress = null)
    {
        this.token = token;
        this.progress = progress;
        path = Path.Combine(data, cacheName);
        values = Json.Read<Dictionary<string, string>>(path) ?? [];
        legacy = Json.Read<Dictionary<string, string>>(Path.Combine(data, "hash-cache.json")) ?? [];
    }
    public static string Digest(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));
    public static string Digest(string path, CancellationToken token = default, Action<long>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long read = 0;
            progress?.Invoke(0);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = f.Read(buffer, 0, buffer.Length);
                if (count == 0)
                    break;
                hash.AppendData(buffer, 0, count);
                read += count;
                progress?.Invoke(read);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    public bool Matches(string p, Entry e, bool force = false)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(p))
            return false;
        var before = Native.Stat(p);
        if (before.Length != e.Size)
            return false;
        if (!force && values.TryGetValue(before.Fingerprint, out var cached))
            return cached == e.Md5;
        if (!force && legacy.TryGetValue(before.LegacyKey, out var imported))
        {
            Remember(before.Fingerprint, imported);
            return imported == e.Md5;
        }
        string digest = Digest(p, token, progress == null ? null : read => progress(e, read));
        if (Native.Stat(p).Fingerprint != before.Fingerprint)
            throw new IOException("校验期间文件发生变化：" + e.Name);
        Remember(before.Fingerprint, digest);
        return digest == e.Md5;
    }
    void Remember(string key, string digest)
    {
        values[key] = digest;
        if (++unsaved >= 64 || checkpoint.Elapsed >= TimeSpan.FromSeconds(5))
            Save();
    }
    public void Save()
    {
        if (unsaved == 0)
            return;
        Json.Write(path, values);
        unsaved = 0;
        checkpoint.Restart();
    }
    public void Dispose() => Save();
}
