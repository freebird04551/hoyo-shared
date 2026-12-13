using HoYoShared.Core;

namespace HoYoShared.App;

internal sealed class ClientField(ClientInfo client, string directory)
{
    public string Id => client.Id;
    public string Title => client.Name + "客户端";
    public string Directory { get; set; } = directory;

    public bool Changed(Workspace settings)
    {
        string saved = settings.Clients.FirstOrDefault(x => x.Id == Id)?.Directory ?? "";
        return saved.Length == 0 ? Directory.Length > 0 : Directory.Length == 0 || !Paths.Equal(saved, Directory);
    }
}

internal sealed record DirectoryPage(GameDefinition Game, Workspace? Config, string Root, ClientField[] Fields,
    string Versions, IReadOnlyList<string> Notes)
{
    public static DirectoryPage Load(DiscoveryResult found, bool suggest) =>
        Create(GameCatalog.Get(found.GameId), found.Workspace, found.WorkRoot, found.ClientDirectories, suggest, found.Notes);

    public static DirectoryPage Empty(GameDefinition game) => Create(game, null, "", [], false, []);
    public static DirectoryPage Saved(Workspace saved) => Create(saved.Game, saved, saved.Root, [], false, []);

    static DirectoryPage Create(GameDefinition game, Workspace? saved, string root, Dictionary<string, string> detected,
        bool suggest, IReadOnlyList<string> notes)
    {
        var installed = saved?.Clients.ToDictionary(x => x.Id, x => x.Directory) ?? detected;
        var paths = suggest ? detected : installed;
        var fields = game.Clients.Select(client => new ClientField(client, paths.GetValueOrDefault(client.Id, ""))).ToArray();
        return new(game, saved, root, fields, DescribeClients(game, installed), notes);
    }

    static string DescribeClients(GameDefinition game, IReadOnlyDictionary<string, string> directories)
    {
        var labels = new List<string>();
        foreach (var client in game.Clients)
        {
            string? directory = directories.GetValueOrDefault(client.Id);
            if (string.IsNullOrEmpty(directory)) continue;
            string version = Paths.Version(directory);
            labels.Add(client.Name + " " + (version.Length == 0 ? "未安装完成" : version));
        }
        return labels.Count == 0
            ? "请先通过官方启动器安装至少一个区服，然后点击“重新识别”；已安装的游戏可手动选择目录。"
            : string.Join(" · ", labels);
    }
}
