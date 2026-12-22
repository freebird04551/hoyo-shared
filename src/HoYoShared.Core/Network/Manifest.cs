using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

public sealed record Download
{
    public string UrlPrefix { get; init; } = "";
    public string UrlSuffix { get; init; } = "";
    public int Compression { get; init; }
    public int Encryption { get; init; }
    internal bool Supported => Encryption == 0 && Compression is 0 or 1;
}
public sealed record Chunk
{
    internal const int MaxSize = 64 * 1024 * 1024, MaxCompressedSize = 80 * 1024 * 1024;
    [JsonPropertyName("1")] public string Id { get; init; } = "";
    [JsonPropertyName("2")] public string Md5 { get; init; } = "";
    [JsonPropertyName("3")]
    public long Offset { get; init; }
    [JsonPropertyName("4")]
    public long CompressedSize { get; init; }
    [JsonPropertyName("5")]
    public int Size { get; init; }
    [JsonPropertyName("7")] public string CompressedMd5 { get; init; } = "";

    // Small compressed reads may rent a power-of-two bucket. Larger inputs decode incrementally.
    internal const int DecoderBuffer = 16 * 1024;
    internal int InputBytes => Size >= ChunkResolver.StreamThreshold ? Size
        : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(Size, DecoderBuffer));

    internal bool CanIndex(long length) => Offset >= 0 && Size >= 0 && Size <= length
        && Offset <= length - Size && Hashes.IsDigest(Md5);
}
public sealed record Entry
{
    public string Name { get; init => field = value?.Replace('\\', '/') ?? ""; } = "";
    public long Size { get; init; }
    public string Md5 { get; init; } = "";
    public List<Chunk> Chunks { get; init; } = [];
    public Download Download { get; init; } = new();
    public string Category { get; init; } = "game";
}
public sealed record Manifest
{
    public string Version { get; init; } = "";
    public List<Entry> Entries { get; init; } = [];
    public List<string> ExcludedFiles { get; init; } = [];
    public List<string> ExcludedCategories { get; init; } = [];
    public List<string> FullOnlyCategories { get; init; } = [];
    public List<string> CachedManifests { get; init; } = [];
    public ChannelSdk? Sdk { get; init; }
    // Installed entries already contain the effective digests. Package URLs are only needed during update.
    internal Dictionary<string, ChannelSdk> Plugins { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal IEnumerable<ChannelSdk> Packages => Sdk == null ? Plugins.Values : Plugins.Values.Append(Sdk);
    [JsonIgnore]
    public IEnumerable<Entry> Files
    {
        get
        {
            // The launcher config is rewritten at commit. Its packaged digest is never a maintenance target.
            static bool IsConfig(Entry entry) => entry.Name.Equals("config.ini", StringComparison.OrdinalIgnoreCase);
            if (Sdk == null && ExcludedFiles.Count == 0 && ExcludedCategories.Count == 0)
                return Entries.Exists(IsConfig) ? Entries.Where(e => !IsConfig(e)) : Entries;
            var excluded = ExcludedFiles.Select(path => path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var categories = ExcludedCategories.ToHashSet(StringComparer.Ordinal);
            if (Sdk != null) excluded.UnionWith(Sdk.Files.Select(e => e.Name));
            var entries = Entries.Where(e => !excluded.Contains(e.Name) && !categories.Contains(e.Category));
            return (Sdk == null ? entries : entries.Concat(Sdk.Files)).Where(e => !IsConfig(e));
        }
    }
    [JsonIgnore] public IEnumerable<Entry> TrackedFiles => Entries.Concat(Sdk?.Files ?? []);

    internal void ValidateClient(ClientInfo client)
    {
        var files = Files;
        string dataPrefix = client.DataDirectory + "/";
        if (string.IsNullOrWhiteSpace(Version) ||
            !files.Any(e => e.Size > 0 && e.Name.Equals(client.Executable, StringComparison.OrdinalIgnoreCase)) ||
            !files.Any(e => e.Size > 0 && e.Name.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(client.Name + "清单缺少程序或游戏资源，已停止操作。");
    }

    internal static Manifest? ReadInstalled(Workspace workspace, string region)
    {
        using var input = Json.OpenExisting(workspace.Layout.Manifest(region));
        return input == null ? null : ReadInstalled(input, workspace.Game.Client(region));
    }
    internal static Manifest ReadInstalled(Stream input, ClientInfo client)
    {
        string error = client.Name + "已安装清单不完整或损坏，已停止操作。";
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(input, Json.Options); }
        catch (JsonException ex) { throw new InvalidDataException(error, ex); }
        if (manifest?.Entries == null || manifest.ExcludedFiles == null || manifest.ExcludedFiles.Any(path => path == null)
            || manifest.ExcludedCategories == null || manifest.CachedManifests == null
            || client.NeedsChannelSdk && manifest.Sdk == null
            || manifest.Sdk is { } sdk && (sdk.Files is not { Count: > 1 } || !Hashes.IsDigest(sdk.Md5)))
            throw new InvalidDataException(error);

        void ValidateEntries(IEnumerable<Entry> entries)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in entries)
            {
                if (file == null || file.Size < 0 || !Hashes.IsDigest(file.Md5)
                    || file.Chunks == null || !names.Add(file.Name))
                    throw new InvalidDataException(error);
                _ = Paths.RelativeParts(file.Name);
            }
        }
        ValidateEntries(manifest.Entries);
        if (manifest.Sdk != null) ValidateEntries(manifest.Sdk.Files);
        manifest.ValidateClient(client);
        return manifest;
    }
}

public sealed record ChannelSdk
{
    internal const int MaxArchiveBytes = 256 * 1024 * 1024;
    internal bool HasValidArchiveInfo => Size is > 0 and <= MaxArchiveBytes && Hashes.IsDigest(Md5);
    public string Version { get; init; } = "";
    public string Url { get; init; } = "";
    public string Md5 { get; init; } = "";
    public long Size { get; init; }
    public string PkgVersionFileName { get; init; } = "sdk_pkg_version";
    public List<Entry> Files { get; init; } = [];
}
