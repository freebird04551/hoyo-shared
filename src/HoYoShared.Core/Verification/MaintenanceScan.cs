namespace HoYoShared.Core;

internal sealed record MaintenanceSnapshot(int Schema, string Signature, JournalPoint Point,
    Dictionary<string, string?> Roots, HashSet<string> Directories, HashSet<string> Ancestors, HashSet<string> Files);

// Optional cleanup acceleration. Unknown coverage always performs the complete cleanup.
internal sealed class MaintenanceScan(Workspace settings, ResourceIndex index, IChangeJournal journal, CancellationToken token)
{
    internal const string Key = "$MAINTENANCE";
    internal const string CursorKey = Key + "|CURSOR";
    const int Limit = IncrementalScan.Limit;
    readonly HashSet<string> files = [], directories = [];
    readonly string[] roots = settings.ClientDirectories
        .Concat([settings.SharedDir, settings.CacheDir, settings.Layout.Manifests]).ToArray();
    JournalPoint? point;
    string signature = "";
    public bool CanSkip(IReadOnlyDictionary<string, Manifest> manifests, IReadOnlyDictionary<string, string>? saved = null,
        IReadOnlySet<(string Id, string Name)>? probes = null, bool manifestReplaced = false)
    {
        try
        {
            directories.Clear();
            files.Clear();
            point = journal.Capture(settings.Root);
            if (point == null) return false;
            // An unselected official server can still supply downloads without an installed manifest.
            var digests = manifests.OrderBy(x => x.Key).Select(x => new
                { x.Key, Digest = saved?.GetValueOrDefault(x.Key) ?? CatalogSignatures.Digest(x.Value) });
            signature = CatalogSignatures.Digest(new { settings.GameId, settings.Clients, settings.SharedDir, settings.CacheDir, Manifests = digests });
            // A replaced manifest already invalidates the old scan. Keep the new cursor for Save.
            if (manifestReplaced || index.Snapshot<MaintenanceSnapshot>(Key, token) is not { Schema: 1, Roots: not null, Point: not null,
                Directories.Count: <= Limit, Ancestors.Count: <= Limit, Files.Count: <= Limit } previous
                || previous.Signature != signature || previous.Roots.Count != roots.Length) return false;
            foreach (string root in roots)
                if (!previous.Roots.TryGetValue(root, out string? identity) || Native.DirectoryId(root) != identity)
                    return false;
            var cursor = previous.Point == point ? point : index.Snapshot<JournalPoint>(CursorKey, token) ?? previous.Point;
            if (cursor.Id != previous.Point.Id || cursor.Next < previous.Point.Next) return false;
            int count = 0;
            bool probe = false;
            bool Unrelated(FileChange change)
            {
                token.ThrowIfCancellationRequested();
                count++;
                if (previous.Directories.Contains(change.Id) || previous.Files.Contains(change.Id)
                    || previous.Ancestors.Contains(change.Id) && (change.Reason & 0x00103200) != 0)
                    return false;
                if (!previous.Directories.Contains(change.Parent)) return true;
                probe = true;
                return probes?.Contains((change.Id, change.Name)) == true;
            }
            if (!journal.Read(settings.Root, cursor, point, token, Unrelated)) return false;
            // Bound replay on busy volumes without writing a checkpoint for every small change.
            if ((probe || count >= 1024) && cursor != point) index.SaveSnapshots(token, (CursorKey, point));
            return true;
        }
        catch (Exception error) when (ResourceIndex.SnapshotUnavailable(error)) { point = null; return false; }
    }
    public Action<string>? Observer => point == null ? null : id => { if (files.Count <= Limit) files.Add(id); };
    // The shared pool already walks these directories after the starting cursor.
    public Action<string>? DirectoryObserver => point == null ? null : directory =>
    {
        if (point == null) return;
        try
        {
            if (directories.Count < Limit && Native.DirectoryId(directory) is { } id) directories.Add(id);
            else point = null;
        }
        catch (Exception error) when (Paths.IsFileError(error)) { point = null; }
    };
    public void Save()
    {
        if (point == null || files.Count > Limit) return;
        try
        {
            var identities = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> ancestors = [], parents = [];
            var pending = new Stack<string>();
            foreach (string root in roots)
            {
                token.ThrowIfCancellationRequested();
                var rootId = identities[root] = Native.DirectoryId(root);
                if (rootId != null) pending.Push(root);
                while (pending.TryPop(out string? directory))
                {
                    token.ThrowIfCancellationRequested();
                    if ((directory == root ? rootId : Native.DirectoryId(directory)) is not { } id) return;
                    if (!directories.Add(id)) continue;
                    if (directories.Count > Limit) return;
                    foreach (string child in Directory.EnumerateDirectories(directory))
                        pending.Push(Paths.ReadPath(directory, Path.GetFileName(child)));
                }
                for (string? parent = Path.GetDirectoryName(root); parent != null && parents.Add(parent); parent = Path.GetDirectoryName(parent))
                    if (Native.DirectoryId(parent) is { } identity)
                        ancestors.Add(identity);
            }
            var snapshot = new MaintenanceSnapshot(1, signature, point, identities, directories, ancestors, files);
            // Retain the starting cursor so changes during cleanup are never lost.
            index.SaveSnapshots(token, (Key, snapshot), (CursorKey, point));
        }
        catch (Exception error) when (ResourceIndex.SnapshotUnavailable(error)) { }
    }
}
