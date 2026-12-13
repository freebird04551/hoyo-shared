namespace HoYoShared.Core;

// Bounded read guards provide the exact cache keys, then remain held until checks finish.
internal sealed class VerificationScan(Hashes hashes, IoScheduler io, VerificationProgress progress, ResourceIndex? resources = null, IChangeJournal? journal = null)
{
    internal const int BatchSize = 64;
    public async Task<bool[]> Run(string root, IReadOnlyList<Entry> entries, string label, bool full, bool stopOnMismatch, CancellationToken token)
    {
        var results = new bool[entries.Count];
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var incremental = resources == null ? null : new IncrementalScan(root, resources, journal ?? new ChangeJournal());
        var skipped = incremental?.Prepare(entries, full, cancellation.Token) ?? [];
        if (OperationMetrics.Active.Value is { } metrics) metrics.Skipped += skipped.Count;
        progress.Start(label, entries);
        try
        {
            for (int start = 0; start < entries.Count; start += BatchSize)
            {
                var opened = new List<(int Index, Entry Entry, string Path, Hashes.VerifiedFile? File)>();
                try
                {
                    for (int at = start; at < Math.Min(entries.Count, start + BatchSize); at++)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        var entry = entries[at];
                        progress.Begin(entry);
                        if (skipped.Contains(entry.Name)) { results[at] = true; progress.Complete(entry); continue; }
                        string path = Paths.Safe(root, entry.Name);
                        opened.Add((at, entry, path, hashes.OpenForVerification(path, entry, cancellation.Token)));
                        if (stopOnMismatch && opened[^1].File is not { SizeMatches: true }) return results;
                    }
                    if (opened.Count == 0) continue;
                    bool fresh = full || incremental?.RequireFresh == true;
                    if (!fresh) hashes.PrepareKeys(opened.Select(x => x.File?.Key).OfType<string>());
                    var tasks = opened.Select(async item =>
                    {
                        try
                        {
                            bool? cached = fresh ? null : item.File?.KnownMatch();
                            bool ok = cached ?? (item.File != null && await io.Run(item.Path,
                                () => Task.Run(() => item.File.Check(fresh), cancellation.Token), cancellation.Token, item.Entry.Size));
                            results[item.Index] = ok;
                            if (ok) lock (results) incremental?.Verified(item.Entry, item.File!.Identity);
                            progress.Complete(item.Entry);
                        }
                        catch { cancellation.Cancel(); throw; }
                    }).ToArray();
                    // WhenAll drains every reader even when an individual task fails.
                    await Task.WhenAll(tasks);
                    if (stopOnMismatch && opened.Any(item => !results[item.Index])) break;
                }
                finally { foreach (var item in opened) item.File?.Dispose(); }
            }
            if (results.All(ok => ok)) incremental?.Save(entries);
            return results;
        }
        finally { progress.End(); }
    }
}
