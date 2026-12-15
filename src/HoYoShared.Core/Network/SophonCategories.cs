using System.Text.Json;

namespace HoYoShared.Core;

internal static class SophonCategories
{
    public static HashSet<string> Select(JsonElement branch, string[] languages, bool hasAudio)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        bool hasResources = false;
        var foundLanguages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var category in branch.GetProperty("categories").EnumerateArray())
        {
            if (!category.GetProperty("scenarios").EnumerateArray().Any(x => x.GetString() == "CATEGORY_SCENARIO_FULL"))
                continue;
            string field = category.GetProperty("matching_field").GetString() ?? "";
            if (field.Length == 0 || field.Length > 128 || field.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '-' and not '_'))
                throw new InvalidDataException("官方资源分类无效。");
            string type = category.GetProperty("type").GetString() ?? "";
            if (type == "CATEGORY_TYPE_RESOURCE")
            {
                hasResources = true;
                wanted.Add(field);
            }
            else if (type == "CATEGORY_TYPE_AUDIO" && hasAudio)
                foreach (string language in languages)
                    if (field == language || field.StartsWith(language + "-", StringComparison.Ordinal))
                    {
                        wanted.Add(field);
                        foundLanguages.Add(language);
                    }
        }
        if (!hasResources || wanted.Count > 2048 || (hasAudio && !foundLanguages.SetEquals(languages)))
            throw new InvalidDataException("官方资源或语音分类缺失。");
        return wanted;
    }
}
