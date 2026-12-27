using System.Collections.Immutable;

namespace HoYoShared.Core;

using AssetGroups = Dictionary<AssetKey, AssetGroup>;

internal sealed class AssetGroup() : List<(ClientPath Client, Entry Entry)>(2)
{
    public AssetKey Key => this[0].Entry.Key;
    public int Preferred;
}

// Built after SDK resolution and selection. Only this operation owns the derived indexes.
internal sealed class ManifestCatalog(Workspace workspace, IReadOnlyDictionary<string, Manifest> manifests, CancellationToken token = default)
{
    sealed class RegionIndex(Workspace workspace, string id, CancellationToken token)
    {
        public readonly Lazy<Manifest.Installed?> Installed = new(() => Manifest.ReadInstalled(workspace, id, token));
        public Entry[]? Obsolete;
        public Dictionary<string, Entry>? ByName, Previous;
        public Dictionary<string, ChannelSdk>? Packages;
    }

    readonly IEqualityComparer<string> resourceNames = EqualityComparer<string>.Create(
        (a, b) => workspace.Game.ResourceKey(a!).Equals(workspace.Game.ResourceKey(b!), StringComparison.OrdinalIgnoreCase),
        name => string.GetHashCode(workspace.Game.ResourceKey(name), StringComparison.OrdinalIgnoreCase));
    readonly Dictionary<string, ImmutableArray<Entry>> selected = [];
    Dictionary<string, RegionIndex>? regions;
    RegionIndex IndexFor(string id) =>
        (regions ??= manifests.Keys.ToDictionary(key => key, key => new RegionIndex(workspace, key, token)))[id];
    readonly Dictionary<Manifest, CatalogSignatures> signatures = new(ReferenceEqualityComparer.Instance);
    public IReadOnlyDictionary<string, Manifest> Manifests => manifests;
    public Manifest this[string region] => manifests[region];
    // Resolved manifests are fixed for this update. Recheck the on-disk bytes at publication.
    (ClientInfo Info, long Add, long Release, string? Digest)[]? saves;
    public IEnumerable<ClientInfo> SaveOrder => saves?.Select(x => x.Info) ?? workspace.ClientsInOrder.Select(x => x.Info);
    public long PlanSaves(long unit)
    {
        saves = workspace.ClientsInOrder.Select(x =>
        {
            token.ThrowIfCancellationRequested();
            string id = x.Info.Id, path = workspace.Layout.Manifest(id);
            var (bytes, digest) = Json.Compare(path, this[id], token);
            long release = bytes > 0 && Native.TryStat(path) is { Links: 1 } old ? old.Allocation : 0;
            return (x.Info, Add: Preflight.Allocated(bytes, unit), Release: release, digest);
        }).OrderBy(x => SpacePlan.Priority(x.Add, x.Release)).ToArray();
        long used = 0, peak = 0;
        foreach (var (_, add, release, _) in saves)
        {
            peak = Math.Max(peak, checked(used + add));
            used = checked(used + add - release);
        }
        return peak;
    }
    public async Task<(string Digest, bool Replaced)> SaveAsync(string region, Func<long>? freeSpace = null)
    {
        string path = workspace.Layout.Manifest(region);
        token.ThrowIfCancellationRequested();
        var (_, added, _, expected) = saves?.FirstOrDefault(x => x.Info.Id == region) ?? default;
        if (expected != null)
        {
            using var file = Json.OpenExisting(path);
            if (file != null && Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) == expected) return (expected, false);
        }
        // Recheck after earlier replacements. Never charge for an already identical manifest.
        if (freeSpace?.Invoke() is long free && (added > free || added == 0 && free <= Preflight.ManifestPlanningThreshold))
        {
            var (bytes, digest) = Json.Compare(path, this[region], token);
            if (digest != null) return (digest, false);
            long gap = Preflight.Allocated(bytes, Native.AllocationUnit(workspace.DataDir)) - freeSpace();
            if (gap > 0) throw new Preflight.Shortage($"磁盘空间不足，保存资源清单还需腾出 {Math.Ceiling(gap / 1048576.0)} MiB。");
        }
        return Json.WriteIfChanged(path, this[region], token);
    }

    IReadOnlyDictionary<string, Entry>? downloads;
    IReadOnlyDictionary<string, Entry> Downloads()
    {
        if (!manifests.TryGetValue("cn", out var cn)) return ImmutableDictionary<string, Entry>.Empty;
        // With no overrides or omissions the peer lookup is also the download lookup.
        if (cn.Sdk == null && selected.TryGetValue("cn", out var files) && files.Length == cn.Entries.Count
            && !cn.Entries.Exists(e => e.Category == "launcher-plugin")) return ByName("cn");
        return cn.Entries.Where(e => e.Category != "launcher-plugin").ToDictionary(Name, resourceNames);
    }
    string Name(Entry file) { token.ThrowIfCancellationRequested(); return file.Name; }
    public Entry Download(Entry entry) => (downloads ??= Downloads()).TryGetValue(entry.Name, out var cn) && cn.Key == entry.Key
        ? cn.Name == entry.Name ? cn : cn with { Name = entry.Name } : entry;

    public ImmutableArray<Entry> Files(string region) =>
        selected.TryGetValue(region, out var files) ? files : selected[region] = manifests[region].SelectFiles(token).ToImmutableArray();

    public IReadOnlyDictionary<string, Entry> ByName(string region) => IndexFor(region).ByName ??=
        Files(region).ToDictionary(Name, resourceNames);

    public ChannelSdk? Sdk(string region, string path) =>
        this[region] is { Sdk: null, Plugins.Count: 0 } ? null : (IndexFor(region).Packages ??= this[region].Packages
            .SelectMany(package => package.Files, (package, file) => (file.Name, package))
            .ToDictionary(x => x.Name, x => x.package, StringComparer.OrdinalIgnoreCase)).GetValueOrDefault(path);

    public Manifest.Installed? Installed(string region) => IndexFor(region).Installed.Value;

    public Entry? Previous(string region, string name) =>
        (IndexFor(region).Previous ??= (Installed(region)?.Files ?? [])
            .ToDictionary(Name, StringComparer.OrdinalIgnoreCase)).GetValueOrDefault(name);

    public CatalogSignatures Signatures(Manifest manifest)
    {
        if (signatures.TryGetValue(manifest, out var known)) return known;
        // Overseas regions often share a layout distinct from CN. Create still checks every block.
        var files = manifest.Entries;
        var baseline = signatures.LastOrDefault(pair => pair.Value.Count == files.Count && files.Count > 0
            && pair.Key.Entries[0].Name == files[0].Name && pair.Key.Entries[0].Key == files[0].Key);
        return signatures[manifest] = CatalogSignatures.Create(files, token, baseline.Key == null ? signatures.FirstOrDefault() : baseline);
    }

    AssetGroups GroupAssets(Func<string, IEnumerable<Entry>> files, Func<Entry, bool> include, int capacity = 0)
    {
        AssetGroups groups = new(capacity);
        foreach (var client in workspace.Clients)
            foreach (var entry in files(client.Id))
            {
                token.ThrowIfCancellationRequested();
                if (!include(entry)) continue;
                ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, entry.Key, out _);
                if (group?.Count == 2) group.EnsureCapacity(workspace.Clients.Count);
                (group ??= new()).Add((client, entry));
            }
        return groups;
    }

    AssetGroups? assets, retired;
    public AssetGroups Assets => assets ??= GroupAssets(id => Files(id), workspace.Game.CanShare, Files(workspace.Clients[0].Id).Length);

    public Entry[] Obsolete(string region)
    {
        ref var obsolete = ref IndexFor(region).Obsolete;
        if (obsolete != null) return obsolete;
        if (Installed(region) is not { Files: var previous }) return obsolete = [];
        var current = Files(region);
        // Version changes often keep the same file names in manifest order.
        if (previous.Count == current.Length && previous.Select(Name).SequenceEqual(current.Select(e => e.Name)))
            return obsolete = [];
        var names = new HashSet<string>(current.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in current) names.Add(Name(entry));
        return obsolete = previous.Where(e => !names.Contains(Name(e)) && workspace.Game.CanShare(e)).ToArray();
    }

    public string? FindSource(AssetKey key, Func<(ClientPath Client, Entry Entry), string?> match)
    {
        if (!Assets.TryGetValue(key, out var current)) return null;
        // Try the last verified peer first without changing the publication order.
        int first = current.Preferred;
        if (match(current[first]) is { } preferred) return preferred;
        for (int i = 0; i < current.Count; i++)
        {
            if (i == first || match(current[i]) is not { } path) continue;
            if (workspace.Clients.Count > 2) current.Preferred = i;
            return path;
        }
        retired ??= GroupAssets(Obsolete, e => Assets.ContainsKey(e.Key));
        return retired.GetValueOrDefault(key)?.Select(match).FirstOrDefault(path => path != null);
    }

    // Drop the installed manifests and per-region lookups before indexing the new catalogs.
    public IEnumerable<ResourceIndex.Catalog> ForIndex()
    {
        downloads = null;
        retired = null;
        regions = null;
        foreach (var (client, directory) in workspace.ClientsInOrder)
        {
            var manifest = this[client.Id];
            yield return new(directory, manifest, Signatures(manifest), "更新资源索引·" + client.Name);
        }
        signatures.Clear();
    }

    public AssetGroup[] TakeSharedGroups()
    {
        var groups = workspace.Clients.Count < 2 ? [] : Assets.Values.Where(g =>
        {
            token.ThrowIfCancellationRequested();
            return g[0].Client.Id != g[^1].Client.Id;
        }).ToArray();
        assets = null;
        return groups;
    }
}
