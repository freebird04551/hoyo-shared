using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HoYoShared.Core;

internal sealed record MaintenanceSnapshot(int Schema, string Signature, JournalPoint Point,
    Dictionary<string, string?> Roots, string[] Directories, string[] Ancestors, string[] Files);

// Optional cleanup acceleration. Unknown coverage always performs the complete cleanup.
internal sealed class MaintenanceScan(Settings settings, ResourceIndex index, IChangeJournal journal, CancellationToken token)
{
    internal const string Key = "$MAINTENANCE";
    const int Limit = 200000;
    readonly HashSet<string> files = new(StringComparer.Ordinal);
    readonly string[] roots = settings.Clients.Select(client => client.Directory)
        .Concat([settings.SharedDir, settings.CacheDir, Path.Combine(settings.DataDir, "manifests")]).ToArray();
    JournalPoint? point;
    string signature = "";
    public bool CanSkip(IReadOnlyDictionary<string, Manifest> manifests)
    {
        try
        {
            point = journal.Capture(settings.Root);
            if (point == null)
                return false;
            signature = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { settings.GameId, settings.Clients, settings.SharedDir, settings.CacheDir, Manifests = manifests.OrderBy(x => x.Key).ToArray() })));
            var previous = index.Snapshot<MaintenanceSnapshot>(Key);
            if (previous is not { Schema: 1, Roots: not null, Directories: not null, Ancestors: not null, Files: not null, Point: not null }
                || previous.Signature != signature || previous.Roots.Count != roots.Length
                || previous.Directories.Length > Limit || previous.Ancestors.Length > Limit || previous.Files.Length > Limit)
                return false;
            foreach (string root in roots)
                if (!previous.Roots.TryGetValue(root, out string? identity) || DirectoryIdentity(root) != identity)
                    return false;
            var changes = journal.Read(settings.Root, previous.Point, point, token);
            if (changes == null)
                return false;
            var directories = previous.Directories.ToHashSet(StringComparer.Ordinal);
            var ancestors = previous.Ancestors.ToHashSet(StringComparer.Ordinal);
            var knownFiles = previous.Files.ToHashSet(StringComparer.Ordinal);
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                if (directories.Contains(change.Id) || directories.Contains(change.Parent) || knownFiles.Contains(change.Id)
                    || ancestors.Contains(change.Id) && (change.Reason & 0x00103200) != 0)
                    return false;
            }
            return true;
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 8) { point = null; return false; }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException) { point = null; return false; }
    }
    public void Observed(Native.FileInfo info)
    {
        if (point != null && files.Count <= Limit)
            files.Add(info.Id);
    }
    public void Save()
    {
        if (point == null || files.Count > Limit)
            return;
        try
        {
            var identities = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.Ordinal);
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            foreach (string root in roots)
            {
                token.ThrowIfCancellationRequested();
                identities[root] = DirectoryIdentity(root);
                var pending = new Stack<string>();
                if (Directory.Exists(root))
                    pending.Push(root);
                while (pending.TryPop(out string? directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Paths.Equal(directory, Paths.Canonical(directory)))
                        return;
                    directories.Add(Native.Stat(directory).Id);
                    if (directories.Count > Limit)
                        return;
                    foreach (string child in Directory.EnumerateDirectories(directory))
                        pending.Push(Paths.Safe(directory, Path.GetFileName(child)));
                }
                for (string? parent = Path.GetDirectoryName(root); parent != null; parent = Path.GetDirectoryName(parent))
                    if (DirectoryIdentity(parent) is { } identity)
                        ancestors.Add(identity);
            }
            var snapshot = new MaintenanceSnapshot(1, signature, point, identities,
                directories.Order(StringComparer.Ordinal).ToArray(), ancestors.Order(StringComparer.Ordinal).ToArray(), files.Order(StringComparer.Ordinal).ToArray());
            // Retain the starting cursor so changes during cleanup are never lost.
            index.Snapshot(Key, snapshot);
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 8) { }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException) { }
    }
    static string? DirectoryIdentity(string path)
    {
        if (!Directory.Exists(path))
        {
            if (File.Exists(path))
                throw new IOException("清理目录被文件替换。");
            return null;
        }
        if (!Paths.Equal(path, Paths.Canonical(path)))
            throw new IOException("清理目录含链接。");
        return Native.Stat(path).Id;
    }
}
