namespace HoYoShared.Core;

internal sealed class PreparationSources(Workspace settings, ManifestCatalog catalog, Hashes hashes, SdkPackageCache sdkCache)
{
    public ManifestCatalog Catalog => catalog;
    public Hashes Hashes => hashes;
    public readonly HashSet<Entry> Pending = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ChunkKey, int> Demand = [];
    public HashSet<ChunkKey>? Deferred { get; private set; }
    Dictionary<string, (string Id, long Length, bool[] Mask)>? unchanged;

    // Only out-of-order manifests need a second layout. Bound the two arrays to 1 MiB of references.
    Dictionary<string, (Entry File, Chunk[] Original, Chunk[] Sorted)>? sorted;
    int sortedCount;
    public Chunk[]? TakeSorted(Source source) =>
        sorted?.Remove(source.Target, out var plan) == true && plan.File == source.Download &&
        CollectionsMarshal.AsSpan(source.Download.Chunks).SequenceEqual(plan.Original) ? plan.Sorted : null;

    public IReadOnlyList<Chunk> PlanChunks(string region, Source source, Native.FileInfo? live, CancellationToken token)
    {
        var chunks = ManifestParser.Validate(source.Download, token);
        if (chunks is Chunk[] ordered && ordered.Length <= 65536 - sortedCount)
        {
            (sorted ??= [])[source.Target] = (source.Download, source.Download.Chunks.ToArray(), ordered);
            sortedCount += ordered.Length;
        }
        var old = live != null && catalog.Previous(region, source.Download.Name) is { } previous &&
            previous.Size == live.Length && previous.Key != source.Download.Key ? previous.Chunks : null;
        bool[]? mask = null;
        for (int i = 0, j = 0; i < chunks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var chunk = chunks[i];
            ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(Demand, chunk.Key, out _);
            if (checked(++count) == 2) Deferred?.Remove(chunk.Key); // Only single-use blocks may skip source lookup.
            if (old == null || live == null) continue;
            // Splits can change block indices without moving later bytes.
            while (j < old.Count && (old[j] == null || old[j].Offset < chunk.Offset)) j++;
            if (j == old.Count || old[j].Offset != chunk.Offset || old[j].Key != chunk.Key || chunk.Offset + chunk.Size > live.Length) continue;
            (mask ??= new bool[chunks.Count])[i] = true;
            if (count == 1) (Deferred ??= []).Add(chunk.Key);
        }
        if (mask != null && live != null) (unchanged ??= [])[source.Target] = (live.Id, live.Length, mask);
        return chunks;
    }

    // Only hints for this in-place target. Publication still requires a full digest.
    public bool[]? TakeUnchanged(string path, Native.FileInfo? live, int count) =>
        unchanged?.Remove(path, out var plan) == true && live?.Id == plan.Id &&
        live.Length == plan.Length && count == plan.Mask.Length ? plan.Mask : null;

    internal readonly record struct Source(string Target, string? Path, Entry Download, bool Link, Native.FileInfo? Existing, bool Shareable)
    {
        public bool Ready => Path == Target && (Link || Existing?.Links == 1);
        public Native.FileStamp? ConfirmTarget(Native.FileInfo? live = null)
        {
            var stamp = Native.TryStamp(Target, confirmPath: true);
            if (stamp?.Fingerprint != (live ?? Existing)?.Fingerprint) throw new IOException("目标文件已变化：" + Target);
            return stamp;
        }
    }

    Entry? PeerFile(ClientPath peer, ClientPath client, Entry entry) =>
        peer.Id != client.Id && catalog.ByName(peer.Id).TryGetValue(entry.Name, out var candidate) && candidate.Key == entry.Key
            ? candidate : null;

    internal readonly record struct Target(string Path, bool Exists, Native.FileInfo? File);
    static Target Inspect(string root, string name, Dictionary<(string, string), string?>? misses, bool installed = false)
    {
        if (misses?.GetValueOrDefault((root, name)) is { } missing) return new(missing, false, null);
        string path = Paths.Safe(root, name, out bool exists, out var file, installed: installed);
        return new(path, exists, file);
    }
    // Reuse the planning probe for both the batched hash lookup and the space estimate.
    public IEnumerable<(Entry, Target)> Targets(ClientPath client, Dictionary<(string, string), string?> misses, IoScheduler io, CancellationToken token)
    {
        var files = catalog.Files(client.Id);
        bool installed = catalog.Installed(client.Id) != null;
        var batch = new Target[VerificationScan.BatchSize];
        for (int start = 0; start < files.Length; start += batch.Length)
        {
            int count = Math.Min(batch.Length, files.Length - start);
            io.Inspect(client.Directory, count, token, i => batch[i] = Inspect(client.Directory, files[start + i].Name, misses, installed));
            hashes.PrepareKeys(batch, count, static x => x.File?.Fingerprint);
            for (int i = 0; i < count; i++) yield return (files[start + i], batch[i]);
        }
    }
    public Source Find(ClientPath client, Entry entry, CancellationToken token,
        Dictionary<(string, string), string?>? misses = null, string? plannedLink = null,
        HashSet<AssetKey>? plannedFiles = null, Target? inspected = null)
    {
        if (OperationMetrics.Current is { } metrics) Interlocked.Increment(ref metrics.Lookups);
        // Plan only. A miss on an existing file still needs its allocation counted when it becomes the target.
        var local = inspected ?? Inspect(client.Directory, entry.Name, misses);
        bool shareable = settings.Game.CanShare(entry);
        Source From(string? path, bool link = false, Entry? download = null) =>
            new(local.Path, path, download ?? entry, link, local.File, shareable);
        string? Match(string root, string name, Target? known = null)
        {
            if (known == null && misses?.ContainsKey((root, name)) == true) return null;
            var (path, found, file) = known ?? Inspect(root, name, null);
            if (file?.Length == entry.Size && hashes.Matches(path, entry, false, token, file)) return path;
            misses?[(root, name)] = found ? null : path;
            return null;
        }
        if (Match(client.Directory, entry.Name, local) != null) return From(local.Path, shareable);
        if (catalog.Sdk(client.Id, entry.Name) is { } package)
        {
            string sdk = sdkCache.FilePath(package, entry);
            if (!hashes.Matches(sdk, entry, cancellation: token)) throw new IOException("登录组件缓存校验失败，请重新检查更新。");
            return From(sdk);
        }
        if (shareable)
        {
            // A prior rebuild already covers this content. Only planning can skip the peer search.
            if (plannedFiles?.Contains(entry.Key) == true) return From(null);
            // The estimate can reuse a confirmed source. Build always resolves it again.
            if ((plannedLink ?? Match(settings.SharedDir, WorkspaceLayout.ObjectName(entry.Md5))) is { } link)
                return From(link, true);
            string? MatchPeer((ClientPath Client, Entry Entry) peer)
            {
                if (peer.Client.Id == client.Id && peer.Entry.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)) return null;
                return Match(peer.Client.Directory, peer.Entry.Name) is { } path && !Native.HasStreams(path) ? path : null;
            }
            if (catalog.FindSource(entry.Key, MatchPeer) is { } source) return From(source, true);
        }
        foreach (var peer in settings.Clients)
        {
            if (PeerFile(peer, client, entry) is not { } candidate || shareable && settings.Game.CanShare(candidate)) continue;
            if (Match(peer.Directory, candidate.Name) is { } path)
                return From(path);
        }
        return From(null, download: catalog.Download(entry));
    }

    // Every name for an in-place write must be a selected resource with the same
    // destination content, or the old pool name which we retire before writing.
    public Native.FileInfo? Writable(ClientPath client, Source source, bool apply)
    {
        if (source.Existing is not { } file || !source.Shareable ||
            (File.GetAttributes(source.Target) & (FileAttributes.ReadOnly | FileAttributes.Encrypted | FileAttributes.Compressed)) != 0)
            return null;
        if (file.Links == 1) return file;
        var entry = source.Download;
        int known = 1;
        foreach (var peer in settings.Clients)
            if (PeerFile(peer, client, entry) is { } next && settings.Game.CanShare(next)
                && Native.ContentStamp(Paths.ReadPath(peer.Directory, next.Name), confirmPath: true)?.Id == file.Id)
                known++;
        string pool = settings.Layout.ObjectPath(catalog.Previous(client.Id, entry.Name)?.Md5 ?? entry.Md5);
        bool linked = Native.ContentStamp(pool, confirmPath: true)?.Id == file.Id;
        if (file.Links != known + (linked ? 1 : 0)) return null;
        if (!linked || !apply) return file;
        Native.DeleteName(pool, file.Id);
        var current = Native.TryStat(source.Target, confirmPath: true);
        if (current?.Id != file.Id || current.Links != known || current.Length != file.Length)
            throw new IOException("共享资源在更新前发生变化：" + source.Target);
        return current;
    }
}
