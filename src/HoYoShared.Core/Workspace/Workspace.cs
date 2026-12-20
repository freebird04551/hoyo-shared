using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorkspaceSettings
{
    [JsonRequired] public int LayoutVersion { get; init; } = 4;
    [JsonRequired] public string GameId { get; init; } = "";
    [JsonRequired] public IReadOnlyList<ClientPath> Clients { get; init; } = [];
    [JsonRequired] public IReadOnlyList<string> Languages { get; init; } = ["zh-cn"];
}

public sealed class Workspace
{
    public WorkspaceSettings Config { get; }
    public WorkspaceLayout Layout { get; }
    public string Root => Layout.Root;
    public string SharedDir => Layout.SharedDir;
    public string DataDir => Layout.DataDir;
    public string CacheDir => Layout.CacheDir;
    public string BackupDir => Layout.BackupDir;
    public string GameId => Config.GameId;
    public GameDefinition Game { get; }
    public IReadOnlyList<ClientPath> Clients => Config.Clients;
    public IReadOnlyList<ClientInstall> ClientsInOrder { get; }
    internal IEnumerable<ClientInstall> ClientsCnFirst => ClientsInOrder.OrderByDescending(client => client.Info.Id == "cn");
    public string ScopeName => Clients.Count switch { 1 => "客户端", 2 => "两服", 3 => "三服", int count => count + "个客户端" };
    public string ClientDirectory(string id) => Clients.Single(x => x.Id == id).Directory;
    readonly bool persisted;

    internal Workspace(string root, WorkspaceSettings config, bool persisted = false)
    {
        if (config.LayoutVersion != 4)
            throw new IOException("仅支持第 4 版配置，请选择新的空资源目录。");
        Game = GameCatalog.All.SingleOrDefault(x => x.Id == config.GameId)
            ?? throw new IOException("配置中的游戏无效，请重新选择资源目录。");
        if (config.Clients is not { Count: > 0 } || config.Clients.Any(x => x == null ||
            string.IsNullOrWhiteSpace(x.Id) || string.IsNullOrWhiteSpace(x.Directory)))
            throw new IOException("请至少填写一个完整的客户端目录。");
        if (config.Clients.Select(x => x.Id).Distinct().Count() != config.Clients.Count)
            throw new IOException("同一区服不能重复配置。");
        if (config.Languages is not { Count: > 0 } || config.Languages.Any(x => x is not ("zh-cn" or "en-us" or "ja-jp" or "ko-kr")))
            throw new IOException("语音设置无效，请检查配置中的语音选项。");
        Config = config with
        {
            Clients = Array.AsReadOnly(config.Clients.ToArray()),
            Languages = Array.AsReadOnly(config.Languages.ToArray())
        };
        this.persisted = persisted;
        Layout = new(root, Game);
        ClientsInOrder = Array.AsReadOnly(Clients.Select(x => new ClientInstall(Game.Client(x.Id), x.Directory)).ToArray());
        Validate();
    }

    internal static Workspace Create(string root, string game, IEnumerable<ClientPath> clients) => new(root, new()
    {
        GameId = game,
        Clients = clients.Select(x => x with { Directory = Paths.Canonical(x.Directory) }).ToArray()
    });

    public static Workspace? OpenIfConfigured(string? root)
    {
        if (root == null) return null;
        root = Paths.UserDirectory(root);
        for (string? directory = root; directory is { Length: > 3 }; directory = Path.GetDirectoryName(directory))
            if (WorkspaceLayout.HasPreviousSettings(directory))
                throw new IOException("发现旧版资源目录，请保留原文件并在其外选择新的空目录。旧版未完成的更新须先用原版本恢复。");
        if (!WorkspaceLayout.HasSettings(root)) return null;
        try
        {
            string file = Paths.Safe(root, WorkspaceLayout.SettingsName);
            if (Native.Stat(file).Links != 1) throw new IOException("工作区配置不能使用硬链接。");
            var config = Json.Read<WorkspaceSettings>(file)
                ?? throw new IOException("此资源目录尚未设置，请先选择游戏目录并保存。");
            return new(root, config, true);
        }
        catch (JsonException error) { throw new IOException("无法读取第 4 版配置，请保留原文件并检查资源目录。", error); }
    }

    public static Workspace Load(string root) => OpenIfConfigured(root)
        ?? throw new IOException("此资源目录尚未设置，请先选择游戏目录并保存。");

    public void EnsureCurrent()
    {
        if (!persisted && !File.Exists(Layout.ConfigFile)) return;
        var current = Load(Root);
        if (current.GameId != GameId || !current.Clients.SequenceEqual(Clients) || !current.Config.Languages.SequenceEqual(Config.Languages))
            throw new IOException("工作区配置已变化，请重新识别后重试。");
    }

    public bool TryWriteErrorLog(Exception error)
    {
        try
        {
            EnsureCurrent();
            if (File.Exists(Layout.TransactionFile) || File.Exists(Layout.PatchJournal)) return false;
            string path = Paths.Safe(Layout.Logs, "hoyo-last-error.log");
            byte[] bytes = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(error.ToString());
            Json.WriteAtomic(path, open => open().Write(bytes), durable: false);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException) { return false; }
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Root) || !Path.IsPathFullyQualified(Root) || Paths.Equal(Root, Path.GetPathRoot(Root)!)
            || !Paths.Equal(Root, Paths.Canonical(Root)) || Clients.Any(x => Paths.Inside(Root, x.Directory)))
            throw new IOException("请选择独立的资源目录。");
        string[] leaves = [.. Clients.Select(x => x.Directory), .. Layout.ManagedDirectories];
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
    }
}
