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
    public bool Changed => !string.Equals(saved, Directory, StringComparison.OrdinalIgnoreCase);
    public string? Move => Changed && saved.Length > 0 && !string.IsNullOrWhiteSpace(Directory)
        ? $"{client.Name}：{saved}\n→ {Directory}" : null;

    public string VersionLabel()
    {
        if (saved.Length == 0) return client.Name + " 未选择";
        string version;
        try
        {
            version = Paths.Version(saved);
            if (version.Length == 0)
                version = System.IO.Directory.Exists(saved) && System.IO.Directory.EnumerateFileSystemEntries(saved).Any() ? "待补齐" : "待安装";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { version = "读取失败"; }
        return client.Name + " " + version;
    }
}

internal sealed record DirectoryPage(GameDefinition Game, Workspace? Config, string Root, ClientField[] Fields,
    string Versions, IReadOnlyList<string> Notes, bool? Recovery)
{
    public static DirectoryPage Load(DiscoveryResult found, bool suggest) =>
        Create(GameCatalog.Get(found.GameId), found.Workspace, found, suggest);

    public static DirectoryPage Empty(GameDefinition game) => Create(game, null);
    public static DirectoryPage Saved(Workspace saved) => Create(saved.Game, saved);

    public static string ReadVersions(ClientField[] fields) => string.Join(" · ", fields.Select(field => field.VersionLabel()));

    static DirectoryPage Create(GameDefinition game, Workspace? saved, DiscoveryResult? found = null, bool suggest = false)
    {
        bool? recovery = saved == null ? false : saved.Layout.HasRecoveryFiles();
        var fields = new ClientField[game.Clients.Count];
        for (int i = 0; i < game.Clients.Count; i++)
        {
            var client = game.Clients[i];
            string detected = found?.ClientDirectories.GetValueOrDefault(client.Id) ?? "";
            string directory = saved == null ? detected : saved.Clients.FirstOrDefault(x => x.Id == client.Id)?.Directory ?? "";
            fields[i] = new(client, directory, suggest && recovery == false ? detected : directory);
        }
        return new(game, saved, found?.WorkRoot ?? saved?.Root ?? "", fields, ReadVersions(fields), found?.Notes ?? [], recovery);
    }
}
