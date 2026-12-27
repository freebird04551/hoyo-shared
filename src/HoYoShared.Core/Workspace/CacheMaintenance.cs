using System.Text.RegularExpressions;

namespace HoYoShared.Core;

internal static class CacheMaintenance
{
    static IEnumerable<string> Names(string directory) => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory).Select(path => Path.GetFileName(path)) : [];

    static IEnumerable<(string Name, string Digest, bool Compressed)> Blocks(string directory, CancellationToken token)
    {
        foreach (string name in Names(directory))
        {
            token.ThrowIfCancellationRequested();
            if (name.Length <= 32 || name.AsSpan(32) is not (".chunk" or ".zchunk")) continue;
            string digest = name[..32];
            if (Hashes.IsDigest(digest)) yield return (name, digest, name.AsSpan(32) is ".zchunk");
        }
    }

    // A previous rejection can skip work, but only fresh verification on a pinned handle can authorize deletion.
    static long? VerifiedBlock(string directory, string name, string digest, bool compressed, CancellationToken token,
        Dictionary<Native.FileStamp, string>? rejected, bool delete)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            string path = Paths.Safe(directory, name);
            using var handle = delete ? Native.OpenForDeletion(path) : Native.TryOpenReadFile(path, allowRename: false);
            if (handle == null) return null;
            Native.ConfirmPath(handle, path);
            var stamp = Native.Stamp(handle);
            if (stamp.Length > (compressed ? ChunkCache.CompressedLimit : Chunk.MaxSize) || rejected?.GetValueOrDefault(stamp) == name
                || Native.PrivateAllocation(handle, stamp) is not long size || !delete && size == 0) return null;
            using var file = new FileStream(handle, FileAccess.Read);
            try
            {
                using var decoder = compressed ? Official.Decoder(file) : null;
                Stream input = (Stream?)decoder ?? file;
                if (Hashes.ComputeDigest(input.Read, 256 * 1024, token, null, Chunk.MaxSize) == digest)
                    return delete ? Native.TryDeletePrivate(path, stamp, handle, token) : size;
            }
            catch (Exception error) when (error is ZstdSharp.ZstdException or InvalidDataException or EndOfStreamException) { }
            if (rejected is { Count: < 4096 }) rejected[stamp] = name;
            return null;
        }
        catch (Exception error) when (Paths.IsFileError(error)) { return null; }
    }

    internal static long Reclaimable(Workspace settings, CancellationToken token, Dictionary<Native.FileStamp, string>? checks = null)
    {
        string chunks = Paths.Safe(settings.CacheDir, WorkspaceLayout.ChunksFolder);
        return Blocks(chunks, token).Sum(b => VerifiedBlock(chunks, b.Name, b.Digest, b.Compressed, token, checks, false) ?? 0);
    }

    public static long Run(Workspace settings, IEnumerable<Manifest> manifests, bool clearChunks, CancellationToken token, Action<string> report,
        Dictionary<Native.FileStamp, string>? earlyChecks = null, Func<bool>? sufficient = null, Action? onRemoved = null, Func<string, string?>? installedVersion = null)
    {
        token.ThrowIfCancellationRequested();
        bool early = earlyChecks != null || installedVersion != null;
        string chunks = Paths.Safe(settings.CacheDir, WorkspaceLayout.ChunksFolder);
        long removed = 0;
        bool Deleted(long size)
        {
            removed += size;
            onRemoved?.Invoke();
            report($"清理下载缓存：已清理 {removed / 1048576.0:F1} MiB");
            return sufficient?.Invoke() == true;
        }
        bool Delete(string root, string name, string? digest = null, long maxSize = long.MaxValue)
        {
            token.ThrowIfCancellationRequested();
            // The stamp and deletion both confirm the resolved name. Early cleanup also rejects links before skipping busy files.
            string path = early ? Paths.Safe(root, name) : Paths.ReadPath(root, name);
            long? size;
            try
            {
                var stamp = Native.TryStamp(path, confirmPath: true);
                if (stamp == null || stamp.Length > maxSize || digest != null && Hashes.Digest(path, token) != digest) return false;
                token.ThrowIfCancellationRequested();
                size = digest == null ? Native.DeleteName(path, stamp.Id, measure: true) : Native.TryDeletePrivate(path, stamp);
            }
            catch (Exception error) when (early && Paths.IsFileError(error)) { return false; }
            return size is long bytes && Deleted(bytes);
        }
        // Index only files on disk. A single cached block must not require a set of every manifest chunk.
        bool installed = manifests.Any();
        if (!installed && !clearChunks && installedVersion == null) return 0;
        Dictionary<string, (string? Raw, string? Compressed)> unused = [];
        foreach (var (name, digest, compressed) in Blocks(chunks, token))
        {
            if (clearChunks && !early) { Delete(chunks, name); continue; }
            ref var files = ref CollectionsMarshal.GetValueRefOrAddDefault(unused, digest, out _);
            if (compressed) files.Compressed = name;
            else files.Raw = name;
        }
        // Startup has no remote manifests yet. Never retire blocks if any local version is uncertain.
        void Keep(Manifest manifest)
        {
            foreach (var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                foreach (var block in entry.Chunks)
                {
                    token.ThrowIfCancellationRequested();
                    if (unused.Remove(block.Md5) && unused.Count == 0) return;
                }
            }
        }
        if (installedVersion != null)
            foreach (var client in settings.Clients)
            {
                if (unused.Count == 0 || Manifest.ReadInstalled(settings, client.Id, token) is not { Data: var data }
                    || data.Version != installedVersion(client.Id)) return 0;
                Keep(data);
            }
        else if (!clearChunks)
            foreach (var manifest in manifests)
            {
                if (unused.Count == 0) break;
                Keep(manifest);
            }
        bool Retire(string? name, string digest, bool compressed) => name != null && (early
            ? VerifiedBlock(chunks, name, digest, compressed, token, earlyChecks, true) is long size && Deleted(size)
            : Delete(chunks, name));
        foreach (var (digest, files) in unused)
            if (Retire(files.Raw, digest, false) || Retire(files.Compressed, digest, true)) return removed;
        if (!installed || installedVersion != null) return removed;
        string packages = Paths.Safe(settings.CacheDir, WorkspaceLayout.SdkFolder);
        if (Directory.Exists(packages))
        {
            var keepSdk = manifests.SelectMany(x => x.Packages).Select(sdk => sdk.Md5).ToHashSet();
            // Check ownership of directories before retiring their matching archives.
            List<string> archives = [];
            foreach (var item in new DirectoryInfo(packages).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                string name = item.Name;
                if (item is FileInfo && name.Length == 36 && name.AsSpan(32) is ".zip") archives.Add(name);
                if (item is not DirectoryInfo || !Hashes.IsDigest(name) || keepSdk.Contains(name)) continue;
                if (early && !File.Exists(item.FullName + ".zip")) { keepSdk.Add(name); continue; }
                try
                {
                    var directory = Paths.Safe(packages, name);
                    var id = Native.DirectoryId(directory) ?? throw new IOException("登录组件缓存目录已丢失。");
                    var markerPath = Paths.Safe(directory, SdkPackageCache.MarkerFile);
                    var stamp = Native.TryStamp(markerPath, confirmPath: true);
                    var marker = Json.ReadCache<SdkCacheMarker>(markerPath);
                    if (marker is not { Tool: SdkPackageCache.ToolName } || marker.GameId != settings.GameId || marker.Package?.Md5 != name)
                    { keepSdk.Add(name); continue; }
                    if (early) continue; // Only private archives may be retired during preparation.
                    removed += Paths.DeleteTree(directory, packages, token, report, id, () =>
                    {
                        if (stamp == null || Native.TryStamp(markerPath, confirmPath: true) != stamp)
                            throw new IOException("登录组件缓存归属发生变化，已停止清理。");
                    });
                    onRemoved?.Invoke();
                }
                catch (Exception error) when (early && Paths.IsFileError(error)) { keepSdk.Add(name); }
            }
            foreach (string name in archives)
            {
                token.ThrowIfCancellationRequested();
                string hash = name[..32];
                if (Hashes.IsDigest(hash) && !keepSdk.Contains(hash) && Delete(packages, name, hash, ChannelSdk.MaxArchiveBytes)) return removed;
            }
        }
        // Missing reference lists mean the installed metadata cannot yet prove
        // which remote-manifest caches are obsolete. Keep them until an update.
        if (manifests.Any(x => x.CachedManifests is not { Count: > 0 })) return removed;
        var retained = manifests.Select(x => x.CachedManifests).Distinct().SelectMany(names => names)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string metadata = settings.Layout.Manifests;
        foreach (string name in Names(metadata))
        {
            token.ThrowIfCancellationRequested();
            if (retained.Contains(name)) continue;
            if (Regex.IsMatch(name, @"^manifest-[a-f0-9]{32}\.bin\z", RegexOptions.CultureInvariant))
            {
                if (Delete(metadata, name, name[9..^4])) return removed;
            }
            else if (!early && settings.Game.Clients.Any(client => name.StartsWith("manifest-" + client.Id + "-", StringComparison.Ordinal))
                && Regex.IsMatch(name, @"^manifest-[A-Za-z0-9_-]+-[a-f0-9]{32}\.json$", RegexOptions.CultureInvariant))
                Delete(metadata, name);
        }
        return removed;
    }
}
