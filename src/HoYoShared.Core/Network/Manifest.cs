using System.Text.Json.Serialization;

namespace HoYoShared.Core;

public sealed record Download
{
    public string UrlPrefix { get; init; } = "";
    public string UrlSuffix { get; init; } = "";
    public int Compression { get; init; }
    public int Encryption { get; init; }
}
public sealed record Chunk
{
    [JsonPropertyName("1")] public string Id { get; init; } = "";
    [JsonPropertyName("2")] public string Md5 { get; init; } = "";
    [JsonPropertyName("3")]
    public long Offset { get; init; }
    [JsonPropertyName("4")]
    public long CompressedSize { get; init; }
    [JsonPropertyName("5")]
    public int Size { get; init; }
    [JsonPropertyName("7")] public string CompressedMd5 { get; init; } = "";
}
public sealed record Entry
{
    public string Name { get; init; } = "";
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
    [JsonIgnore]
    public IEnumerable<Entry> Files
    {
        get
        {
            var excluded = ExcludedFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var categories = ExcludedCategories.ToHashSet(StringComparer.Ordinal);
            var entries = Entries.Where(e => !excluded.Contains(e.Name) && !categories.Contains(e.Category));
            if (Sdk is null)
                return entries;
            var overrides = Sdk.Files.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return entries.Where(e => !overrides.Contains(e.Name)).Concat(Sdk.Files);
        }
    }
    [JsonIgnore] public IEnumerable<Entry> TrackedFiles => Entries.Concat(Sdk?.Files ?? []);
}

public sealed record ChannelSdk
{
    internal const int MaxArchiveBytes = 256 * 1024 * 1024;
    public string Version { get; init; } = "";
    public string Url { get; init; } = "";
    public string Md5 { get; init; } = "";
    public long Size { get; init; }
    public string PkgVersionFileName { get; init; } = "sdk_pkg_version";
    public List<Entry> Files { get; init; } = [];
}
