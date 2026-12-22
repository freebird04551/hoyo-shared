using System.Collections.Immutable;

namespace HoYoShared.Core;

// Built after SDK resolution and selection. Only this operation owns the derived indexes.
internal sealed class ManifestCatalog(Workspace workspace, IReadOnlyDictionary<string, Manifest> manifests)
{
    readonly Dictionary<string, ImmutableArray<Entry>> selected = [];
    readonly Dictionary<string, Dictionary<string, Entry>> byName = [];
    readonly Dictionary<string, Manifest?> installed = [];
    readonly Dictionary<Manifest, CatalogSignatures> signatures = new(ReferenceEqualityComparer.Instance);
    Dictionary<string, Entry>? downloads;
    readonly Dictionary<string, Dictionary<string, ChannelSdk>> packages = [];
    public IReadOnlyDictionary<string, Entry> Downloads => downloads ??=
        manifests["cn"].Entries.Where(e => e.Category != "launcher-plugin")
            .ToDictionary(e => workspace.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase);
    public ChannelSdk? Sdk(string region, string path)
    {
        if (!packages.TryGetValue(region, out var names))
            packages.Add(region, names = manifests[region].Packages
                .SelectMany(package => package.Files, (package, file) => (file.Name, package))
                .ToDictionary(x => x.Name, x => x.package, StringComparer.OrdinalIgnoreCase));
        return names.GetValueOrDefault(path);
    }

    public IReadOnlyDictionary<string, Manifest> Manifests => manifests;
    public Manifest this[string region] => manifests[region];

    public ImmutableArray<Entry> Files(string region)
    {
        if (!selected.TryGetValue(region, out var entries))
            selected.Add(region, entries = manifests[region].Files.ToImmutableArray());
        return entries;
    }

    public IReadOnlyDictionary<string, Entry> ByName(string region)
    {
        if (!byName.TryGetValue(region, out var names))
            byName.Add(region, names = Files(region).ToDictionary(e => workspace.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase));
        return names;
    }

    readonly Dictionary<string, HashSet<string>> tracked = [];
    public IReadOnlySet<string> Tracked(string region)
    {
        if (!tracked.TryGetValue(region, out var names))
        {
            names = (Installed(region)?.TrackedFiles ?? []).Concat(this[region].TrackedFiles)
                .Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            names.UnionWith(["config.ini", WorkspaceLayout.StageMarker]);
            tracked.Add(region, names);
        }
        return names;
    }

    public Manifest? Installed(string region)
    {
        if (!installed.TryGetValue(region, out var previous))
            installed.Add(region, previous = Manifest.ReadInstalled(workspace, region));
        return previous;
    }

    public CatalogSignatures Signatures(Manifest manifest, CancellationToken token)
    {
        if (!signatures.TryGetValue(manifest, out var value))
            signatures.Add(manifest, value = CatalogSignatures.Create(manifest.Entries, token));
        return value;
    }

    public IEnumerable<(ClientPath Client, Entry Entry)> Shareable() =>
        workspace.Clients.Count < 2 ? [] :
        workspace.Clients.SelectMany(client => Files(client.Id).Where(workspace.Game.CanShare).Select(entry => (client, entry)));

    public IEnumerable<IGrouping<(string Md5, long Size), (ClientPath Client, Entry Entry)>> SharedGroups() =>
        Shareable().GroupBy(x => (x.Entry.Md5, x.Entry.Size)).Where(g => g.Any(x => x.Client.Id != g.First().Client.Id));
}
