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

    public Entry DownloadEntry(Entry entry) => Engine.Preferred(entry, cnFiles, settings.Game) is { } preferred ? preferred with { Name = entry.Name } : entry;

    // Reuse an independent file from this client only. Runtime files are copied
    // separately; config.ini is rewritten while preparing the new directory.
    public bool CanLinkToStage(SwitchItem item, Entry entry, string source) => settings.Game.CanShare(entry)
        || !entry.Name.Equals("config.ini", StringComparison.OrdinalIgnoreCase)
            && Paths.Equal(source, Paths.Safe(item.Root, entry.Name)) && Native.Stat(source).Links == 1;

    public (string? Path, bool Common) Find(SwitchItem item, Entry entry)
    {
        var peers = catalogs.Where(x => x.Key != item.Region).OrderBy(x => x.Key == "cn" ? 0 : 1)
            .Select(x => (Region: x.Key, Entry: Engine.Preferred(entry, x.Value, settings.Game))).Where(x => x.Entry != null).ToArray();
        bool common = settings.Game.CanShare(entry) && peers.Any(x => settings.Game.CanShare(x.Entry!));
        string stage = Paths.Safe(item.Stage, entry.Name);
        if (hashes.Matches(stage, entry)) return (stage, common);
        if (common)
        {
            string pooled = objectPath(entry);
            if (hashes.Matches(pooled, entry)) return (pooled, common);
        }
        string own = Paths.Safe(item.Root, entry.Name);
        if (hashes.Matches(own, entry)) return (own, common);
        if (metadata[item.Region].Sdk is { } sdk && sdk.Files.Any(x => x.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)))
        {
            string path = sdkPath(sdk, entry);
            if (!hashes.Matches(path, entry)) throw new IOException("登录组件缓存校验失败，请重新检查更新。");
            return (path, common);
        }
        foreach (var peer in peers)
        {
            foreach (string root in peerRoots[peer.Region])
            {
                string path = Paths.Safe(root, peer.Entry!.Name);
                if (hashes.Matches(path, entry)) return (path, common);
            }
        }
        return (null, common);
    }
}
