namespace HoYoShared.Core;

internal sealed record LocalReadPlan(string Path, long Offset, int Size)
{
    internal const int MaxBytes = 1024 * 1024;
    public static Dictionary<Chunk, LocalReadPlan> Create(Entry entry, IReadOnlyDictionary<(string, int), List<LocalChunk>> index, int maximum = MaxBytes)
    {
        var result = new Dictionary<Chunk, LocalReadPlan>();
        var ordered = entry.Chunks.OrderBy(x => x.Offset).ToArray();
        for (int first = 0; first < ordered.Length;)
        {
            var chunk = ordered[first];
            if (chunk.Size <= 0 || chunk.Size > maximum || !index.TryGetValue((chunk.Md5, chunk.Size), out var locations) || locations.Count == 0)
            { first++; continue; }
            var location = locations[0];
            int bytes = chunk.Size, end = first + 1;
            while (end < ordered.Length)
            {
                var next = ordered[end];
                if (next.Size <= 0 || next.Size > maximum - bytes || !index.TryGetValue((next.Md5, next.Size), out var candidates) || candidates.Count == 0
                    || !string.Equals(candidates[0].Path, location.Path, StringComparison.OrdinalIgnoreCase) || candidates[0].Offset != location.Offset + bytes) break;
                bytes += next.Size;
                end++;
            }
            if (end - first > 1)
            {
                var plan = new LocalReadPlan(location.Path, location.Offset, bytes);
                for (int i = first; i < end; i++) result[ordered[i]] = plan;
            }
            first = end;
        }
        return result;
    }
}
