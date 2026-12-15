namespace HoYoShared.Core;

internal sealed record PatchReference(string Client, string Name);
internal sealed record PatchRange(long Offset, long Size);
internal sealed record PatchPlan(Entry Previous, Entry Latest, PatchReference[] References, string Identity,
    string Fingerprint, string? SourceKey, uint Links, Chunk[] Changes, PatchRange[] Ranges)
{
    public long UndoBytes => Ranges.Sum(range => range.Size);
}

internal static class PatchPlanner
{
    public static IReadOnlyList<PatchPlan> Create(Workspace settings,
        ManifestCatalog catalog, Hashes hashes, Transaction transaction, CancellationToken token)
    {
        var layout = settings.Layout;
        var previous = settings.Clients.ToDictionary(client => client.Id, client =>
            catalog.Installed(client.Id)?.Files.ToDictionary(entry => settings.Game.Normalize(entry.Name), StringComparer.OrdinalIgnoreCase));
        var plans = new List<PatchPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var targets = catalog.Shareable().ToLookup(item => settings.Game.Normalize(item.Entry.Name), StringComparer.OrdinalIgnoreCase);
        var references = targets.SelectMany(group => group).CountBy(item => item.Entry.Md5).ToDictionary();
        foreach (var group in targets)
        {
            token.ThrowIfCancellationRequested();
            var files = group.OrderBy(item => item.Client == "cn" ? 0 : 1).ToArray();
            if (files.Length < 2 || files.Select(item => item.Client).Distinct().Count() != files.Length)
                continue;
            var latest = files[0].Entry;
            var old = previous[files[0].Client]?.GetValueOrDefault(group.Key);
            // In-place writes must exclusively own both pool names for the whole transaction.
            if (old == null || references.ContainsKey(old.Md5) || references[latest.Md5] != files.Length || latest.Size != old.Size || latest.Size <= 0
                || files.Any(item => item.Entry.Md5 != latest.Md5 || item.Entry.Size != latest.Size
                    || previous[item.Client]?.GetValueOrDefault(group.Key) is not { } prior || prior.Md5 != old.Md5 || prior.Size != old.Size))
                continue;
            ManifestParser.Validate(old);
            ManifestParser.Validate(latest);
            var before = old.Chunks.OrderBy(chunk => chunk.Offset).ToArray();
            var after = latest.Chunks.OrderBy(chunk => chunk.Offset).ToArray();
            if (before.Length != after.Length || before.Any(chunk => chunk.Size <= 0)
                || before.Where((chunk, i) => chunk.Offset != after[i].Offset || chunk.Size != after[i].Size).Any())
                continue;
            var ranges = new List<PatchRange>();
            var changes = after.Where((chunk, i) => chunk.Size > 0 && chunk.Md5 != before[i].Md5).ToArray();
            foreach (var chunk in changes)
            {
                if (ranges.Count > 0 && ranges[^1].Offset + ranges[^1].Size == chunk.Offset)
                    ranges[^1] = ranges[^1] with { Size = ranges[^1].Size + chunk.Size };
                else
                    ranges.Add(new(chunk.Offset, chunk.Size));
            }
            long undo = ranges.Sum(range => range.Size);
            if (undo == 0 || undo >= latest.Size - undo || Path.Exists(layout.ObjectPath(latest.Md5)))
                continue;
            string path = layout.ObjectPath(old.Md5);
            var info = Native.TryStat(path);
            int staged = files.Count(item => Json.Read<StageMarker>(Paths.Safe(layout.Stage(item.Client), WorkspaceLayout.StageMarker))
                is { Tool: WorkspaceLayout.MarkerTool } marker && marker.GameId == settings.GameId && marker.Transaction == transaction.Id && marker.Region == item.Client
                && Native.TryStat(Paths.Safe(layout.Stage(item.Client), item.Entry.Name))?.Id == info?.Id);
            if (info == null || info.Length != old.Size || info.Links != files.Length + staged + 1
                || (File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.Compressed | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0
                || files.Any(item => Native.TryStat(Paths.Safe(settings.ClientDirectory(item.Client), item.Entry.Name))?.Id != info.Id)
                || !seen.Add(info.Id))
                continue;
            using var verified = hashes.OpenForVerification(path, old, token);
            bool? known = verified?.KnownMatch();
            if (verified == null || known == false || verified.Identity != info.Id || Native.Stat(path).Fingerprint != info.Fingerprint)
                continue;
            plans.Add(new(old, latest, files.Select(item => new PatchReference(item.Client, item.Entry.Name)).ToArray(), info.Id, info.Fingerprint,
                known == true && verified.Key?.StartsWith("usn:", StringComparison.Ordinal) == true ? verified.Key : null, info.Links, changes, ranges.ToArray()));
        }
        return plans;
    }
}
