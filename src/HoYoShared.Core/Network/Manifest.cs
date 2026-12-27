namespace HoYoShared.Core;

public sealed record Download
{
    public string UrlPrefix { get; init; } = "";
    public string UrlSuffix { get; init; } = "";
    public int Compression { get; init; }
    public int Encryption { get; init; }
    internal string Url(string id) => UrlPrefix.TrimEnd('/') + "/" + id + UrlSuffix;
    internal bool Supported => Encryption == 0 && Compression is 0 or 1;
}
public sealed record Chunk
{
    internal const int MaxSize = 64 * 1024 * 1024, MaxCompressedSize = 80 * 1024 * 1024;
    [JsonPropertyName("1")] public string Id { get; init; } = "";
    [JsonPropertyName("2")] public string Md5 { get; init; } = "";
    [JsonPropertyName("3")] public long Offset { get; init; }
    [JsonPropertyName("4")] public long CompressedSize { get; init; }
    [JsonPropertyName("5")] public int Size { get; init; }
    [JsonPropertyName("7")] public string CompressedMd5 { get; init; } = "";

    internal ChunkKey Key => (Md5, Size);
    internal long TransferSize => CompressedSize > 0 ? CompressedSize : Size;
    internal byte[] Verify(byte[] data, string error) =>
        data.Length == Size && Hashes.Digest(data) == Md5 ? data : throw new InvalidDataException(error);

    // Small compressed reads may rent a power-of-two bucket. Larger inputs decode incrementally.
    internal const int DecoderBuffer = 16 * 1024;
    internal int InputBytes => Size >= ChunkResolver.StreamThreshold ? Size
        : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(Size, DecoderBuffer));

    internal bool CanIndex(long length) => Offset >= 0 && Size >= 0 && Size <= length
        && Offset <= length - Size && Hashes.IsDigest(Md5);
}
public sealed record Entry
{
    internal AssetKey Key => (Md5, Size);
    internal long Growth(Native.FileInfo existing) => Math.Max(0, Size - existing.Allocation);
    public string Name { get; init => field = value?.Replace('\\', '/') ?? ""; } = "";
    public long Size { get; init; }
    public string Md5 { get; init; } = "";
    public List<Chunk> Chunks { get; init; } = [];
    static readonly Download EmptyDownload = new();
    public Download Download { get; init; } = EmptyDownload;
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
    bool Unfiltered => Sdk == null && ExcludedFiles.Count == 0 && ExcludedCategories.Count == 0;
    [JsonIgnore]
    public IEnumerable<Entry> Files => SelectFiles(default);
    internal IEnumerable<Entry> SelectFiles(CancellationToken token)
    {
        // The launcher config is rewritten at commit. Its packaged digest is never a maintenance target.
        bool IsConfig(Entry entry)
        {
            token.ThrowIfCancellationRequested();
            return entry.Name.Equals("config.ini", StringComparison.OrdinalIgnoreCase);
        }
        if (Unfiltered) return Entries.Exists(IsConfig) ? Entries.Where(e => !IsConfig(e)) : Entries;
        var excluded = new HashSet<string>(ExcludedFiles.Count + (Sdk?.Files.Count ?? 0), StringComparer.OrdinalIgnoreCase);
        foreach (var path in ExcludedFiles) excluded.Add(path.Replace('\\', '/'));
        if (Sdk != null) foreach (var file in Sdk.Files) excluded.Add(file.Name);
        var categories = ExcludedCategories.Count == 0 ? null : ExcludedCategories.ToHashSet();
        var entries = Entries.Where(e => !IsConfig(e) && !excluded.Contains(e.Name) && categories?.Contains(e.Category) != true);
        return Sdk == null ? entries : entries.Concat(Sdk.Files.Where(e => !IsConfig(e)));
    }

    static readonly HashSet<string> PersonalFolders = new(StringComparer.OrdinalIgnoreCase)
        { "ScreenShot", "Screenshots", "UserData", "Saves", "SaveData", "Saved Games", "截图", "存档" };

    internal void ValidateClient(ClientInfo client, IReadOnlyList<Entry> selected, CancellationToken token, bool uniqueNames = false)
    {
        HashSet<string>? paths = uniqueNames ? null : new(selected.Count, StringComparer.OrdinalIgnoreCase);
        string dataPrefix = client.DataDirectory + "/";
        bool hasExecutable = false, hasData = false;
        foreach (var file in selected)
        {
            token.ThrowIfCancellationRequested();
            Paths.ValidateRelative(file.Name, PersonalFolders);
            if (paths?.Add(file.Name) == false)
                throw new InvalidDataException("资源清单包含个人目录或重复路径，已停止操作：" + file.Name);
            if (file.Size <= 0) continue;
            hasExecutable = hasExecutable || file.Name.Equals(client.Executable, StringComparison.OrdinalIgnoreCase);
            hasData = hasData || file.Name.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase);
        }
        if (string.IsNullOrWhiteSpace(Version) || !hasExecutable || !hasData)
            throw new InvalidDataException(client.Name + "清单缺少程序或游戏资源，已停止操作。");
    }

    internal sealed record Installed(Manifest Data, IReadOnlyList<Entry> Files);

    internal static Installed? ReadInstalled(Workspace workspace, string region, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var input = Json.OpenExisting(workspace.Layout.Manifest(region));
        if (input == null) return null;
        var client = workspace.Game.Client(region);
        string error = client.Name + "已安装清单不完整或损坏，已停止操作。";
        Manifest? manifest;
        using var reader = token.CanBeCanceled ? new JsonInput(input.Read, token) : null;
        try { manifest = JsonSerializer.Deserialize<Manifest>((Stream?)reader ?? input, Json.Options); }
        catch (JsonException ex) { throw new InvalidDataException(error, ex); }
        if (manifest?.Entries == null || manifest.ExcludedFiles == null || manifest.ExcludedFiles.Any(path => path == null)
            || manifest.ExcludedCategories == null || manifest.CachedManifests == null
            || client.NeedsChannelSdk && manifest.Sdk == null
            || manifest.Sdk is { } sdk && (sdk.Files is not { Count: > 1 } || !Hashes.IsDigest(sdk.Md5)))
            throw new InvalidDataException(error);

        // Both lists must have unique names. SelectFiles excludes game entries replaced by the SDK.
        var names = new HashSet<string>(manifest.Entries.Count, StringComparer.OrdinalIgnoreCase);
        void ValidateEntries(List<Entry> entries, bool selected)
        {
            if (names.Count > 0) names.Clear();
            foreach (var file in entries)
            {
                token.ThrowIfCancellationRequested();
                if (file == null || file.Size < 0 || !Hashes.IsDigest(file.Md5)
                    || file.Chunks == null || !names.Add(file.Name))
                    throw new InvalidDataException(error);
                if (!selected) Paths.ValidateRelative(file.Name);
            }
        }
        ValidateEntries(manifest.Entries, manifest.Unfiltered);
        if (manifest.Sdk != null) ValidateEntries(manifest.Sdk.Files, true);
        var selected = manifest.SelectFiles(token);
        var files = selected as IReadOnlyList<Entry> ?? selected.ToArray();
        manifest.ValidateClient(client, files, token, uniqueNames: true);
        return new(manifest, files);
    }
}

public sealed record ChannelSdk
{
    internal const int MaxArchiveBytes = 256 * 1024 * 1024;
    internal bool SamePlugin(ChannelSdk other)
    {
        if (Md5 != other.Md5 || Size != other.Size || Version != other.Version || Files.Count != other.Files.Count) return false;
        var files = Files.ToDictionary(f => f.Name, f => f.Key, StringComparer.OrdinalIgnoreCase);
        return other.Files.All(f => files.Remove(f.Name, out var key) && key == f.Key);
    }
    internal bool HasValidArchiveInfo => Size is > 0 and <= MaxArchiveBytes && Hashes.IsDigest(Md5);
    public string Version { get; init; } = "";
    public string Url { get; init; } = "";
    public string Md5 { get; init; } = "";
    public long Size { get; init; }
    public string PkgVersionFileName { get; init; } = "sdk_pkg_version";
    public List<Entry> Files { get; init; } = [];
}
