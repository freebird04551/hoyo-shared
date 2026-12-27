namespace HoYoShared.Core;

// Bounded read guards provide the exact cache keys, then remain held until checks finish.
internal sealed class VerificationScan(Hashes hashes, IoScheduler io, VerificationProgress progress, ResourceIndex? resources = null, IChangeJournal? journal = null)
{
    readonly Dictionary<string, IncrementalScan> clients = [];
    public bool TracksAll(int count) => clients.Count == count && clients.Values.All(x => x.HasBaseline);
    public void Relinked(ClientPath client, Entry entry, string id) =>
        clients.GetValueOrDefault(client.Directory)?.Verified(entry, id);
    // Rebuilds invalidate earlier evidence. Track only the final checks until sharing completes.
    public IncrementalScan? TrackPrepared(string root, IReadOnlyList<Entry>? entries, CancellationToken token)
    {
        clients.Remove(root);
        if (entries is not { Count: > 0 and <= IncrementalScan.Limit } || resources == null || journal == null) return null;
        var scan = new IncrementalScan(root, resources, journal);
        scan.Prepare(entries, null, token);
        return scan.Tracking ? clients[root] = scan : null;
    }
    public void SaveClients(CancellationToken token)
    {
        List<(string Key, object Value)> cursors = [];
        foreach (var scan in clients.Values) scan.Save(token, cursors);
        if (cursors.Count == 0) return;
        try { resources!.SaveSnapshots(token, CollectionsMarshal.AsSpan(cursors)); }
        catch (Exception error) when (ResourceIndex.SnapshotUnavailable(error)) { }
    }
    public Dictionary<string, IReadOnlyDictionary<string, ScanFile>?>? StableClients(CancellationToken token) =>
        clients.Count == 0 ? null : clients.ToDictionary(p => p.Key, p => p.Value.StableFiles(token));
    internal const int BatchSize = 64, LargeBatch = 2 * BatchSize, MaxBatch = 2 * LargeBatch;
    public async Task<bool[]> Run(string root, IReadOnlyList<Entry> entries, string label, bool full, bool stopOnMismatch, CancellationToken token, bool reuseFullReads = false)
    {
        var results = new bool[entries.Count];
        var incremental = resources == null ? null : new IncrementalScan(root, resources, journal ?? new ChangeJournal());
        var (skipped, bytes) = incremental?.Prepare(entries, full ? null : results, token) ?? default;
        bool fresh = full || incremental?.RequireFresh == true;
        if (OperationMetrics.Current is { } metrics) metrics.Skipped += skipped;
        progress.Start(label, entries, skipped, bytes);
        try
        {
            token.ThrowIfCancellationRequested();
            var tracking = incremental is { Tracking: true } ? incremental : null;
            var deferred = stopOnMismatch ? tracking : null;
            if (deferred != null) clients[root] = deferred;
            if (skipped == entries.Count)
            {
                if (deferred == null) incremental?.Save(token);
                return results;
            }
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = cancellation.Token;
            HashSet<string>? misses = null;
            Task<bool> Read(Hashes.VerifiedFile file, long size)
            {
                // Only a second name for this key can reuse a digest computed earlier in this batch.
                bool force = fresh || file.Key is not { } key || (misses ??= []).Add(key);
                return io.Run(file.Path, () => Task.Run(() => file.Check(force), ct), ct, size);
            }
            int remaining = entries.Count - skipped;
            bool prefetch = stopOnMismatch && io.CanPrefetch(root, remaining);
            int width = BatchSize;
            if (!stopOnMismatch && !full && remaining >= LargeBatch && io.CanPrefetch(root, remaining))
                width = !fresh && remaining >= MaxBatch ? MaxBatch : LargeBatch;
            var batch = new (int Index, Entry Entry, Hashes.VerifiedFile? File, bool? Cached, Exception? Error)[width];
            async Task Check(int i)
            {
                var (index, entry, file, cached, _) = batch[i];
                try
                {
                    results[index] = cached ?? (file != null && await Read(file, entry.Size));
                    progress.Complete(entry);
                }
                catch { cancellation.Cancel(); throw; }
            }
            int stopAt = width;
            void Open(int i)
            {
                if (prefetch && i >= Volatile.Read(ref stopAt)) return;
                ref var item = ref batch[i];
                try { item.File = hashes.OpenForVerification(Paths.ReadPath(root, item.Entry.Name), item.Entry, ct); }
                catch (Exception error) when (prefetch && Paths.IsFileError(error)) { item.Error = error; }
                // Earlier slots still run so a later failure cannot mask the first one.
                if (prefetch && item.File is not { SizeMatches: true })
                    lock (batch) Volatile.Write(ref stopAt, Math.Min(stopAt, i));
            }
            List<Task>? reads = null;
            int at = Array.IndexOf(results, false);
            while (at >= 0)
            {
                int count = 0;
                try
                {
                    while (at >= 0 && count < width)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = entries[at];
                        progress.Begin(entry);
                        batch[count++] = (at, entry, null, null, null);
                        if (stopOnMismatch && !prefetch)
                        {
                            Open(count - 1);
                            if (batch[count - 1].File is not { SizeMatches: true }) return results;
                        }
                        at = Array.IndexOf(results, false, at + 1);
                    }
                    if (!stopOnMismatch || prefetch) io.Inspect(root, count, ct, Open);
                    if (stopAt < count)
                    {
                        if (batch[stopAt].Error is { } error) ExceptionDispatchInfo.Throw(error);
                        return results;
                    }
                    // A full check can reuse only a read from another client in this same check.
                    hashes.PrepareKeys(batch, count, static x => x.File?.Key, static x => x.Entry.Md5);
                    if (fresh)
                        hashes.PrepareKeys(batch, count, static x => x.File?.SecondaryKey, static x => x.Entry.Md5);
                    if (!fresh || reuseFullReads)
                        io.Inspect(root, count, ct, i => batch[i].Cached = batch[i].File?.KnownMatch(freshOnly: fresh));
                    // Cache hits complete inline. Always drain outstanding or faulted readers before closing guards.
                    misses?.Clear();
                    reads?.Clear();
                    for (int i = 0; i < count; i++)
                        if (Check(i) is { IsCompletedSuccessfully: false } task)
                            (reads ??= []).Add(task);
                    if (reads?.Count > 0) await Task.WhenAll(reads);
                    ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < count; i++)
                        if (results[batch[i].Index]) tracking?.Verified(batch[i].Entry, batch[i].File!.Identity);
                        else if (stopOnMismatch) return results;
                }
                finally { for (int i = 0; i < count; i++) batch[i].File?.Dispose(); }
            }
            // A first update can replace thousands of names. Save their final IDs once after sharing.
            if ((deferred == null || skipped > 0) && !results.Contains(false)) incremental?.Save(token);
            return results;
        }
        finally { progress.End(); }
    }
}
