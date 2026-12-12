using System.ComponentModel;
using Microsoft.Data.Sqlite;
namespace HoYoShared.Core;

internal sealed record ScanFile(string Id, string Digest, long Size);
internal sealed record ScanSnapshot(int Schema, string RootId, Dictionary<string, ScanFile> Files, Dictionary<string, string?> Directories);

// A cursor is a change detector only; unknown coverage always takes the normal path.
internal sealed class IncrementalScan(string root, ResourceIndex index, IChangeJournal journal)
{
    public bool RequireFresh { get; private set; }
    JournalPoint? point;
    ScanSnapshot? previous;
    readonly Dictionary<string, ScanFile> files = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Prepare(IReadOnlyList<Entry> entries, bool full, CancellationToken token)
    {
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            previous = index.Snapshot<ScanSnapshot>(root + "|files", out bool hadFiles);
            var cursor = index.Snapshot<JournalPoint>(root + "|cursor", out bool hadCursor);
            RequireFresh = hadFiles || hadCursor;
            point = journal.Capture(root);
            if (point == null)
                return skipped;
            RequireFresh = true;
            if (previous is not { Schema: 1, Files: not null, Directories: not null } || cursor == null || previous.RootId != Native.Stat(root).Id || full)
                return skipped;
            if (previous.Files.Count > 200000 || previous.Directories.Count > 200000 || previous.Files.Values.Any(file => file == null || string.IsNullOrEmpty(file.Id) || (file.Digest == null || !Hashes.IsDigest(file.Digest)) || file.Size < 0))
                return skipped;
            var changes = journal.Read(root, cursor, point, token);
            if (changes == null)
                return skipped;
            var dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byId = previous.Files.GroupBy(x => x.Value.Id).ToDictionary(g => g.Key, g => g.Select(x => x.Key).ToArray());
            var expected = entries.Select(x => RelativeName(x.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var expectedDirectories = entries.SelectMany(x => Parents(RelativeName(x.Name))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool all = false;
            void Subtree(string prefix)
            { foreach (string name in expected) if (prefix.Length == 0 || name.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) dirty.Add(name); }
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                if (byId.TryGetValue(change.Id, out var affected))
                    dirty.UnionWith(affected);
                if (previous.Directories.TryGetValue(change.Id, out string? directory))
                { if (directory == null) { all = true; break; } Subtree(directory); }
                if (previous.Directories.TryGetValue(change.Parent, out string? parent) && parent != null)
                {
                    string path = parent.Length == 0 ? change.Name : parent + "/" + change.Name;
                    if (expected.Contains(path))
                        dirty.Add(path);
                    if (expectedDirectories.Contains(path))
                        Subtree(path);
                }
            }
            if (all)
                return skipped;
            foreach (var entry in entries)
                if (!dirty.Contains(RelativeName(entry.Name)) && previous.Files.TryGetValue(RelativeName(entry.Name), out var known) && known.Digest == entry.Md5 && known.Size == entry.Size)
                { files[RelativeName(entry.Name)] = known; skipped.Add(entry.Name); }
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException) { point = null; skipped.Clear(); files.Clear(); }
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
            index.Snapshots([(root + "|files", snapshot), (root + "|cursor", point)]);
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
