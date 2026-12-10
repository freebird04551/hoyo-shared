using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace GenshinShared.Core;

public sealed record Candidate(string Region, string Path, string Version, string Source, string Launcher);
public sealed record DiscoveryResult(string WorkRoot, string GlobalDir, string CnDir, bool ExistingProfile, List<Candidate> Candidates, List<string> Notes)
{
    public string BiliDir { get; init; } = "";
}

public static class Discovery
{
    public static string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GenshinShared", "profile.json");
    static ReadOnlySpan<byte> Blob(ReadOnlySpan<byte> bytes, ref int pos)
    {
        int n = checked((int)BinaryData.Varint(bytes, ref pos));
        if (n > bytes.Length - pos)
            throw new InvalidDataException("记录长度无效。");
        var b = bytes.Slice(pos, n);
        pos += n;
        return b;
    }
    // HYP's local MMKV map: four-byte payload length, placeholder varint,
    // key/value pairs. Last write wins; empty values are tombstones.
    public static JsonDocument? ReadLauncher(byte[] bytes, string biz)
    {
        if (bytes.Length < 5)
            throw new InvalidDataException("启动器记录过短。");
        int end = checked(4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        if (end > bytes.Length)
            throw new InvalidDataException("启动器记录截断。");
        var data = bytes.AsSpan(0, end);
        int pos = 4;
        BinaryData.Varint(data, ref pos);
        byte[]? found = null;
        while (pos < end)
        {
            string key = Encoding.UTF8.GetString(Blob(data, ref pos));
            var value = Blob(data, ref pos);
            if (key == biz)
                found = value.Length == 0 ? null : value.ToArray();
        }
        if (found is null)
            return null;
        pos = 0;
        var json = Blob(found, ref pos);
        if (pos != found.Length)
            throw new InvalidDataException("启动器记录格式变化。");
        return JsonDocument.Parse(json.ToArray());
    }
    public static bool IsBili(string path) => Paths.ConfigValue(path, "channel") == "14" && (Directory.Exists(Path.Combine(path, "YuanShen_Data")) || File.Exists(Path.Combine(path, "YuanShen.exe")));
    public static bool ValidClient(string path, string region)
    {
        var client = Clients.Get(region);
        return File.Exists(Path.Combine(path, client.Executable)) && Directory.Exists(Path.Combine(path, client.DataDirectory)) && Paths.Version(path).Length > 0
            && (region == "global" || (region == "bili" ? IsBili(path) : !IsBili(path)));
    }
    public static DiscoveryResult Find(string? explicitRoot = null)
    {
        List<Candidate> candidates = [];
        List<string> notes = [];
        List<string> roots = [];
        void Add(string region, string? p, string source, string launcher = "")
        {
            if (string.IsNullOrWhiteSpace(p))
                return;
            try
            {
                p = Paths.Canonical(p);
                if ((ValidClient(p, region) || (region == "bili" && Directory.Exists(p) && IsBili(p))) && !candidates.Any(x => x.Region == region && Paths.Equal(x.Path, p)))
                    candidates.Add(new(region, p, Paths.Version(p), source, launcher));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception) { notes.Add(source + "：无法检查目录。"); }
        }
        void Root(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(Path.Combine(p, "Data", "settings.json")) && !roots.Any(x => Paths.Equal(x, p)))
                roots.Add(Paths.Canonical(p));
        }
        Root(explicitRoot);
        Root(Environment.GetEnvironmentVariable("GENSHIN_SHARED_ROOT"));
        string exe = Environment.ProcessPath ?? AppContext.BaseDirectory;
        var dir = Path.GetDirectoryName(exe)!;
        Root(dir);
        Root(Path.GetDirectoryName(dir));
        try
        {
            var profile = Json.Read<Dictionary<string, string>>(ProfilePath);
            if (profile != null && profile.TryGetValue("root", out var p))
                Root(p);
        }
        catch (Exception e) when (e is IOException or JsonException) { notes.Add("已忽略损坏的用户目录记录。"); }
        foreach (var spec in new[] { ("cn", "miHoYo", "1_1", "hk4e_cn"), ("global", "Cognosphere", "1_0", "hk4e_global"), ("bili", "miHoYo", @"standalone\14_0\hk4e_cn\umfgRO5gh5", "hk4e_cn") })
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), spec.Item2, "HYP", spec.Item3, "data", "gamedata.dat");
            if (!File.Exists(file))
                continue;
            try
            {
                using var record = ReadLauncher(File.ReadAllBytes(file), spec.Item4);
                if (record is null)
                    continue;
                foreach (var key in new[] { "installPath", "persistentInstallPath" })
                    if (record.RootElement.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String)
                        Add(spec.Item1, p.GetString(), "官方启动器安装记录");
            }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or OverflowException or UnauthorizedAccessException) { notes.Add(spec.Item2 + " 启动器记录无法解析，将尝试注册表和常用目录。"); }
        }
        List<string> launchers = [];
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var registry = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = registry.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstall is null)
                        continue;
                    foreach (var key in uninstall.GetSubKeyNames())
                    {
                        using var item = uninstall.OpenSubKey(key);
                        string name = item?.GetValue("DisplayName") as string ?? "";
                        if (!new[] { "HoYoPlay", "米哈游启动器", "Genshin", "原神" }.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (item?.GetValue("InstallLocation") is not string location || !Directory.Exists(location))
                            continue;
                        if (File.Exists(Path.Combine(location, "launcher.exe")))
                            launchers.Add(Path.Combine(location, "launcher.exe"));
                        foreach (var p in new[] { location, Path.Combine(location, "games", "Genshin Impact game") })
                        {
                            Add("cn", p, "启动器注册表", Path.Combine(location, "launcher.exe"));
                            Add("global", p, "启动器注册表", Path.Combine(location, "launcher.exe"));
                            Add("bili", p, "启动器注册表", Path.Combine(location, "launcher.exe"));
                        }
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { notes.Add("部分安装记录不可读，已跳过。"); }
            }
        // Bounded paths only. No recursive full-disk traversal or account databases.
        foreach (var drive in DriveInfo.GetDrives().Where(x => x.IsReady && x.DriveType == DriveType.Fixed))
        {
            foreach (var relative in new[] { @"Games\Genshin", @"Games\GenshinShared", @"Program Files\HoYoPlay", @"Program Files\miHoYo Launcher", @"Program Files\Genshin Impact bilibili", @"Genshin Impact bilibili", @"HoYoPlay", @"miHoYo Launcher" })
            {
                string p = Path.Combine(drive.RootDirectory.FullName, relative);
                Root(p);
                foreach (var q in new[] { p, Path.Combine(p, "Global"), Path.Combine(p, "CN"), Path.Combine(p, "games", "Genshin Impact game") })
                {
                    Add("cn", q, "常用安装目录");
                    Add("global", q, "常用安装目录");
                    Add("bili", q, "常用安装目录");
                }
                string l = Path.Combine(p, "launcher.exe");
                if (File.Exists(l))
                    launchers.Add(l);
            }
        }
        foreach (var c in candidates.ToArray())
            Root(Path.GetDirectoryName(c.Path));
        foreach (var root in roots.ToArray())
        {
            try
            {
                var s = Settings.Load(root);
                Add("cn", s.CnDir, "现有工作目录", s.CnLauncher);
                Add("global", s.GlobalDir, "现有工作目录", s.GlobalLauncher);
                if (s.BiliDir.Length > 0)
                    Add("bili", s.BiliDir, "现有工作目录", s.BiliLauncher);
            }
            catch (Exception e) when (e is IOException or JsonException or ArgumentException or System.ComponentModel.Win32Exception) { notes.Add("工作目录配置无效：" + e.Message); roots.Remove(root); }
        }
        string work = roots.FirstOrDefault() ?? "";
        Settings? config = work.Length > 0 ? Settings.Load(work) : null;
        string cn = config?.CnDir ?? candidates.FirstOrDefault(x => x.Region == "cn")?.Path ?? "";
        string global = config?.GlobalDir ?? candidates.FirstOrDefault(x => x.Region == "global")?.Path ?? "";
        string bili = config?.BiliDir.Length > 0 ? config.BiliDir : candidates.FirstOrDefault(x => x.Region == "bili")?.Path ?? "";
        if (work.Length == 0)
        {
            string? anchor = cn.Length > 0 ? cn : global.Length > 0 ? global : bili.Length > 0 ? bili : null;
            if (anchor != null)
            {
                work = Path.Combine(Path.GetPathRoot(anchor)!, "Games", "GenshinShared");
                int n = 2;
                string proposed = work;
                while (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any())
                    work = proposed + "-" + n++;
            }
            else
                notes.Add("未找到完整游戏，请选择任一已安装客户端。工作目录建议放在该游戏的 NTFS 分区。");
        }
        if (work.Length > 0)
        {
            if (cn.Length == 0)
                cn = Path.Combine(work, "CN");
            if (global.Length == 0)
                global = Path.Combine(work, "Global");
        }
        // Match launcher ownership by its parent directory name; never guess an EXE elsewhere.
        for (int i = 0; i < candidates.Count; i++)
            if (!File.Exists(candidates[i].Launcher))
            {
                string word = candidates[i].Region switch { "cn" => "miHoYo", "bili" => "bilibili", _ => "HoYoPlay" };
                candidates[i] = candidates[i] with
                {
                    Launcher = launchers.FirstOrDefault(x => x.Contains(word, StringComparison.OrdinalIgnoreCase)) ?? ""
                };
            }
        return new(work, global, cn, config != null, candidates, notes.Distinct().ToList()) { BiliDir = bili };
    }
    public static Settings Use(DiscoveryResult result, string work, string global, string cn, string? bili = null)
    {
        work = Paths.Canonical(work);
        global = Paths.Canonical(global);
        cn = Paths.Canonical(cn);
        if (bili != null && bili.Length > 0)
            bili = Paths.Canonical(bili);
        if (File.Exists(Path.Combine(work, "Data", "settings.json")))
        {
            var existing = Settings.Load(work);
            if (!Paths.Equal(existing.GlobalDir, global) || !Paths.Equal(existing.CnDir, cn))
                throw new IOException("已有配置与界面路径不一致，请重新识别或选择新工作目录。");
            if (bili != null && !string.Equals(existing.BiliDir, bili, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(Path.Combine(existing.DataDir, "csharp-transaction.json")) || File.Exists(Path.Combine(existing.DataDir, "auto-transaction.json")))
                    throw new IOException("请先完成已有更新，再修改 B服配置。");
                if (existing.BiliDir.Length > 0 && bili.Length > 0)
                    throw new IOException("B服已有配置，请先通过启动器完成目录迁移。");
                string path = bili.Length == 0 ? "" : Paths.Canonical(bili);
                if (path.Length > 0 && Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any() && !IsBili(path))
                    throw new IOException("所选目录不是 B服安装目录。");
                existing = existing with { BiliDir = path, BiliLauncher = result.Candidates.FirstOrDefault(x => x.Region == "bili" && Paths.Equal(x.Path, path))?.Launcher ?? "" };
                existing.Validate();
                Json.Write(Path.Combine(existing.DataDir, "settings.json"), existing);
            }
            Json.Write(ProfilePath, new
            {
                root = work
            });
            return existing;
        }
        if (!ValidClient(global, "global") && !ValidClient(cn, "cn") && (string.IsNullOrEmpty(bili) || !ValidClient(bili, "bili")))
            throw new IOException("至少需要一服完整安装的游戏。");
        foreach (var spec in new[] { (global, "global"), (cn, "cn") })
            if (Directory.Exists(spec.Item1) && Directory.EnumerateFileSystemEntries(spec.Item1).Any() && !ValidClient(spec.Item1, spec.Item2))
                throw new IOException("未安装的一服目标目录必须为空。");
        var c = Settings.Create(work, global, cn) with
        {
            BiliDir = string.IsNullOrEmpty(bili) ? "" : Paths.Canonical(bili),
            BiliLauncher = result.Candidates.FirstOrDefault(x => x.Region == "bili" && bili != null && bili.Length > 0 && Paths.Equal(x.Path, bili))?.Launcher ?? "",
            CnLauncher = result.Candidates.FirstOrDefault(x => x.Region == "cn" && Paths.Equal(x.Path, cn))?.Launcher ?? "",
            GlobalLauncher = result.Candidates.FirstOrDefault(x => x.Region == "global" && Paths.Equal(x.Path, global))?.Launcher ?? ""
        };
        c.Validate();
        if (c.BiliDir.Length > 0 && Directory.Exists(c.BiliDir) && Directory.EnumerateFileSystemEntries(c.BiliDir).Any() && !IsBili(c.BiliDir))
            throw new IOException("所选目录不是 B服安装目录。");
        foreach (var p in new[] { c.SharedDir, c.DataDir, c.CacheDir, c.BackupDir, Path.Combine(work, "Manager") })
            if (Directory.Exists(p) && Directory.EnumerateFileSystemEntries(p).Any())
                throw new IOException("管理目录含未知文件，请选择空目录或导入已有配置。");
        foreach (var p in new[] { c.SharedDir, c.DataDir, c.CacheDir, c.BackupDir, Path.Combine(work, "Manager") })
            Directory.CreateDirectory(p);
        Json.Write(Path.Combine(c.DataDir, "settings.json"), c);
        Json.Write(ProfilePath, new
        {
            root = work
        });
        return c;
    }
}
