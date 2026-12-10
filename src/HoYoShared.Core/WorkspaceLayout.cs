namespace HoYoShared.Core;

public sealed class WorkspaceLayout(Settings settings)
{
    public static string SuggestRoot(string gameId, string clientDirectory, CancellationToken token = default)
    {
        var game = GameCatalog.Get(gameId);
        string proposed = Path.Combine(Native.VolumeRoot(Paths.UserDirectory(clientDirectory)), "HoYoShared", "Games", game.DirectoryName);
        return AvailableRoot(gameId, proposed, token);
    }
    internal static string AvailableRoot(string gameId, string proposed, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string root = proposed;
        int number = 2;
        while (File.Exists(root) || Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
        {
            token.ThrowIfCancellationRequested();
            var saved = Json.Read<Settings>(Path.Combine(root, "Data", "settings.json"));
            if (saved?.GameId == gameId)
                return Settings.Load(root).Root;
            root = proposed + "-" + number++;
        }
        token.ThrowIfCancellationRequested();
        return root;
    }
    public bool Legacy => settings.LayoutVersion < 3;
    public string TransactionFile => Path.Combine(settings.DataDir, Legacy ? "csharp-transaction.json" : "transaction.json");
    public string StateFile => Path.Combine(settings.DataDir, Legacy ? "csharp-state.json" : "state.json");
    public string HashCacheName => Legacy ? "csharp-hash-cache.json" : "hashes.json";
    public string StageMarker => Legacy ? ".genshin-csharp-stage.json" : ".hoyo-shared-stage.json";
    public string MarkerTool => Legacy ? "GenshinShared.CSharp" : "HoYoShared";
    public string PoolMarker => Legacy ? ".genshin-pool.json" : ".hoyo-pool.json";
    public string Manifest(string client) => Path.Combine(settings.DataDir, "manifests", "installed-" + client + "-manifest.json");
    public string Stage(string client)
    {
        _ = settings.Game.Client(client);
        string name = Legacy ? client switch { "cn" => "CSharpCN", "global" => "CSharpGlobal", "bili" => "CSharpBili", _ => throw new IOException("旧配置含不支持的渠道。") } : client;
        return Path.Combine(settings.CacheDir, "staging", name);
    }
    public string Backup(string transaction, string client) => Path.Combine(settings.BackupDir, (Legacy ? "csharp-" : "") + transaction + "-" + client);
}
