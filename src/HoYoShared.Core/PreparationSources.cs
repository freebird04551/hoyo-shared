namespace HoYoShared.Core;

internal sealed class PreparationSources(Settings settings, Transaction transaction, IReadOnlyDictionary<string, Manifest> metadata,
    Hashes hashes, Func<Entry, string> objectPath, Func<ChannelSdk, Entry, string> sdkPath)
{
    readonly Dictionary<string, Dictionary<string, Entry>> catalogs = metadata.ToDictionary(x => x.Key,
        x => x.Value.Files.ToDictionary(e => settings.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase));
    readonly Dictionary<string, string[]> peerRoots = metadata.Keys.ToDictionary(id => id,
        id => transaction.Items.SingleOrDefault(x => x.Region == id) is { } item ? new[] { item.Stage, item.Root }
            : settings.Clients.Where(x => x.Id == id).Select(x => x.Directory).ToArray());
    readonly Dictionary<string, Entry> cnFiles = metadata["cn"].Entries.ToDictionary(x => settings.Game.Normalize(x.Name), StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, HashSet<string>> sdkFiles = metadata.ToDictionary(x => x.Key,
        x => x.Value.Sdk?.Files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? []);
    readonly Dictionary<(string, Entry), Plan> plans = [];
    readonly Dictionary<(string, Entry), bool> availability = [];
    public bool NeedsRebuild(SwitchItem item, Entry entry) => !availability.GetValueOrDefault((item.Region, entry));
    (string? Path, bool Common) Found(SwitchItem item, Entry entry, string? path, bool common) { availability[(item.Region, entry)] = path != null; return (path, common); }

    sealed record Plan(bool Shareable, bool Common, ChannelSdk? Sdk, Entry Download, (string[] Roots, Entry Entry)[] Peers);
    Plan Prepare(SwitchItem item, Entry entry)
    {
        if (plans.TryGetValue((item.Region, entry), out var plan)) return plan;
        string name = settings.Game.Normalize(entry.Name);
        Entry? Match(IReadOnlyDictionary<string, Entry> catalog) => catalog.TryGetValue(name, out var candidate)
            && candidate.Size == entry.Size && candidate.Md5 == entry.Md5 ? candidate : null;
        var peers = catalogs.Where(x => x.Key != item.Region).OrderBy(x => x.Key == "cn" ? 0 : 1)
            .Select(x => (Roots: peerRoots[x.Key], Entry: Match(x.Value))).Where(x => x.Entry != null)
            .Select(x => (Roots: x.Roots, Entry: x.Entry!)).ToArray();
        bool shareable = settings.Game.CanShare(entry);
        plan = new(shareable, shareable && peers.Any(x => settings.Game.CanShare(x.Entry)),
            sdkFiles[item.Region].Contains(entry.Name) ? metadata[item.Region].Sdk : null, Match(cnFiles) ?? entry, peers);
        plans.Add((item.Region, entry), plan);
        return plan;
    }
    public Entry DownloadEntry(SwitchItem item, Entry entry)
    {
        var download = Prepare(item, entry).Download;
        return download.Name == entry.Name ? download : download with { Name = entry.Name };
    }

    // Reuse an independent file from this client only. Runtime files are copied
    // separately; config.ini is rewritten while preparing the new directory.
    public bool CanLinkToStage(SwitchItem item, Entry entry, string source) => Prepare(item, entry).Shareable
        || !entry.Name.Equals("config.ini", StringComparison.OrdinalIgnoreCase)
            && Paths.Equal(source, Paths.Safe(item.Root, entry.Name)) && Native.Stat(source).Links == 1;

    public (string? Path, bool Common) Find(SwitchItem item, Entry entry)
    {
        var plan = Prepare(item, entry);
        bool common = plan.Common;
        string stage = Paths.Safe(item.Stage, entry.Name);
        if (hashes.Matches(stage, entry)) return Found(item, entry, stage, common);
        if (common)
        {
            string pooled = objectPath(entry);
            if (hashes.Matches(pooled, entry)) return Found(item, entry, pooled, common);
        }
        string own = Paths.Safe(item.Root, entry.Name);
        if (hashes.Matches(own, entry)) return Found(item, entry, own, common);
        if (plan.Sdk is { } sdk)
        {
            string path = sdkPath(sdk, entry);
            if (!hashes.Matches(path, entry)) throw new IOException("登录组件缓存校验失败，请重新检查更新。");
            return Found(item, entry, path, common);
        }
        foreach (var peer in plan.Peers)
        {
            foreach (string root in peer.Roots)
            {
                string path = Paths.Safe(root, peer.Entry.Name);
                if (hashes.Matches(path, entry)) return Found(item, entry, path, common);
            }
        }
        return Found(item, entry, null, common);
    }
}
