namespace HoYoShared.Core;

internal sealed class PreparationSources(Settings settings, Transaction transaction, IReadOnlyDictionary<string, Manifest> metadata,
    Hashes hashes, Func<Entry, string> objectPath, Func<ChannelSdk, Entry, string> sdkPath)
{
    readonly Dictionary<string, Dictionary<string, Entry>> catalogs = metadata.ToDictionary(x => x.Key,
        x => x.Value.Files.ToDictionary(e => settings.Game.Normalize(e.Name), StringComparer.OrdinalIgnoreCase));

    public (string? Path, bool Common) Find(SwitchItem item, Entry entry)
    {
        var peers = catalogs.Where(x => x.Key != item.Region).OrderBy(x => x.Key == "cn" ? 0 : 1)
            .Select(x => (Region: x.Key, Entry: Engine.Preferred(entry, x.Value, settings.Game))).Where(x => x.Entry != null).ToArray();
        bool common = settings.Game.CanShare(entry) && peers.Any(x => settings.Game.CanShare(x.Entry!));
        string stage = Paths.Safe(item.Stage, entry.Name);
        if (hashes.Matches(stage, entry)) return (stage, common);
        if (common && hashes.Matches(objectPath(entry), entry)) return (objectPath(entry), common);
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
            var step = transaction.Items.SingleOrDefault(x => x.Region == peer.Region);
            var roots = step == null ? settings.Clients.Where(x => x.Id == peer.Region).Select(x => x.Directory) : new[] { step.Stage, step.Root };
            foreach (string root in roots)
            {
                string path = Paths.Safe(root, peer.Entry!.Name);
                if (hashes.Matches(path, entry)) return (path, common);
            }
        }
        return (null, common);
    }
}
