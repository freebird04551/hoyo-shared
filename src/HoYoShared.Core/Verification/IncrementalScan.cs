using System.ComponentModel;
using Microsoft.Data.Sqlite;
namespace HoYoShared.Core;

internal sealed record ScanFile(string Id, string Digest, long Size);
internal sealed record ScanSnapshot(int Schema, string RootId, Dictionary<string, ScanFile> Files, Dictionary<string, string?> Directories);

// A cursor is a change detector only; unknown coverage always takes the normal path.
internal sealed class IncrementalScan(string root, ResourceIndex index, IChangeJournal journal)
{
    public bool RequireFresh { get; private set; }
    JournalPoint? point, unchangedCursor;
    readonly Dictionary<string, ScanFile> files = new(StringComparer.OrdinalIgnoreCase);
    public int Prepare(IReadOnlyList<Entry> entries, bool[] results, bool full, CancellationToken token)
    {
        int skipped = 0;
        try
        {
            // Full verification needs the starting cursor, never the previous snapshot.
            if (full)
            {
                point = journal.Capture(root);
                return 0;
            }
            var previous = index.Snapshot<ScanSnapshot>(root + "|files", out bool hadFiles);
            var cursor = index.Snapshot<JournalPoint>(root + "|cursor", out bool hadCursor);
            RequireFresh = hadFiles || hadCursor;
            point = journal.Capture(root);
            if (point == null)
                return skipped;
            RequireFresh = true;
            if (previous is not { Schema: 1, Files: not null, Directories: not null } || cursor == null || previous.RootId != Native.Stat(root).Id)
                return skipped;
            if (previous.Files.Count > 200000 || previous.Directories.Count > 200000 ||
                previous.Files.Values.Any(file => file == null || string.IsNullOrEmpty(file.Id) || !Hashes.IsDigest(file.Digest) || file.Size < 0))
                return skipped;
            var changes = journal.Read(root, cursor, point, token);
            if (changes == null)
                return skipped;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                ids.Add(change.Id);
                if (previous.Directories.TryGetValue(change.Id, out string? directory))
                {
                    if (string.IsNullOrEmpty(directory)) return skipped; // root or its ancestors
                    paths.Add(directory);
                }
                if (previous.Directories.TryGetValue(change.Parent, out string? parent) && parent != null)
                    paths.Add(parent.Length == 0 ? change.Name : parent + "/" + change.Name);
            }
            files.EnsureCapacity(entries.Count);
            for (int at = 0; at < entries.Count; at++)
            {
                token.ThrowIfCancellationRequested();
                var entry = entries[at];
                string name = RelativeName(entry.Name);
                if (!previous.Files.TryGetValue(name, out var known) || known.Digest != entry.Md5 || known.Size != entry.Size
                    || ids.Contains(known.Id) || paths.Count != 0 && (paths.Contains(name) || Parents(name).Any(paths.Contains)))
                    continue;
                files[name] = known;
                results[at] = true;
                skipped++;
            }
            // The workspace lease excludes other writers. Only advance the starting
            // cursor when the complete, validated body still describes every file.
            if (files.Count == entries.Count && files.Count == previous.Files.Count)
                unchangedCursor = cursor;
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException) {
            point = null;
            Array.Clear(results);
            files.Clear();
            return 0;
        }
        return skipped;
    }
    public void Verified(Entry entry, string id) => files[RelativeName(entry.Name)] = new(id, entry.Md5, entry.Size);
    public void Save(IReadOnlyList<Entry> entries)
    {
        if (files.Count != entries.Count)
            return;
        try
        {
            if (point == null)
            { index.ForgetSnapshots([root + "|files", root + "|cursor"]); return; }
            if (unchangedCursor != null)
            {
                if (point != unchangedCursor) index.SaveSnapshots((root + "|cursor", point));
                return;
            }
            var directories = new Dictionary<string, string?>();
            foreach (string relative in entries.SelectMany(x => Parents(RelativeName(x.Name))).Append("").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string path = relative.Length == 0 ? root : Paths.Safe(root, relative);
                if (!Paths.Equal(path, Paths.Canonical(path)))
                    return;
                directories[Native.Stat(path).Id] = relative;
            }
            string? ancestor = Path.GetDirectoryName(Path.GetFullPath(root));
            while (ancestor != null)
            { directories.TryAdd(Native.Stat(ancestor).Id, null); ancestor = Path.GetDirectoryName(ancestor); }
            var snapshot = new ScanSnapshot(1, Native.Stat(root).Id, files.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Value), directories.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value));
            // Body and cursor are atomic; this starting cursor retains changes during checks.
            index.SaveSnapshots((root + "|files", snapshot), (root + "|cursor", point));
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 8) { /* Keep the earlier checkpoint when this optional cache cannot be updated. */ }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException) { /* The next scan falls back when its checkpoint cannot be saved. */ }
    }
    static string RelativeName(string name) => string.Join('/', Paths.RelativeParts(name));
    static IEnumerable<string> Parents(string name)
    {
        int end = name.LastIndexOf('/');
        while (end > 0)
        { yield return name[..end]; end = name.LastIndexOf('/', end - 1); }
    }
}
