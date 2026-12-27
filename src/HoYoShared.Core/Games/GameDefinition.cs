namespace HoYoShared.Core;

public sealed record GameDefinition(string Id, string Name, string DirectoryName, IReadOnlyList<ClientInfo> Clients, bool HasAudioPackages = true, string AudioScanPath = "", string CategoryRecordPath = "", string ScenarioPath = "", string BlacklistPath = "", string[]? AdditionalSharedExtensions = null)
{
    public ClientInfo Client(string id) => Clients.SingleOrDefault(x => x.Id == id)
        ?? throw new ArgumentException($"{Name}不支持此渠道：{id}");

    public string Normalize(string path)
    {
        path = path.Replace('\\', '/');
        var key = ResourceKey(path);
        return key.Length == path.Length ? path : string.Concat("DATA", key);
    }

    // Valid manifest paths are relative. A leading slash distinguishes a game's data subtree.
    internal ReadOnlySpan<char> ResourceKey(string path)
    {
        int slash = path.IndexOf('/');
        if (slash <= 0) return path;
        var folder = path.AsSpan(0, slash);
        if (folder.Equals("DATA", StringComparison.OrdinalIgnoreCase)) return path.AsSpan(slash);
        for (int i = 0; i < Clients.Count; i++)
            if (folder.Equals(Clients[i].DataDirectory, StringComparison.OrdinalIgnoreCase)) return path.AsSpan(slash);
        return path;
    }

    internal bool IsAsset(string name, bool includeSdk = true)
    {
        var key = ResourceKey(name);
        return key.Length < name.Length && key.StartsWith("/StreamingAssets/", StringComparison.OrdinalIgnoreCase)
            && (includeSdk || !key.StartsWith("/StreamingAssets/MiHoYoSDKRes/", StringComparison.OrdinalIgnoreCase));
    }
    public bool CanShare(Entry file)
    {
        if (file.Category is "channel-sdk" or "launcher-plugin" || !IsAsset(file.Name, includeSdk: false)) return false;
        var suffix = Path.GetExtension(file.Name.AsSpan());
        if (suffix.Length > 16) return AdditionalSharedExtensions?.Contains(suffix.ToString().ToLowerInvariant()) == true;
        Span<char> extension = stackalloc char[suffix.Length];
        suffix.ToLowerInvariant(extension);
        if (extension is ".blk" or ".pck" or ".usm" or ".chroma" or ".unity3d" or ".bundle" or ".bank" or ".bnk" or ".wem" or ".wmv" or ".awb" or ".acb") return true;
        foreach (string extra in AdditionalSharedExtensions ?? [])
            if (extension.SequenceEqual(extra)) return true;
        return false;
    }

    internal static string? AudioName(string code) => code switch
    {
        "zh-cn" => "Chinese", "en-us" => "English(US)", "ja-jp" => "Japanese", "ko-kr" => "Korean", _ => null
    };

    public void WriteAudioRecord(string directory, ClientInfo client, IEnumerable<Entry> files, IEnumerable<string> languages)
    {
        if (!HasAudioPackages || AudioScanPath.Length == 0) return;
        string relative = client.DataDirectory + "/" + AudioScanPath;
        if (files.Any(x => x.Name.Equals(relative, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("游戏的语音文件结构已更新，请升级 HoYo Shared 后重试。");
        string path = Paths.Safe(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expected = Native.TryStamp(path, confirmPath: true);
        Native.WriteLines(path, languages.Select(code => AudioName(code) ?? throw new IOException("不支持的语音语言。")), null, expected);
    }
}
