using System.Text.Json;

namespace HoYoShared.Core;

internal static class ResourceSelection
{
    static IEnumerable<JsonElement> Records(string? text)
    {
        if (text is null) yield break;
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
        string? Read(string relative)
        {
            if (relative.Length == 0) return null;
            string path = Paths.Safe(root, relative.Replace("DATA/", client.DataDirectory + "/", StringComparison.Ordinal));
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            if (file.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("本地资源选择记录超出大小限制。");
            return File.ReadAllText(path);
        }
        bool IsAsset(string name) => game.Normalize(name).StartsWith("DATA/StreamingAssets/", StringComparison.OrdinalIgnoreCase);

        var categories = new HashSet<string>(StringComparer.Ordinal);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Read(game.ScenarioPath) is { } scenario)
        {
            using var document = JsonDocument.Parse(scenario);
            if (document.RootElement.GetProperty("packageType").GetString() == "BASE")
                categories.UnionWith(manifest.FullOnlyCategories);
        }
        foreach (var item in Records(Read(game.CategoryRecordPath)))
            if (item.TryGetProperty("is_delete", out var deleted) && deleted.ValueKind == JsonValueKind.True)
                categories.Add(item.GetProperty("category").GetString() ?? throw new InvalidDataException("资源分类记录无效。"));
        if (categories.Count > 0 && manifest.Entries.Any(e => categories.Contains(e.Category) && !IsAsset(e.Name)))
            throw new InvalidDataException("本地资源选择不能排除程序或核心文件。");
        foreach (var item in Records(Read(game.BlacklistPath)))
        {
            string name = item.GetProperty("fileName").GetString() ?? throw new InvalidDataException("资源黑名单记录无效。");
            _ = Paths.Safe(root, name);
            if (!IsAsset(name))
                throw new InvalidDataException("资源黑名单不能排除程序或核心文件。");
            excluded.Add(name);
        }
        return manifest with { ExcludedFiles = excluded.ToList(), ExcludedCategories = categories.ToList() };
    }
}
