using HoYoShared.Core;

namespace HoYoShared.App;

internal sealed class ClientField(ClientInfo client, string saved, string directory)
{
    public string Id => client.Id;
    public string Title => client.Name + "客户端";
    public string Directory { get; set; } = directory;

    public bool Changed => saved.Length == 0 ? Directory.Length > 0 : Directory.Length == 0 || !Paths.Equal(saved, Directory);
}

internal sealed record DirectoryPage(GameDefinition Game, Workspace? Config, string Root, ClientField[] Fields,
    string Versions, IReadOnlyList<string> Notes)
{
    public static DirectoryPage Load(DiscoveryResult found, bool suggest) =>
        Create(GameCatalog.Get(found.GameId), found.Workspace, found, suggest);

    public static DirectoryPage Empty(GameDefinition game) => Create(game, null);
    public static DirectoryPage Saved(Workspace saved) => Create(saved.Game, saved);

    static DirectoryPage Create(GameDefinition game, Workspace? saved, DiscoveryResult? found = null, bool suggest = false)
    {
        var installed = saved?.Clients.ToDictionary(x => x.Id, x => x.Directory) ?? found?.ClientDirectories;
        var fields = new ClientField[game.Clients.Count];
        var labels = new List<string>();
        for (int i = 0; i < game.Clients.Count; i++)
        {
            var client = game.Clients[i];
            string directory = installed?.GetValueOrDefault(client.Id) ?? "";
            string value = suggest && found != null ? found.ClientDirectories.GetValueOrDefault(client.Id, "") : directory;
            fields[i] = new(client, directory, value);
            if (directory.Length == 0) continue;
            string version = Paths.Version(directory);
            labels.Add(client.Name + " " + (version.Length == 0 ? "未安装完成" : version));
        }
        string versions = labels.Count == 0
            ? "请先通过官方启动器安装至少一个区服，然后点击“重新识别”；已安装的游戏可手动选择目录。"
            : string.Join(" · ", labels);
        return new(game, saved, found?.WorkRoot ?? saved?.Root ?? "", fields, versions, found?.Notes ?? []);
    }
}
