namespace HoYoShared.Core;

public sealed class WorkspaceLayout(string root)
{
    public string Root { get; } = root;
    public string ConfigFile => SettingsFile(Root);
    public string DataDir { get; } = Path.Combine(root, "Data");
    public string SharedDir { get; } = Path.Combine(root, "Shared");
    public string CacheDir { get; } = Path.Combine(root, "Cache");
    internal string[] ManagedDirectories => [SharedDir, CacheDir, DataDir];
    public string Logs => Paths.Safe(DataDir, "logs");
    internal string Rebuild => Paths.Safe(CacheDir, "rebuild");
    internal const string ChunksFolder = "chunks";
    internal const string SdkFolder = "sdk";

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
        for (int number = 2; File.Exists(root) || Paths.HasEntries(root); number++)
        {
            token.ThrowIfCancellationRequested();
            try { if (Workspace.OpenIfConfigured(root)?.GameId == gameId) return root; }
            catch (Exception error) when (Paths.IsFileError(error) || error is ArgumentException)
            { /* Skip occupied locations without changing their contents. */ }
            root = proposed + "-" + number;
        }
        token.ThrowIfCancellationRequested();
        return root;
    }
    internal static bool HasPreviousSettings(string root) => File.Exists(Path.Combine(root, "Data", SettingsName));
    internal static bool HasSettings(string root) => File.Exists(SettingsFile(root));
    internal const string SettingsName = "settings.json";
    public static string SettingsFile(string root) => Path.Combine(root, SettingsName);
    internal const string VerificationIndex = "verification.db";
    internal const string ResourceIndex = "resources.db";
    internal string VerificationDatabase => Paths.Safe(DataDir, VerificationIndex);
    internal string Manifests => Paths.Safe(DataDir, "manifests");
    internal string Objects => Paths.Safe(SharedDir, "objects");
    internal static string ObjectName(string digest, string prefix = "") => $@"{prefix}objects\{digest.AsSpan(0, 2)}\{digest}.asset";
    string SharedPrefix => field ??= SharedDir + "\\";
    internal string ReadObject(string digest) => Hashes.IsDigest(digest)
        ? Paths.CheckParents(ObjectName(digest, SharedPrefix), SharedPrefix.Length)
        : throw new InvalidDataException("共享资源摘要无效。");
    internal string ObjectPath(string digest) => Paths.Safe(SharedDir, ObjectName(digest));
    public string TransactionFile => Path.Combine(DataDir, "transaction.json");

    public bool? HasRecoveryFiles()
    {
        try
        {
            if (Native.DirectoryId(DataDir) == null) return false;
            if (Native.IsReparsePoint(TransactionFile, out bool pending)) return null;
            return pending && !File.Exists(TransactionFile) ? null : pending;
        }
        catch (Exception e) when (Paths.IsFileError(e))
        { return null; }
    }
    public const string PoolMarker = ".hoyo-pool.json";
    public string Manifest(string client) => Path.Combine(Manifests, "installed-" + client + "-manifest.json");
}
