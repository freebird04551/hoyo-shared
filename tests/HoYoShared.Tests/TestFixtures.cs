using HoYoShared.Core;

internal static class TestFixtures
{
    public static async Task Reconstruct(this Engine engine, Entry entry, string target,
        Dictionary<(string, int), List<LocalChunk>> index,
        Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes = null)
    {
        try
        { await engine.Resources.Reconstruct(entry, target, index, providers, hashes, engine.Context.Token, 8); }
        finally { engine.Resources.ClearLocalReaders(); }
    }

    // Preserve caller order. Some tests deliberately put the global client first.
    public static Workspace Workspace(string root, string game, params string[] regions) =>
        HoYoShared.Core.Workspace.Create(root, game, regions.Select(id => new ClientPath(id, Path.Combine(root, id switch
        {
            "cn" => "CN", "global" => "Global", "bili" => "Bili",
            _ => throw new ArgumentOutOfRangeException(nameof(regions))
        }))));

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
