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

    public string? VersionLabel(string? known)
    {
        if (saved.Length == 0) return null;
        string prefix = client.Name + " ";
        try
        {
            string version = known ?? Paths.Version(saved);
            return prefix + (version.Length > 0 ? version : Paths.HasEntries(saved) ? "待补齐" : "待安装");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return prefix + "读取失败"; }
    }
}

internal sealed record DirectoryPage(GameDefinition Game, Workspace? Config, string Root, ClientField[] Fields,
    string Versions, IReadOnlyList<string> Notes, bool? Recovery)
{
    public bool ClientsChanged => Fields.Any(client => client.Changed);
    public string DiscoveryStatus => Config == null ? "请设置目录" : Recovery != false ? "请检查更新状态"
        : ClientsChanged ? "识别到新目录，请核对后保存" : "就绪";

    public static DirectoryPage Load(DiscoveryResult found, bool suggest) =>
        Create(GameCatalog.Get(found.GameId), found.Workspace, found, suggest);

    public static DirectoryPage Empty(GameDefinition game) => Create(game, null);
    public static DirectoryPage Saved(Workspace saved) => Create(saved.Game, saved);

    public static string ReadVersions(ClientField[] fields, IReadOnlyDictionary<string, string>? known = null) =>
        string.Join(" · ", fields.Select(field => field.VersionLabel(known?.GetValueOrDefault(field.Id))).OfType<string>());

    static DirectoryPage Create(GameDefinition game, Workspace? saved, DiscoveryResult? found = null, bool suggest = false)
    {
        bool? recovery = saved == null ? false : saved.Layout.HasRecoveryFiles();
        var suggestions = saved == null || suggest && recovery == false ? found?.ClientDirectories : null;
        var fields = game.Clients.Select(client =>
        {
            string directory = saved?.FindClientDirectory(client.Id) ?? "";
            return new ClientField(client, directory, suggestions?.GetValueOrDefault(client.Id, "") ?? directory);
        }).ToArray();
        return new(game, saved, found?.WorkRoot ?? saved?.Root ?? "", fields,
            ReadVersions(fields, found?.Versions), found?.Notes ?? [], recovery);
    }
}
