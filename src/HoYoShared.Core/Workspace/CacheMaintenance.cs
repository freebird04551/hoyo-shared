using System.Text.RegularExpressions;

namespace HoYoShared.Core;

internal static class CacheMaintenance
{
    public static long Run(Workspace settings, IReadOnlyCollection<Manifest> manifests, bool clearChunks, CancellationToken token, Action<string> report)
    {
        long removed = 0;
        void Delete(string path, Native.FileStamp? stamp = null)
        {
            token.ThrowIfCancellationRequested();
            stamp ??= Native.TryStamp(path, confirmPath: true);
            if (stamp == null) return;
            Native.DeleteName(path, stamp.Id);
            removed += stamp.Length;
            report($"清理下载缓存：已清理 {removed / 1048576.0:F1} MiB");
        }
        HashSet<string>? currentChunks = null;
        string chunks = Paths.Safe(settings.CacheDir, WorkspaceLayout.ChunksFolder);
        if (Directory.Exists(chunks) && (clearChunks || manifests.Count > 0))
            foreach (string path in Directory.EnumerateFiles(chunks))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (name.Length <= 32 || name.AsSpan(32) is not (".chunk" or ".zchunk") || !Hashes.IsDigest(name[..32])) continue;
                if (!clearChunks)
                    currentChunks ??= manifests.SelectMany(m => m.Entries).SelectMany(e => e.Chunks).Select(c => c.Md5).ToHashSet();
                if (currentChunks == null || !currentChunks.Contains(name[..32]))
                    Delete(Paths.Safe(chunks, name));
            }
        if (manifests.Count == 0) return removed;
        var activeSdk = manifests.Where(x => x.Sdk != null).Select(x => x.Sdk!.Md5).ToHashSet(StringComparer.Ordinal);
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
                string id = Native.DirectoryId(directory) ?? throw new IOException("登录组件缓存目录已丢失。");
                string markerPath = Paths.Safe(directory, SdkPackageCache.MarkerFile);
                var stamp = Native.TryStamp(markerPath, confirmPath: true);
                var marker = Json.ReadCache<SdkCacheMarker>(markerPath);
                if (marker is not { Tool: SdkPackageCache.ToolName } || marker.GameId != settings.GameId || marker.Package?.Md5 != name)
                { unknown.Add(name); continue; }
                long size = Paths.Files(directory, token).Sum(file => new FileInfo(file).Length);
                Paths.DeleteTree(directory, packages, token, report, id, () =>
                {
                    if (stamp == null || Native.TryStamp(markerPath, confirmPath: true) != stamp)
                        throw new IOException("登录组件缓存归属发生变化，已停止清理。");
                });
                removed += size;
            }
            foreach (string path in Directory.EnumerateFiles(packages))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path), hash = Path.GetFileNameWithoutExtension(name);
                if (!name.EndsWith(".zip", StringComparison.Ordinal) || !Hashes.IsDigest(hash) || activeSdk.Contains(hash) || unknown.Contains(hash)) continue;
                string archive = Paths.Safe(packages, name);
                var stamp = Native.TryStamp(archive, confirmPath: true);
                if (stamp != null && stamp.Length <= ChannelSdk.MaxArchiveBytes && Hashes.Digest(archive, token) == hash)
                    Delete(archive, stamp);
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
