using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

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
