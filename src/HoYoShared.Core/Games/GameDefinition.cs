namespace HoYoShared.Core;

public sealed record GameDefinition(string Id, string Name, string DirectoryName, IReadOnlyList<ClientInfo> Clients, bool HasAudioPackages = true, string AudioScanPath = "", string CategoryRecordPath = "", string ScenarioPath = "", string BlacklistPath = "", string[]? AdditionalSharedExtensions = null)
{
    public ClientInfo Client(string id) => Clients.SingleOrDefault(x => x.Id == id)
        ?? throw new ArgumentException($"{Name}不支持此渠道：{id}");

    public string Normalize(string path)
    {
        path = path.Replace('\\', '/');
        for (int i = 0; i < Clients.Count; i++)
        {
            string directory = Clients[i].DataDirectory;
            if (path.Length > directory.Length && path[directory.Length] == '/' && path.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                return string.Concat("DATA", path.AsSpan(directory.Length));
        }
        return path;
    }

    public bool CanShare(Entry file)
    {
        if (file.Category is "channel-sdk" or "launcher-plugin")
            return false;
        string path = Normalize(file.Name);
        if (!path.StartsWith("DATA/StreamingAssets/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("DATA/StreamingAssets/MiHoYoSDKRes/", StringComparison.OrdinalIgnoreCase))
            return false;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".blk" or ".pck" or ".usm" or ".chroma" or ".unity3d" or ".bundle" or ".bank" or ".bnk" or ".wem" or ".wmv" or ".awb" or ".acb"
            || AdditionalSharedExtensions?.Contains(extension) == true;
    }

    public string? WriteAudioRecord(string stage, ClientInfo client, IEnumerable<Entry> files, string[] languages)
    {
        if (!HasAudioPackages || AudioScanPath.Length == 0)
            return null;
        string relative = client.DataDirectory + "/" + AudioScanPath;
        if (files.Any(x => x.Name.Equals(relative, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("游戏的语音文件结构已更新，请升级 HoYo Shared 后重试。");
        string path = Paths.Safe(stage, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Native.WriteLines(path, languages.Select(language => language switch
        {
            "zh-cn" => "Chinese", "en-us" => "English(US)", "ja-jp" => "Japanese", "ko-kr" => "Korean",
            _ => throw new IOException("不支持的语音语言。")
        }));
        return relative;
    }
}
