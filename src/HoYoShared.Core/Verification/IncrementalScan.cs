namespace HoYoShared.Core;

internal sealed record ScanFile(string Id, string Digest, long Size);
internal sealed record ScanSnapshot(int Schema, string RootId, Dictionary<string, ScanFile> Files, Dictionary<string, string?> Directories);

// A cursor is a change detector only; unknown coverage always takes the normal path.
internal sealed class IncrementalScan(string root, ResourceIndex index, IChangeJournal journal)
{
    internal const int Limit = 200000;
    public bool Tracking => point != null;
    public bool HasBaseline => watched != null;
    public bool RequireFresh { get; private set; }
    readonly string bodyKey = root + "|files", cursorKey = root + "|cursor";
    JournalPoint? point, unchangedCursor;
    int expectedCount;
    Dictionary<string, string?>? watched;
    Dictionary<string, ScanFile> files = new(StringComparer.OrdinalIgnoreCase);
    // Only incremental checks supply a skip map. Full reads and rebuilt clients just start a journal interval.
    public (int Count, long Bytes) Prepare(IReadOnlyList<Entry> entries, bool[]? results, CancellationToken token)
    {
        expectedCount = entries.Count;
        int skipped = 0;
        long bytes = 0;
        try
        {
            RequireFresh = true;
            point = journal.Capture(root);
            if (results == null) return default;
            if (point == null)
            {
                // Only existence matters when no journal can validate the snapshot.
                RequireFresh = index.HasSnapshots(bodyKey, cursorKey);
                return default;
            }
            var (previous, cursor) = index.Scan(bodyKey, cursorKey, point, token);
            if (previous is not { Schema: 1, Files.Count: <= Limit, Directories.Count: <= Limit }
                || previous.RootId != Native.FileIdentity(root).ToString()
                || Changed(previous.Directories, cursor!, point, token) is not { } changed) return default;
            foreach (var file in previous.Files.Values)
            {
                token.ThrowIfCancellationRequested();
                if (file is not { Id.Length: > 0, Size: >= 0 } || !Hashes.IsDigest(file.Digest)) return default;
            }
            for (int at = 0; at < expectedCount; at++)
            {
                token.ThrowIfCancellationRequested();
                var entry = entries[at];
                string name = entry.Name;
                Paths.ValidateRelative(name); // Skipped entries do not pass through Paths.ReadPath.
                if (!previous.Files.TryGetValue(name, out var known)) continue;
                if ((known.Digest, known.Size) != entry.Key || changed(name, known))
                {
                    previous.Files.Remove(name);
                    continue;
                }
                results[at] = true;
                skipped++;
                bytes = checked(bytes + entry.Size);
            }
            // Reuse the remaining verified rows unless the old snapshot still contains retired names.
            if (previous.Files.Count == skipped)
            {
                files = previous.Files;
                if (skipped == expectedCount) (watched, unchangedCursor) = (previous.Directories, cursor);
            }
            else
            {
                files.EnsureCapacity(expectedCount);
                for (int i = 0; i < expectedCount; i++)
                    if (results[i]) files[entries[i].Name] = previous.Files[entries[i].Name];
            }
        }
        catch (Exception error) when (Paths.IsFileError(error))
        {
            point = null;
            if (results != null) Array.Clear(results);
            files.Clear();
            return default;
        }
        return (skipped, bytes);
    }
    // Apply the same ID, name and ancestor checks before verification and before sharing.
    static readonly Func<string, ScanFile, bool> Unchanged = static (_, _) => false;
    Func<string, ScanFile, bool>? Changed(Dictionary<string, string?> directories,
        JournalPoint start, JournalPoint endPoint, CancellationToken token)
    {
        HashSet<string>? ids = null, paths = null;
        bool Visit(FileChange change)
        {
            token.ThrowIfCancellationRequested();
            (ids ??= []).Add(change.Id);
            paths ??= new(StringComparer.OrdinalIgnoreCase);
            if (directories.TryGetValue(change.Id, out string? directory))
            {
                if (string.IsNullOrEmpty(directory)) return false; // root or its ancestors
                paths.Add(directory);
            }
            if (directories.TryGetValue(change.Parent, out string? parent) && parent != null)
                paths.Add(parent.Length == 0 ? change.Name : parent + "/" + change.Name);
            return true;
        }
        if (!journal.Read(root, start, endPoint, token, Visit)) return null;
        if (ids == null || paths == null) return Unchanged;
        var names = paths.GetAlternateLookup<ReadOnlySpan<char>>();
        return (name, file) =>
        {
            if (ids.Contains(file.Id)) return true;
            if (paths.Count == 0) return false;
            for (int end = name.Length; end >= 0; end = name.AsSpan(0, end).LastIndexOf('/'))
                if (names.Contains(name.AsSpan(0, end))) return true;
            return false;
        };
    }
    // Recheck the interval between client verification and opening the pool. A missing cursor proves nothing.
    public IReadOnlyDictionary<string, ScanFile>? StableFiles(CancellationToken token)
    {
        if (point == null || watched == null) return null;
        try
        {
            if (journal.Capture(root) is not { } end || Changed(watched, point, end, token) is not { } changed) return null;
            if (changed == Unchanged) return files;
            // The checkpoint is already saved. Remove only uncertain links from the in-memory view.
            foreach (var (name, file) in files)
            {
                token.ThrowIfCancellationRequested();
                if (changed(name, file)) files.Remove(name);
            }
            return files;
        }
        catch (Exception error) when (Paths.IsFileError(error)) { return null; }
    }
    public void Verified(Entry entry, string id)
    {
        files[entry.Name] = new(id, entry.Md5, entry.Size);
        unchangedCursor = null;
    }
    public void Save(CancellationToken token, List<(string Key, object Value)>? cursors = null, bool linksOnly = false)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (point == null && RequireFresh) index.ForgetSnapshots(bodyKey, cursorKey);
            if (point == null || point == unchangedCursor || files.Count != expectedCount || files.Count > Limit) return;
            if (unchangedCursor != null)
            {
                if (cursors != null) cursors.Add((cursorKey, point));
                else if (index.SaveSnapshots(token, (cursorKey, point))) unchangedCursor = point;
                return;
            }
            long minimum = 33L * files.Count; // "":{"Id":"","Digest":"","Size":0}
            var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };
            var paths = parents.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var (name, file) in files)
            {
                token.ThrowIfCancellationRequested();
                minimum += (long)name.Length + file.Id.Length + file.Digest.Length;
                if (minimum > ResourceIndex.MaxSnapshotBytes) return;
                // A known directory already contributed all its ancestors.
                for (int end = name.LastIndexOf('/'); end > 0; end = name.LastIndexOf('/', end - 1))
                    if (!paths.Add(name.AsSpan(0, end))) break;
            }
            var directories = new Dictionary<string, string?>(parents.Count);
            foreach (string relative in parents)
            {
                token.ThrowIfCancellationRequested();
                string path = relative.Length == 0 ? root : Paths.ReadPath(root, relative);
                if (Native.DirectoryId(path) is not { } id) return;
                directories[id] = relative;
            }
            for (string? parent = Path.GetDirectoryName(Path.GetFullPath(root)); parent != null; parent = Path.GetDirectoryName(parent))
                directories.TryAdd(Native.FileIdentity(parent).ToString(), null);
            if (linksOnly) { watched = directories; return; }
            var snapshot = new ScanSnapshot(1, Native.FileIdentity(root).ToString(), files, directories);
            // Body and cursor are atomic; this starting cursor retains changes during checks.
            if (!index.SaveSnapshots(token, (bodyKey, snapshot), (cursorKey, point))) return;
            watched = directories;
            unchangedCursor = point;
        }
        catch (Exception error) when (ResourceIndex.SnapshotUnavailable(error)) { /* Keep the earlier checkpoint. */ }
    }
}
