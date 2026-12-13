using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : default;
    internal static T? ReadCache<T>(string path)
    {
        try
        { return Read<T>(path); }
        catch (JsonException) { return default; }
    }
    public static void Write<T>(string path, T value, bool durable = false)
        => WriteAtomic(path, file => JsonSerializer.Serialize(file, value, Options), durable);
    internal static void WriteIfChanged<T>(string path, T value, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (!SameContents(path, content, token))
            WriteAtomic(path, file => file.Write(content), false, token);
    }
    static bool SameContents(string path, ReadOnlySpan<byte> content, CancellationToken token)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            if (file.Length != content.Length)
                return false;
            Span<byte> buffer = stackalloc byte[4096];
            int offset = 0;
            while (offset < content.Length)
            {
                token.ThrowIfCancellationRequested();
                int read = file.Read(buffer[..Math.Min(buffer.Length, content.Length - offset)]);
                if (read == 0 || !buffer[..read].SequenceEqual(content.Slice(offset, read)))
                    return false;
                offset += read;
            }
            token.ThrowIfCancellationRequested();
            return file.ReadByte() == -1;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    static void WriteAtomic(string path, Action<FileStream> write, bool durable, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(file);
                file.Flush(durable);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Settings
{
    [JsonRequired] public string GameId { get; init; } = "";
    [JsonRequired]
    public List<ClientPath> Clients { get; init; } = [];
    public string SharedDir { get; init; } = "";
    public string CacheDir { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string DataDir { get; init; } = "";
    public string ResourceDownloadSource { get; init; } = "cn";
    public string[] Languages { get; init; } = ["zh-cn"];
    [JsonRequired] public int LayoutVersion { get; init; } = 3;
    [JsonIgnore] public string Root => Path.GetDirectoryName(DataDir)!;
    [JsonIgnore] public GameDefinition Game => GameCatalog.Get(GameId);
    [JsonIgnore] public string ScopeName => Clients.Count switch { 0 => "无管理客户端", 1 => "客户端", 2 => "两服", 3 => "三服", int count => count + "个客户端" };
    [JsonIgnore]
    public IReadOnlyList<ClientInstall> ClientsInOrder => Clients.Select(x => new ClientInstall(Game.Client(x.Id), x.Directory)).ToArray();
    public string ClientDirectory(string id) => Clients.Single(x => x.Id == id).Directory;
    public static Settings Load(string root)
    {
        Settings c;
        try
        { c = Json.Read<Settings>(Path.Combine(root, "Data", "settings.json")) ?? throw new IOException("此资源目录尚未设置，请先选择游戏目录并保存。"); }
        catch (JsonException error) { throw new IOException("目录配置无法读取，请保留现有资源并按使用说明恢复配置。", error); }
        c.Validate();
        if (!Paths.Equal(c.DataDir, Path.Combine(root, "Data")))
            throw new IOException("保存的目录设置与当前资源目录不一致，请确认所选目录。");
        return c;
    }
    public static void EnsureCurrent(Settings settings)
    {
        if (File.Exists(Path.Combine(settings.DataDir, "settings.json")) && JsonSerializer.Serialize(Load(settings.Root), Json.Options) != JsonSerializer.Serialize(settings, Json.Options))
            throw new IOException("工作区配置已变化，请重新识别后重试。");
    }
    public static Settings Create(string root, string game, IEnumerable<ClientPath> clients) => new()
    {
        GameId = game,
        Clients = clients.Select(x => x with { Directory = Paths.Canonical(x.Directory) }).ToList(),
        DataDir = Path.Combine(root, "Data"),
        CacheDir = Path.Combine(root, "Cache"),
        BackupDir = Path.Combine(root, "Backups"),
        SharedDir = Path.Combine(root, "Shared")
    };
    public void Validate()
    {
        if (LayoutVersion != 3)
            throw new IOException("配置版本不支持，请使用当前格式的配置。");
        if (string.IsNullOrWhiteSpace(GameId) || !GameCatalog.All.Any(x => x.Id == GameId))
            throw new IOException("配置中的游戏无效，请重新选择资源目录。");
        foreach (string path in new[] { SharedDir, CacheDir, BackupDir, DataDir })
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new IOException("资源目录配置不完整，请保留现有资源并按使用说明恢复配置。");
        if (Clients is not { Count: > 0 })
            throw new IOException("请至少填写一个区服的游戏目录。");
        if (Clients.Any(x => x == null || string.IsNullOrWhiteSpace(x.Id) || string.IsNullOrWhiteSpace(x.Directory)))
            throw new IOException("客户端配置不完整，请检查区服和目录。");
        var clients = ClientsInOrder;
        if (clients.Select(x => x.Info.Id).Distinct().Count() != clients.Count)
            throw new IOException("请至少填写一个区服的游戏目录，同一区服不能重复配置。");
        string[] leaves = [.. clients.Select(x => x.Directory), SharedDir, CacheDir, BackupDir, DataDir];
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
            throw new IOException("各服及资源目录需要位于同一 NTFS 分区。请先在官方启动器中迁移游戏。");
        if (ResourceDownloadSource != "cn")
            throw new IOException("此版本仅支持官服优先下载。");
        if (Languages is not { Length: > 0 } || Languages.Any(x => !new[] { "zh-cn", "en-us", "ja-jp", "ko-kr" }.Contains(x)))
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
    internal static string[] RelativeParts(string relative)
    {
        string[] bits = relative.Replace('\\', '/').Split('/');
        if (bits.Any(x => x.Length == 0 || x is "." or ".." || x.IndexOfAny([':', '\0', '*', '?', '"', '<', '>', '|']) >= 0 || x.EndsWith(' ') || x.EndsWith('.') || IsDevice(x)))
            throw new IOException("资源路径无效：" + relative);
        return bits;
    }
    public static string Safe(string root, string relative)
    {
        string[] bits = RelativeParts(relative);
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
        string p = Path.Combine(root, "config.ini");
        if (!File.Exists(p))
            return "";
        bool general = false;
        foreach (var l in File.ReadLines(p))
        {
            string s = l.Trim().TrimStart('\uFEFF');
            if (s.StartsWith('['))
                general = s.Equals("[General]", StringComparison.OrdinalIgnoreCase);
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
    readonly HashIndex index;
    readonly UsnTracker usn = new();
    readonly object gate = new();
    readonly Dictionary<string, VerifiedFile> heldPatches = new(StringComparer.Ordinal);
    readonly CancellationToken token;
    readonly Action<Entry, long>? progress;
    readonly Stopwatch checkpoint = Stopwatch.StartNew();
    internal TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(30);
    internal void PrepareKeys(IEnumerable<string> keys) { lock (gate) index.Prepare(keys); }
    public Hashes(string data, CancellationToken token = default, Action<Entry, long>? progress = null)
    {
        this.token = token;
        this.progress = progress;
        index = new(data);
        string retired = Paths.Safe(data, "hashes.json");
        if (File.Exists(retired))
            Native.DeleteName(retired);
    }
    internal static string DigestMemory(ReadOnlyMemory<byte> data) => Convert.ToHexStringLower(MD5.HashData(data.Span));
    public static string Digest(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));
    public static string Digest(string path, CancellationToken token = default, Action<long>? progress = null) => ReadDigest(path, token, progress, null, out _);
    static string ReadDigest(string path, CancellationToken token, Action<long>? progress, UsnTracker? tracker, out UsnProbe stamp, long length = -1)
    {
        token.ThrowIfCancellationRequested();
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        return ReadDigest(f, path, token, progress, tracker, out stamp, length < 0 ? f.Length : length);
    }
    static string ReadDigest(FileStream f, string path, CancellationToken token, Action<long>? progress, UsnTracker? tracker, out UsnProbe stamp, long length)
    {
        token.ThrowIfCancellationRequested();
        if (!f.CanWrite && length >= 256L * 1024 * 1024)
        {
            bool direct = DirectReader.Prefer(path, f.SafeFileHandle, length, token);
            f.Position = 0;
            if (direct)
            {
                try
                { string result = DirectReader.Digest(path, length, token, progress, Native.Stat(f.SafeFileHandle).Id); stamp = tracker?.Probe(f.SafeFileHandle, path) ?? default; return result; }
                catch (Win32Exception error) when (error.NativeErrorCode is 1 or 50 or 87) { f.Position = 0; }
            }
        }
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
            stamp = tracker?.Probe(f.SafeFileHandle, path) ?? default;
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    public bool Matches(string p, Entry e, bool force = false, CancellationToken cancellation = default)
    {
        token.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        using var held = BorrowHeld(p, e, cancellation);
        if (held != null)
            return held.Check(force);
        var probe = force ? default : usn.Probe(p);
        if (!force && probe.Key is { } usnKey)
            lock (gate)
                if (index.Get(usnKey) is { } known)
                    return known.Size == e.Size && known.Digest == e.Md5;
        var before = Native.TryStat(p);
        if (before == null || before.Length != e.Size)
            return false;
        lock (gate)
            if (!force && !probe.Available && index.Get(before.Fingerprint) is { } cached)
                return cached.Digest == e.Md5;
        string digest = ReadDigest(p, token, progress == null && !cancellation.CanBeCanceled ? null : read =>
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Invoke(e, read);
        }, usn, out var stamp, before.Length);
        cancellation.ThrowIfCancellationRequested();
        if (Native.TryStat(p)?.Fingerprint != before.Fingerprint)
            throw new IOException("校验期间文件发生变化：" + e.Name);
        Remember(before.Fingerprint, digest, e.Size, stamp.Key);
        return digest == e.Md5;
    }
    void Remember(string key, string digest, long size, string? usnKey)
    {
        lock (gate)
        {
            index.Put(key, digest, size);
            if (usnKey != null)
                index.Put(usnKey, digest, size);
            if (checkpoint.Elapsed >= CheckpointInterval)
                Save();
        }
    }
    internal void PublishVerified(string source, string target, Entry entry, bool link)
    {
        using var verified = VerifyForPublish(source, entry) ?? throw new IOException("发布来源校验失败：" + entry.Name);
        verified.Publish(target, link);
    }
    internal VerifiedFile? OpenForVerification(string source, Entry entry, CancellationToken cancellation = default)
    {
        token.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        var held = BorrowHeld(source, entry, cancellation);
        if (held != null)
            return held;
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        { handle = Native.OpenReadFile(source); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return null; }
        FileStream? file = null;
        try
        {
            file = new(handle, FileAccess.Read, 128 * 1024, false);
            return new(this, file, source, Native.Stat(handle), entry, usn.Probe(handle, source), cancellation);
        }
        catch { file?.Dispose(); handle.Dispose(); throw; }
    }
    internal VerifiedFile? VerifyForPublish(string source, Entry entry, bool force = false, CancellationToken cancellation = default)
    {
        var verified = OpenForVerification(source, entry, cancellation);
        if (verified == null)
            return null;
        try
        { if (verified.Check(force)) return verified; }
        catch { verified.Dispose(); throw; }
        verified.Dispose();
        return null;
    }
    internal bool AlreadyShared(string pool, IReadOnlyList<string> paths, Entry entry)
    {
        using var verified = VerifyForPublish(pool, entry);
        return verified != null && verified.HasLinks(paths);
    }
    VerifiedFile? BorrowHeld(string path, Entry entry, CancellationToken cancellation)
    {
        lock (gate)
        {
            if (heldPatches.Count == 0)
                return null;
            var info = Native.TryStat(path);
            return info != null && heldPatches.TryGetValue(info.Id, out var held) ? held.Borrow(path, entry, cancellation) : null;
        }
    }
    // The caller has proved the whole target digest and read back every written
    // byte under this exclusive file object. Ownership transfers on success.
    internal VerifiedFile HoldPatched(FileStream original, string source, Entry entry, string digest, CancellationToken cancellation)
    {
        if (digest != entry.Md5)
            throw new InvalidDataException("共享更新摘要不匹配。");
        var info = Native.Stat(original.SafeFileHandle);
        if (info.Length != entry.Size)
            throw new IOException("共享文件长度发生变化。");
        var pin = new VerifiedFile(this, original, source, info, entry, usn.Probe(original.SafeFileHandle, source), cancellation, held: true);
        lock (gate)
            heldPatches.Add(info.Id, pin);
        return pin;
    }
    internal sealed class VerifiedFile(Hashes owner, FileStream file, string source, Native.FileInfo info, Entry entry, UsnProbe stamp, CancellationToken cancellation,
        VerifiedFile? parent = null, bool held = false) : IDisposable
    {
        readonly bool exclusive = held;
        bool verified = held, published;
        public bool SizeMatches => info.Length == entry.Size;
        public string Identity => info.Id;
        public string? Key => stamp.Available ? stamp.Key : info.Fingerprint;
        internal VerifiedFile Borrow(string path, Entry requested, CancellationToken token) => new(owner, file, path, info, requested, stamp, token, this);
        void Current()
        {
            owner.token.ThrowIfCancellationRequested();
            cancellation.ThrowIfCancellationRequested();
            if (Native.Stat(file.SafeFileHandle).Fingerprint != info.Fingerprint || Native.TryStat(source)?.Fingerprint != info.Fingerprint)
                throw new IOException("校验期间文件发生变化：" + entry.Name);
        }
        public bool Check(bool force = false)
        {
            if (parent == null)
                return CheckCore(force);
            lock (owner.gate)
            {
                parent.Current();
                if (force)
                    return CheckCore(true);
                Current();
                return verified = parent.verified && entry.Md5 == parent.entryDigest && SizeMatches;
            }
        }
        string entryDigest => entry.Md5;
        VerifiedHash? Cached()
        {
            lock (owner.gate)
                return Key is { } key ? owner.index.Get(key) : null;
        }
        internal bool? KnownMatch()
        {
            Current();
            var cached = Cached();
            return cached is { } known ? known.Digest == entry.Md5 && known.Size == entry.Size : null;
        }
        bool CheckCore(bool force)
        {
            owner.token.ThrowIfCancellationRequested();
            cancellation.ThrowIfCancellationRequested();
            if (!SizeMatches)
                return false;
            if (exclusive && !force)
            { Current(); return verified; }
            VerifiedHash? cached = force ? null : Cached();
            string digest;
            if (cached != null)
                digest = cached.Value.Digest;
            else
            {
                file.Position = 0;
                digest = ReadDigest(file, source, owner.token, read =>
                { cancellation.ThrowIfCancellationRequested(); owner.progress?.Invoke(entry, read); }, owner.usn, out stamp, info.Length);
            }
            Current();
            if (cached == null)
                owner.Remember(info.Fingerprint, digest, info.Length, stamp.Key);
            verified = digest == entry.Md5 && (cached == null || cached.Value.Size == entry.Size);
            return verified;
        }
        public bool HasLinks(IReadOnlyList<string> paths)
        {
            if (!verified)
                throw new InvalidOperationException("文件尚未校验。");
            foreach (string path in paths)
            {
                owner.token.ThrowIfCancellationRequested();
                cancellation.ThrowIfCancellationRequested();
                if (Native.TryStat(path)?.Fingerprint != info.Fingerprint)
                    return false;
            }
            Current();
            return true;
        }
        public void Publish(string target, bool link)
        {
            if (!verified || published)
                throw new InvalidOperationException("校验结果不可发布。");
            Current();
            if (link)
                Native.LinkVerified(source, target, info.Id);
            else
                File.Move(source, target, true);
            var after = Native.Stat(target);
            if (after.Id != info.Id)
                throw new IOException("发布目标在处理期间发生变化：" + entry.Name);
            owner.Remember(after.Fingerprint, entry.Md5, entry.Size, owner.usn.Probe(file.SafeFileHandle, target).Key);
            published = true;
        }
        public void Dispose()
        {
            if (parent != null)
                return;
            if (exclusive)
                lock (owner.gate)
                    if (owner.heldPatches.GetValueOrDefault(info.Id) == this)
                        owner.heldPatches.Remove(info.Id);
            file.Dispose();
        }
    }
    public void Save()
    {
        lock (gate)
        {
            index.Save();
            checkpoint.Restart();
        }
    }
    public void Keep(IEnumerable<string> files, Action<Native.FileInfo>? observed = null)
    {
        var live = new HashSet<string>();
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            if (Native.TryStat(file) is { } info)
            {
                observed?.Invoke(info);
                live.Add(info.Fingerprint);
                if (usn.Probe(file).Key is { } key)
                    live.Add(key);
            }
        }
        lock (gate)
        {
            index.Keep(live);
        }
    }
    public void Dispose() { lock (gate) { try { index.Dispose(); } finally { usn.Dispose(); } } }
}
