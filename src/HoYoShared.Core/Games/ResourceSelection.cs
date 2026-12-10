using System.Text.Json;

namespace HoYoShared.Core;

internal static class ResourceSelection
{
    static string FilePath(string root, ClientInfo client, string relative) => Paths.Safe(root, relative.Replace("DATA/", client.DataDirectory + "/", StringComparison.Ordinal));
    static string Read(string path)
    {
        if (new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("本地资源选择记录超出大小限制。");
        return File.ReadAllText(path);
    }
    static IEnumerable<JsonElement> Records(string path)
    {
        string text = Read(path);
        if (text.TrimStart().StartsWith('['))
        {
            using var document = JsonDocument.Parse(text);
            foreach (var item in document.RootElement.EnumerateArray())
                yield return item;
        }
        else
            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                yield return document.RootElement;
            }
    }
    public static Manifest Apply(GameDefinition game, ClientInfo client, string root, Manifest manifest)
    {
        var categories = new HashSet<string>(StringComparer.Ordinal);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (game.ScenarioPath.Length > 0 && FilePath(root, client, game.ScenarioPath) is { } scenario && File.Exists(scenario))
        {
            using var document = JsonDocument.Parse(Read(scenario));
            if (document.RootElement.GetProperty("packageType").GetString() == "BASE")
                categories.UnionWith(manifest.FullOnlyCategories);
        }
        if (game.CategoryRecordPath.Length > 0 && FilePath(root, client, game.CategoryRecordPath) is { } record && File.Exists(record))
            foreach (var item in Records(record))
                if (item.TryGetProperty("is_delete", out var deleted) && deleted.ValueKind == JsonValueKind.True)
                    categories.Add(item.GetProperty("category").GetString() ?? throw new InvalidDataException("资源分类记录无效。"));
        foreach (string category in categories)
            if (manifest.Entries.Any(e => e.Category == category && !game.Normalize(e.Name).StartsWith("DATA/StreamingAssets/", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("本地资源选择不能排除程序或核心文件。");
        if (game.BlacklistPath.Length > 0 && FilePath(root, client, game.BlacklistPath) is { } blacklist && File.Exists(blacklist))
            foreach (var item in Records(blacklist))
            {
                string name = item.GetProperty("fileName").GetString() ?? throw new InvalidDataException("资源黑名单记录无效。");
                _ = Paths.Safe(root, name);
                if (!game.Normalize(name).StartsWith("DATA/StreamingAssets/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("资源黑名单不能排除程序或核心文件。");
                excluded.Add(name);
            }
        return manifest with { ExcludedFiles = excluded.ToList(), ExcludedCategories = categories.ToList() };
    }
}
