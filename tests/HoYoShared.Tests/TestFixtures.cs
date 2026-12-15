using HoYoShared.Core;

internal static class TestFixtures
{
    public static async Task Reconstruct(this Engine engine, Entry entry, string target,
        Dictionary<(string, int), List<LocalChunk>> index,
        Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes = null)
    {
        try
        { await engine.Resources.Reconstruct(entry, target, index, providers, hashes, engine.Context.Token, 8); }
        finally { engine.Resources.Resolver.Clear(); }
    }

    // Preserve caller order. Some tests deliberately put the global client first.
    public static Workspace Workspace(string root, string game, params string[] regions) =>
        HoYoShared.Core.Workspace.Create(root, game, regions.Select(id => new ClientPath(id, Path.Combine(root, id switch
        {
            "cn" => "CN", "global" => "Global", "bili" => "Bili",
            _ => throw new ArgumentOutOfRangeException(nameof(regions))
        }))));

    public static (byte[] Bytes, Entry Entry) LocalResource()
    {
        var bytes = "reusable game resource fixture"u8.ToArray();
        var digest = Hashes.Digest(bytes);
        return (bytes, new Entry
        {
            Name = "GenshinImpact_Data/StreamingAssets/AssetBundles/a.blk",
            Size = bytes.Length,
            Md5 = digest,
            Chunks = [new() { Id = "chunk-id", Md5 = digest, Size = bytes.Length, CompressedSize = bytes.Length }]
        });
    }

    public static Entry FileEntry(string name, byte[] data, string prefix)
    {
        string digest = Hashes.Digest(data);
        return new()
        {
            Name = name, Md5 = digest, Size = data.Length,
            Chunks = [new() { Id = digest, Md5 = digest, Size = data.Length, CompressedSize = data.Length }],
            Download = new() { UrlPrefix = prefix }
        };
    }

    public static Manifest ClientManifest(ClientInfo client, string version, string resourceName,
        byte[] resource, byte[] executable, string prefix) => new()
    {
        Version = version,
        Entries = [FileEntry(client.DataDirectory + resourceName, resource, prefix), FileEntry(client.Executable, executable, prefix)]
    };
}

internal sealed class TestJournal : IChangeJournal
{
    public JournalPoint Point = new(1, 0, 10);
    public List<FileChange> Changes = [];
    public bool Lost, Unavailable;
    public JournalPoint? Capture(string root) => Unavailable ? null : Point;
    public IReadOnlyList<FileChange>? Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token) =>
        Lost || previous.Id != current.Id || previous.Next < current.First ? null : Changes;
}

internal static class FixtureBytes
{
    public static byte[] Varint(ulong value)
    {
        List<byte> bytes = [];
        while (value >= 128)
        {
            bytes.Add((byte)((value & 127) | 128));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    public static byte[] Concat(params byte[][] arrays) => arrays.SelectMany(x => x).ToArray();
}
