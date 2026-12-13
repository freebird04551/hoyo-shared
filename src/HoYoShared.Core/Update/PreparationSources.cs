namespace HoYoShared.Core;

internal sealed class PreparationSources(Workspace settings, Transaction transaction, ManifestCatalog catalog,
    Hashes hashes, Func<Entry, string> objectPath, Func<ChannelSdk, Entry, string> sdkPath)
{
    public ManifestCatalog Catalog { get; } = catalog;
    readonly string[] priority = catalog.Manifests.Keys.OrderBy(id => id == "cn" ? 0 : 1).ToArray();
    readonly Dictionary<string, string[]> peerRoots = catalog.Manifests.Keys.ToDictionary(id => id,
        id => transaction.Items.SingleOrDefault(x => x.Region == id) is { } item ? new[] { item.Stage, item.Root }
            : settings.Clients.Where(x => x.Id == id).Select(x => x.Directory).ToArray());
    readonly Dictionary<(string, Entry), Plan> plans = [];

    sealed record Plan(bool Shareable, bool Common, ChannelSdk? Sdk, Entry Download, (string[] Roots, Entry Entry)[] Peers);
    Plan Prepare(SwitchItem item, Entry entry)
    {
        if (plans.TryGetValue((item.Region, entry), out var plan)) return plan;
        string name = settings.Game.Normalize(entry.Name);
        Entry? Match(IReadOnlyDictionary<string, Entry> catalog) => catalog.TryGetValue(name, out var candidate)
            && candidate.Size == entry.Size && candidate.Md5 == entry.Md5 ? candidate : null;
        var peers = priority.Where(id => id != item.Region)
            .Select(id => (Roots: peerRoots[id], Entry: Match(Catalog.ByName(id)))).Where(x => x.Entry != null)
            .Select(x => (x.Roots, Entry: x.Entry!)).ToArray();
        bool shareable = settings.Game.CanShare(entry);
        plan = new(shareable, shareable && peers.Any(x => settings.Game.CanShare(x.Entry)),
            Catalog.Sdk(item.Region, entry.Name), Match(Catalog.Downloads) ?? entry, peers);
        plans.Add((item.Region, entry), plan);
        return plan;
    }
    public Entry DownloadEntry(SwitchItem item, Entry entry)
    {
        var download = Prepare(item, entry).Download;
        return download.Name == entry.Name ? download : download with { Name = entry.Name };
    }

    // Only the current client's independent, single-link files can be linked into its stage.
    internal readonly record struct Source(string? Path, string Stage, bool Common, bool Shareable, bool Own = false, bool Pooled = false)
    {
        public bool CanLink => Shareable || Own && Native.Stat(Path!).Links == 1;
    }

    public Source Find(SwitchItem item, Entry entry)
    {
        if (OperationMetrics.Active.Value is { } metrics) metrics.Lookups++;
        var plan = Prepare(item, entry);
        string stage = Paths.Safe(item.Stage, entry.Name);
        Source Found(string? path, bool own = false, bool pooled = false) =>
            new(path, stage, plan.Common, plan.Shareable, own, pooled);
        if (hashes.Matches(stage, entry)) return Found(stage);
        if (plan.Common)
        {
            string pooled = objectPath(entry);
            if (hashes.Matches(pooled, entry)) return Found(pooled, pooled: true);
        }
        string own = Paths.Safe(item.Root, entry.Name);
        if (hashes.Matches(own, entry)) return Found(own, own: !entry.Name.Equals("config.ini", StringComparison.OrdinalIgnoreCase));
        if (plan.Sdk is { } sdk)
        {
            string path = sdkPath(sdk, entry);
            if (!hashes.Matches(path, entry)) throw new IOException("登录组件缓存校验失败，请重新检查更新。");
            return Found(path);
        }
        foreach (var peer in plan.Peers)
        {
            foreach (string root in peer.Roots)
            {
                string path = Paths.Safe(root, peer.Entry.Name);
                if (hashes.Matches(path, entry)) return Found(path);
            }
        }
        return Found(null);
    }
}
