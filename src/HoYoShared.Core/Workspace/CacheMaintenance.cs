using System.Text.RegularExpressions;

namespace HoYoShared.Core;

internal static class CacheMaintenance
{
    public static long Run(Workspace settings, IReadOnlyCollection<Manifest> manifests, bool clearChunks, CancellationToken token, Action<string> report)
    {
        long removed = 0;
        void Delete(string path)
        {
            token.ThrowIfCancellationRequested();
            long size = new FileInfo(path).Length;
            Native.DeleteName(path);
            removed += size;
            report($"清理下载缓存：已清理 {removed / 1048576.0:F1} MiB");
        }
        var currentChunks = manifests.SelectMany(x => x.Entries).SelectMany(x => x.Chunks).Select(x => x.Md5).ToHashSet(StringComparer.Ordinal);
        string chunks = Paths.Safe(settings.CacheDir, WorkspaceLayout.ChunksFolder);
        if (Directory.Exists(chunks))
            foreach (string path in Directory.EnumerateFiles(chunks))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if ((name.Length == 38 && name.EndsWith(".chunk", StringComparison.Ordinal) || name.Length == 39 && name.EndsWith(".zchunk", StringComparison.Ordinal)) && Hashes.IsDigest(name[..32])
                    && (clearChunks || manifests.Count > 0 && !currentChunks.Contains(name[..32])))
                    Delete(Paths.Safe(chunks, name));
            }
        if (manifests.Count == 0) return removed;
        var activeSdk = manifests.Where(x => x.Sdk != null).Select(x => x.Sdk!.Md5).ToHashSet(StringComparer.Ordinal);
        var owned = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        string packages = Paths.Safe(settings.CacheDir, WorkspaceLayout.SdkFolder);
        if (Directory.Exists(packages))
        {
            foreach (string path in Directory.EnumerateDirectories(packages))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (!Hashes.IsDigest(name) || activeSdk.Contains(name)) continue;
                string directory = Paths.Safe(packages, name);
                var marker = Json.ReadCache<SdkCacheMarker>(Paths.Safe(directory, ".hoyo-sdk-cache.json"));
                if (marker is not { Tool: "HoYoSharedSdk" } || marker.GameId != settings.GameId || marker.Package?.Md5 != name)
                { unknown.Add(name); continue; }
                long size = Paths.Files(directory, token).Sum(file => new FileInfo(file).Length);
                Paths.DeleteTree(directory, packages, token, report);
                removed += size;
                owned.Add(name);
            }
            foreach (string path in Directory.EnumerateFiles(packages))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path), hash = Path.GetFileNameWithoutExtension(name);
                if (!name.EndsWith(".zip", StringComparison.Ordinal) || !Hashes.IsDigest(hash) || activeSdk.Contains(hash) || unknown.Contains(hash)) continue;
                string archive = Paths.Safe(packages, name);
                if (owned.Contains(hash) || new FileInfo(archive).Length <= 256L * 1024 * 1024 && Hashes.Digest(archive, token) == hash) Delete(archive);
            }
        }
        // Missing reference lists mean the installed metadata cannot yet prove
        // which remote-manifest caches are obsolete. Keep them until an update.
        if (manifests.Any(x => x.CachedManifests is not { Count: > 0 })) return removed;
        var retained = manifests.SelectMany(x => x.CachedManifests).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string metadata = settings.Layout.Manifests;
        if (Directory.Exists(metadata))
            foreach (string path in Directory.EnumerateFiles(metadata))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (retained.Contains(name)) continue;
                if (settings.Game.Clients.Any(client => name.StartsWith("manifest-" + client.Id + "-", StringComparison.Ordinal))
                    && Regex.IsMatch(name, @"^manifest-[A-Za-z0-9_-]+-[a-f0-9]{32}\.json$", RegexOptions.CultureInvariant))
                    Delete(Paths.Safe(metadata, name));
            }
        return removed;
    }
}
