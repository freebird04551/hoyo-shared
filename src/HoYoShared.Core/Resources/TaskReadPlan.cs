namespace HoYoShared.Core;

internal sealed record LocalReadPlan(string Path, long Offset, int Size)
{
    internal const int MaxBytes = 1024 * 1024;
}

// Windows are planned across target files, in source order, without reading payloads.
internal static class TaskReadPlan
{
    public static Dictionary<(string, int), LocalReadPlan> Create(IEnumerable<Entry> targets, IReadOnlyDictionary<(string, int), List<LocalChunk>> index, int maximum)
    {
        return Create(targets.SelectMany(x => x.Chunks).Select(x => (x.Md5, x.Size)).ToHashSet(), index, maximum);
    }
    public static Dictionary<(string, int), LocalReadPlan> Create(IReadOnlySet<(string Md5, int Size)> wanted, IReadOnlyDictionary<(string, int), List<LocalChunk>> index, int maximum)
    {
        var locations = wanted.Where(key => key.Size > 0 && key.Size <= maximum && index.TryGetValue(key, out var values) && values.Count > 0)
            .Select(key => (Key: key, Source: index[key][0])).GroupBy(x => x.Source.Path, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<(string, int), LocalReadPlan>();
        foreach (var source in locations)
        {
            var ordered = source.OrderBy(x => x.Source.Offset).ToArray();
            for (int first = 0; first < ordered.Length;)
            {
                int end = first + 1;
                long offset = ordered[first].Source.Offset, length = ordered[first].Key.Size;
                while (end < ordered.Length && ordered[end].Source.Offset == offset + length && length + ordered[end].Key.Size <= maximum)
                { length += ordered[end].Key.Size; end++; }
                if (end - first > 1)
                {
                    var plan = new LocalReadPlan(source.Key, offset, (int)length);
                    for (int i = first; i < end; i++)
                        result[ordered[i].Key] = plan;
                }
                first = end;
            }
        }
        return result;
    }
    public static IEnumerable<Entry> Order(IEnumerable<Entry> entries, IReadOnlyDictionary<(string, int), List<LocalChunk>> index)
    {
        if (index.Count == 0) return entries;

        LocalChunk? FirstSource(Entry entry)
        {
            foreach (var chunk in entry.Chunks)
                if (index.TryGetValue((chunk.Md5, chunk.Size), out var sources) && sources.Count > 0)
                    return sources[0];
            return null;
        }

        // LINQ ordering is stable for equal sources, including entries without a local match.
        return entries.Select(entry => (Entry: entry, Source: FirstSource(entry)))
            .OrderBy(item => item.Source == null)
            .ThenBy(item => item.Source?.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source?.Offset)
            .Select(item => item.Entry);
    }
}
