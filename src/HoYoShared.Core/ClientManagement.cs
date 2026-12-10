namespace HoYoShared.Core;

public sealed record UninstallEntry(string Id, string Directory, string Launcher, string Phase, string Session, DateTimeOffset StartedAt);
public sealed record ClientManagementState
{
    public int Schema { get; init; } = 1;
    public string GameId { get; init; } = "";
    public string Revision { get; init; } = "";
    public List<UninstallEntry> Entries { get; init; } = [];
    public bool IsDisabled(string id) => Entries.Any(x => x.Id == id);
    public UninstallEntry? Find(string id) => Entries.SingleOrDefault(x => x.Id == id);
}

public static class ClientManagement
{
    public static string FilePath(Settings settings) => Paths.Safe(settings.DataDir, "client-management.json");

    public static ClientManagementState Load(Settings settings)
    {
        string path = FilePath(settings);
        if (!File.Exists(path))
            return new() { GameId = settings.GameId };
        var state = Json.Read<ClientManagementState>(path) ?? throw new IOException("客户端管理状态为空，请保留记录并检查。");
        if (state.Schema != 1 || state.GameId != settings.GameId || !Guid.TryParseExact(state.Revision, "N", out _) || state.Entries == null
            || state.Entries.Any(x => x == null) || state.Entries.Select(x => x.Id).Distinct().Count() != state.Entries.Count)
            throw new IOException("客户端管理状态无效，请保留记录并检查。");
        foreach (var entry in state.Entries)
        {
            var client = settings.ConfiguredClients.SingleOrDefault(x => x.Info.Id == entry.Id);
            if (client == null || !Paths.Equal(client.Directory, entry.Directory) || entry.Phase is not ("pending" or "stopped") || !Guid.TryParseExact(entry.Session, "N", out _))
                throw new IOException("客户端卸载记录与当前配置不匹配，请保留记录并检查。");
        }
        return state;
    }

    public static void EnsureCurrent(Settings settings)
    {
        if (Load(settings).Revision != settings.Management.Revision)
            throw new IOException("客户端管理状态已变化，请重新识别后重试。");
    }

    internal static void Save(Settings settings, ClientManagementState state) => Json.Write(FilePath(settings), state with { Revision = Guid.NewGuid().ToString("N") });
}
