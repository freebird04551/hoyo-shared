using System.IO;
using HoYoShared.Core;

namespace HoYoShared.App;

internal sealed class ClientField(ClientInfo client, string saved, string directory)
{
    public string Id => client.Id;
    public string Title => client.Name + "客户端";
    readonly string initial = directory;
    public string Directory { get; set; } = directory;

    public bool Edited => Directory != initial;
    public bool Changed => saved.Length == 0 ? Directory.Length > 0 : Directory.Length == 0 || !Paths.Equal(saved, Directory);

    public string? VersionLabel()
    {
        if (saved.Length == 0) return null;
        string version;
        try { version = Paths.Version(saved); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { version = "读取失败"; }
        return client.Name + " " + (version.Length == 0 ? "未安装完成" : version);
    }
}

internal sealed record DirectoryPage(GameDefinition Game, Workspace? Config, string Root, ClientField[] Fields,
    string Versions, IReadOnlyList<string> Notes)
{
    public bool? Recovery { get; } = Config == null ? false : Config.Layout.HasRecoveryFiles();

    public static DirectoryPage Load(DiscoveryResult found, bool suggest) =>
        Create(GameCatalog.Get(found.GameId), found.Workspace, found, suggest);

    public static DirectoryPage Empty(GameDefinition game) => Create(game, null);
    public static DirectoryPage Saved(Workspace saved) => Create(saved.Game, saved);

    public static string ReadVersions(ClientField[] fields)
    {
        string labels = string.Join(" · ", fields.Select(field => field.VersionLabel()).OfType<string>());
        return labels.Length == 0
            ? "请先通过官方启动器安装至少一个区服，然后点击“重新识别”；已安装的游戏可手动选择目录。"
            : labels;
    }

    static DirectoryPage Create(GameDefinition game, Workspace? saved, DiscoveryResult? found = null, bool suggest = false)
    {
        var fields = new ClientField[game.Clients.Count];
        for (int i = 0; i < game.Clients.Count; i++)
        {
            var client = game.Clients[i];
            string detected = found?.ClientDirectories.GetValueOrDefault(client.Id) ?? "";
            string directory = saved == null ? detected : saved.Clients.FirstOrDefault(x => x.Id == client.Id)?.Directory ?? "";
            fields[i] = new(client, directory, suggest ? detected : directory);
        }
        return new(game, saved, found?.WorkRoot ?? saved?.Root ?? "", fields, ReadVersions(fields), found?.Notes ?? []);
    }
}
