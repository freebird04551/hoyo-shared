using System.Text.Json;

namespace HoYoShared.Core;

internal static class SophonCategories
{
    public static (HashSet<string> Wanted, List<string> FullOnly) Select(JsonElement branch, string[] languages, bool hasAudio)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        List<string> fullOnly = [];
        bool hasResources = false;
        var foundLanguages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var category in branch.GetProperty("categories").EnumerateArray())
        {
            bool full = false, basic = false;
            foreach (var scenario in category.GetProperty("scenarios").EnumerateArray())
            {
                full |= scenario.ValueEquals("CATEGORY_SCENARIO_FULL"u8);
                basic |= scenario.ValueEquals("CATEGORY_SCENARIO_BASE"u8);
                if (full && basic) break;
            }
            if (!full && basic) continue;
            string field = category.GetProperty("matching_field").GetString()!;
            if (!basic) fullOnly.Add(field);
            if (!full) continue;
            if (string.IsNullOrEmpty(field) || field.Length > 128 || field.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '-' and not '_'))
                throw new InvalidDataException("官方资源分类无效。");
            var type = category.GetProperty("type");
            if (type.ValueEquals("CATEGORY_TYPE_RESOURCE"u8))
                hasResources = true;
            else if (hasAudio && type.ValueEquals("CATEGORY_TYPE_AUDIO"u8) &&
                     Array.Find(languages, code => field == code || field.StartsWith(code + "-", StringComparison.Ordinal)) is { } language)
                foundLanguages.Add(language);
            else continue;
            wanted.Add(field);
        }
        if (!hasResources || wanted.Count > 2048 || (hasAudio && !foundLanguages.SetEquals(languages)))
            throw new InvalidDataException("官方资源或语音分类缺失。");
        return (wanted, fullOnly);
    }
}
