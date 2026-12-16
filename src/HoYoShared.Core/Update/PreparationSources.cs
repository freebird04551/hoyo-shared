namespace HoYoShared.Core;

internal sealed class PreparationSources(Workspace settings, Transaction transaction, ManifestCatalog catalog,
    Hashes hashes, SdkPackageCache sdkCache)
{
    public ManifestCatalog Catalog { get; } = catalog;
    readonly (string Region, string[] Roots)[] priority = catalog.Manifests.Keys.OrderByDescending(id => id == "cn")
        .Select(id => (id, transaction.Items.SingleOrDefault(x => x.Region == id) is { } item
            ? new[] { item.Stage, item.Root }
            : settings.Clients.Where(x => x.Id == id).Select(x => x.Directory).ToArray())).ToArray();
    readonly Dictionary<(string, Entry), Plan> plans = [];

    sealed record Plan(bool Shareable, bool Common, ChannelSdk? Sdk, Entry Download, (string[] Roots, Entry Entry)[] Peers);
    Plan Prepare(SwitchItem item, Entry entry)
    {
        if (plans.TryGetValue((item.Region, entry), out var plan)) return plan;
        string name = settings.Game.Normalize(entry.Name);
        Entry? Match(IReadOnlyDictionary<string, Entry> catalog) => catalog.TryGetValue(name, out var candidate)
            && candidate.Size == entry.Size && candidate.Md5 == entry.Md5 ? candidate : null;
        var peers = priority.Where(peer => peer.Region != item.Region)
            .Select(peer => (peer.Roots, Entry: Match(Catalog.ByName(peer.Region)))).Where(x => x.Entry != null)
            .Select(x => (x.Roots, Entry: x.Entry!)).ToArray();
        bool shareable = settings.Game.CanShare(entry);
        plan = new(shareable, shareable && peers.Any(x => settings.Game.CanShare(x.Entry)),
            Catalog.Sdk(item.Region, entry.Name), Match(Catalog.Downloads) ?? entry, peers);
        plans.Add((item.Region, entry), plan);
        return plan;
    }

    // Only the current client's independent, single-link files can be linked into its stage.
    internal readonly record struct Source(string? Path, string Stage, Entry Entry, bool Common, bool Shareable,
        bool Own = false, bool ReuseStage = false)
    {
        public bool CanLink => Shareable || Own && Native.Stat(Path!).Links == 1;
    }

    public Source Find(SwitchItem item, Entry entry, bool publishShared = false)
    {
        if (OperationMetrics.Active.Value is { } metrics) metrics.Lookups++;
        var plan = Prepare(item, entry);
        string stage = Paths.Safe(item.Stage, entry.Name, out bool staged);
        Source Found(string path, bool own = false, bool reuseStage = false) =>
            new(path, stage, entry, plan.Common, plan.Shareable, own, reuseStage);
        if (staged && hashes.Matches(stage, entry))
        {
            if (plan.Shareable) return Found(stage, reuseStage: true);
            // Only the matching live file will lose its other name during backup cleanup.
            var file = Native.Stat(stage);
            bool independent = file.Links == 1 || file.Links == 2
                && Native.TryStamp(Paths.Safe(item.Root, entry.Name))?.Id == file.Id;
            return Found(stage, reuseStage: independent);
        }
        if (plan.Common)
        {
            var (pooled, file) = hashes.OpenForScan(settings.SharedDir, WorkspaceLayout.ObjectName(entry.Md5), entry, default);
            using (file)
            {
                if (publishShared && file?.TryPublishLink(stage) == true) return Found(stage, reuseStage: true);
                if (!publishShared && file?.Check() == true) return Found(pooled);
            }
        }
        string own = Paths.Safe(item.Root, entry.Name);
        if (hashes.Matches(own, entry)) return Found(own, own: !entry.Name.Equals("config.ini", StringComparison.OrdinalIgnoreCase));
        if (plan.Sdk is { } sdk)
        {
            string path = sdkCache.FilePath(sdk, entry);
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
        var download = plan.Download;
        if (download.Name != entry.Name) download = download with { Name = entry.Name };
        return new(null, stage, download, plan.Common, plan.Shareable);
    }
}
