namespace HoYoShared.Core;

// Opt-in, scoped to one execution context. Never use these observations for scheduling.
internal sealed class OperationMetrics : IDisposable
{
    static readonly AsyncLocal<OperationMetrics?> active = new();
    public static OperationMetrics? Current => active.Value;
    readonly OperationMetrics? previous = Current;
    OperationMetrics() { }
    public static OperationMetrics Start() => active.Value = new();
    public void Dispose()
    {
        if (Current == this) active.Value = previous;
    }

    public readonly Dictionary<string, double> Stages = [];
    readonly Stopwatch timer = Stopwatch.StartNew();
    string stage = "setup";
    public long? PlannedBytes;
    public long HashBytes, AliasBytes, ProvenGroups, Skipped, Lookups, RebuildBytes, PeakPayload, PeakTasks, PeakQueue;
    public long NativeOpens, MetadataQueries, DirectoryScans, SqlReads, IndexedKeys, ProviderKeys, ProviderScans;
    public void Opened() => Interlocked.Increment(ref NativeOpens);
    public void Hashed(int bytes) => Interlocked.Add(ref HashBytes, bytes);
    public void Metadata() => Interlocked.Increment(ref MetadataQueries);
    public void Scan() => Interlocked.Increment(ref DirectoryScans);
    public void Query() => Interlocked.Increment(ref SqlReads);
    public void Providers(int count) { ProviderKeys += count; ProviderScans++; }
    public long FlushCount, FlushTicks, CheckpointWaitTicks, DurableJsonBytes, SqlCommits, CommitTicks, JournalFlushTicks;
    public double TransactionFlushMs;
    public static void Commit(System.Data.Common.DbTransaction transaction)
    {
        var metrics = Current;
        long start = metrics == null ? 0 : Stopwatch.GetTimestamp();
        transaction.Commit();
        if (metrics == null) return;
        Interlocked.Add(ref metrics.CommitTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref metrics.SqlCommits);
    }
    public static void Flush(FileStream file, bool journal = false)
    {
        var metrics = Current;
        long start = metrics == null ? 0 : Stopwatch.GetTimestamp();
        file.Flush(true);
        if (metrics == null) return;
        long elapsed = Stopwatch.GetTimestamp() - start;
        Interlocked.Increment(ref metrics.FlushCount);
        Interlocked.Add(ref metrics.FlushTicks, elapsed);
        if (journal) Interlocked.Add(ref metrics.JournalFlushTicks, elapsed);
        if (metrics.stage == "transaction") metrics.TransactionFlushMs += elapsed * 1000d / Stopwatch.Frequency;
    }
    int tasks;
    public void Next(string name)
    {
        Stages[stage] = Stages.GetValueOrDefault(stage) + timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        stage = name;
    }
    public void StartTask() => Peak(ref PeakTasks, Interlocked.Increment(ref tasks));
    public void EndTask() => Interlocked.Decrement(ref tasks);
    public void Payload(long bytes) => Peak(ref PeakPayload, bytes);
    public void Queue(int length) => Peak(ref PeakQueue, length);
    static void Peak(ref long peak, long value)
    {
        long old;
        while (value > (old = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, value, old) != old) { }
    }
}
