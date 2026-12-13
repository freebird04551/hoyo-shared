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
            var saved = Json.Read<Settings>(WorkspaceLayout.SettingsFile(root));
            if (saved?.GameId == gameId)
                return Settings.Load(root).Root;
            root = proposed + "-" + number++;
        }
        token.ThrowIfCancellationRequested();
        return root;
    }
    public static string SettingsFile(string root) => Path.Combine(root, "Data", "settings.json");
    internal const string VerificationIndex = "verification.db";
    internal const string ResourceIndex = "resources.db";
    internal string VerificationDatabase => Paths.Safe(settings.DataDir, VerificationIndex);
    internal string Manifests => Paths.Safe(settings.DataDir, "manifests");
    internal string Objects => Paths.Safe(settings.SharedDir, "objects");
    internal string ObjectPath(string digest) => Paths.Safe(settings.SharedDir, $"objects/{digest[..2]}/{digest}.asset");
    public string TransactionFile => Path.Combine(settings.DataDir, "transaction.json");
    public string StateFile => Path.Combine(settings.DataDir, "state.json");
    public const string StageMarker = ".hoyo-shared-stage.json";
    public const string MarkerTool = "HoYoShared";
    public const string PoolMarker = ".hoyo-pool.json";
    public string Manifest(string client) => Path.Combine(Manifests, "installed-" + client + "-manifest.json");
    public string Stage(string client)
    {
        _ = settings.Game.Client(client);
        return Path.Combine(settings.CacheDir, "staging", client);
    }
    public string Backup(string transaction, string client) => Path.Combine(settings.BackupDir, transaction + "-" + client);
}
