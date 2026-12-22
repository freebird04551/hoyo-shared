namespace HoYoShared.Core;

public sealed class WorkspaceLayout(string root, GameDefinition game)
{
    public string Root { get; } = root;
    public string ConfigFile => SettingsFile(Root);
    public string DataDir { get; } = Path.Combine(root, "Data");
    public string SharedDir { get; } = Path.Combine(root, "Shared");
    public string CacheDir { get; } = Path.Combine(root, "Cache");
    public string BackupDir { get; } = Path.Combine(root, "Backups");
    internal string[] ManagedDirectories => [SharedDir, CacheDir, DataDir, BackupDir];
    public string Logs => Paths.Safe(DataDir, "logs");
    internal string Patches => Paths.Safe(DataDir, "patches");
    public string PatchJournal => Paths.Safe(Patches, "journal.json");
    internal string PatchRecords => Paths.Safe(Patches, "journal.records");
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
        int number = 2;
        while (File.Exists(root) || Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (Workspace.OpenIfConfigured(root)?.GameId == gameId) return root;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
            { /* Skip occupied locations without changing their contents. */ }
            root = proposed + "-" + number++;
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
    internal static string ObjectName(string digest) => $"objects/{digest[..2]}/{digest}.asset";
    internal string ObjectPath(string digest) => Paths.Safe(SharedDir, ObjectName(digest));
    public string TransactionFile => Path.Combine(DataDir, "transaction.json");

    public bool? HasBackupEntries()
    {
        try { return Native.DirectoryId(BackupDir) != null && Directory.EnumerateFileSystemEntries(BackupDir).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    // Display hint only. Recovery still validates ownership and contents under the lease.
    public bool? HasRecoveryFiles()
    {
        try
        {
            if (Native.DirectoryId(DataDir) == null) return false;
            if (Native.IsReparsePoint(TransactionFile, out bool pending)) return null;
            if (pending) return File.Exists(TransactionFile) ? true : null;
            string patches = Patches;
            return Native.DirectoryId(patches) != null && Directory.EnumerateFileSystemEntries(patches).Any(path =>
                Path.GetFileName(path).ToLowerInvariant() is "journal.json" or "journal.finished" or "journal.records"
                || Path.GetExtension(path).ToLowerInvariant() is ".pending" or ".undo");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    public const string StageMarker = ".hoyo-shared-stage.json";
    public const string MarkerTool = "HoYoShared";
    public const string PoolMarker = ".hoyo-pool.json";
    public string Manifest(string client) => Path.Combine(Manifests, "installed-" + client + "-manifest.json");
    internal string PendingManifest(string client) => Path.Combine(Manifests, "prepared-" + client + ".json");
    public string Stage(string client)
    {
        _ = game.Client(client);
        return Path.Combine(CacheDir, "staging", client);
    }
    public string Backup(string transaction, string client) => Path.Combine(BackupDir, transaction + "-" + client);
}
