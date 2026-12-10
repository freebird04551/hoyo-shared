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
    public string TransactionFile => Path.Combine(settings.DataDir, "transaction.json");
    public string StateFile => Path.Combine(settings.DataDir, "state.json");
    public string HashCacheName => "hashes.json";
    public string StageMarker => ".hoyo-shared-stage.json";
    public string MarkerTool => "HoYoShared";
    public string PoolMarker => ".hoyo-pool.json";
    public string Manifest(string client) => Path.Combine(settings.DataDir, "manifests", "installed-" + client + "-manifest.json");
    public string Stage(string client)
    {
        _ = settings.Game.Client(client);
        return Path.Combine(settings.CacheDir, "staging", client);
    }
    public string Backup(string transaction, string client) => Path.Combine(settings.BackupDir, transaction + "-" + client);
}
