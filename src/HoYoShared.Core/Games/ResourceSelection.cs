namespace HoYoShared.Core;

internal static class ResourceSelection
{
    public static Manifest Apply(GameDefinition game, ClientInfo client, string root, Manifest manifest, CancellationToken token = default)
    {
        StreamReader? Open(string relative)
        {
            token.ThrowIfCancellationRequested();
            if (relative.Length == 0) return null;
            string path = Paths.Safe(root, relative.Replace("DATA/", client.DataDirectory + "/", StringComparison.Ordinal));
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            if (file.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("本地资源选择记录超出大小限制。");
            return file.OpenText();
        }
        IEnumerable<JsonElement> Records(string relative)
        {
            using var reader = Open(relative);
            if (reader == null) yield break;
            int next;
            while ((next = reader.Peek()) >= 0 && char.IsWhiteSpace((char)next))
            {
                token.ThrowIfCancellationRequested();
                reader.Read();
            }
            if (next == '[')
            {
                foreach (var item in JsonElement.Parse(reader.ReadToEnd()).EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    yield return item;
                }
                yield break;
            }
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(line)) yield return JsonElement.Parse(line.Trim());
            }
        }
        HashSet<string> categories = [];
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var scenario = Open(game.ScenarioPath))
            if (scenario != null && JsonElement.Parse(scenario.ReadToEnd()).GetProperty("packageType").GetString() == "BASE")
                categories.UnionWith(manifest.FullOnlyCategories);
        foreach (var item in Records(game.CategoryRecordPath))
            if (item.TryGetProperty("is_delete", out var deleted) && deleted.ValueKind == JsonValueKind.True)
                categories.Add(item.GetProperty("category").GetString() ?? throw new InvalidDataException("资源分类记录无效。"));
        if (categories.Count > 0 && manifest.Entries.Any(e => categories.Contains(e.Category) && !game.IsAsset(e.Name)))
            throw new InvalidDataException("本地资源选择不能排除程序或核心文件。");
        foreach (var item in Records(game.BlacklistPath))
        {
            string name = item.GetProperty("fileName").GetString() ?? throw new InvalidDataException("资源黑名单记录无效。");
            _ = Paths.Safe(root, name);
            if (!game.IsAsset(name.Replace('\\', '/')))
                throw new InvalidDataException("资源黑名单不能排除程序或核心文件。");
            excluded.Add(name);
        }
        return manifest with { ExcludedFiles = excluded.ToList(), ExcludedCategories = categories.ToList() };
    }
}
