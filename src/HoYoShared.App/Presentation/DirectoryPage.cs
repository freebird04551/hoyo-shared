using HoYoShared.Core;

namespace HoYoShared.App;

internal sealed class ClientField(ClientInfo client, string saved, string directory)
{
    public string Id { get; } = client.Id;
    public string Title { get; } = client.Name + "客户端";
    readonly string initial = directory;
    public string Directory { get; set; } = directory;

    public bool Edited => Directory != initial;
    public bool Changed => saved.Length == 0 ? Directory.Length > 0 : Directory.Length == 0 || !Paths.Equal(saved, Directory);
}

internal sealed record DirectoryPage(GameDefinition Game, Workspace? Config, string Root, ClientField[] Fields,
    string Versions, IReadOnlyList<string> Notes)
{
    public bool? Recovery { get; } = Config == null ? false : Config.Layout.HasRecoveryFiles();

    public static DirectoryPage Load(DiscoveryResult found, bool suggest) =>
        Create(GameCatalog.Get(found.GameId), found.Workspace, found, suggest);

    public static DirectoryPage Empty(GameDefinition game) => Create(game, null);
    public static DirectoryPage Saved(Workspace saved) => Create(saved.Game, saved);

    static DirectoryPage Create(GameDefinition game, Workspace? saved, DiscoveryResult? found = null, bool suggest = false)
    {
        var fields = new ClientField[game.Clients.Count];
        var labels = new List<string>();
        for (int i = 0; i < game.Clients.Count; i++)
        {
            var client = game.Clients[i];
            string detected = found?.ClientDirectories.GetValueOrDefault(client.Id) ?? "";
            string directory = saved == null ? detected : saved.Clients.FirstOrDefault(x => x.Id == client.Id)?.Directory ?? "";
            fields[i] = new(client, directory, suggest ? detected : directory);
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
