using System.Diagnostics;

namespace HoYoShared.Core;

// Opt-in, scoped to one execution context. Never use these observations for scheduling.
internal sealed class OperationMetrics
{
    internal static readonly AsyncLocal<OperationMetrics?> Active = new();
    public readonly Dictionary<string, double> Stages = [];
    readonly Stopwatch timer = Stopwatch.StartNew();
    string stage = "setup";
    public long HashBytes, Skipped, Lookups, RebuildBytes, UndoBytes, PeakPayload, PeakTasks, PeakQueue;
    public long NativeOpens, MetadataQueries, DirectoryScans, RuntimeScans, SqlReads;
    public void Opened() => Interlocked.Increment(ref NativeOpens);
    public void Hashed(int bytes) => Interlocked.Add(ref HashBytes, bytes);
    public void Metadata(int count = 1) => Interlocked.Add(ref MetadataQueries, count);
    public void Scan() => Interlocked.Increment(ref DirectoryScans);
    public void Runtime() => Interlocked.Increment(ref RuntimeScans);
    public void Query() => Interlocked.Increment(ref SqlReads);
    public long FlushCount, FlushTicks, CheckpointWaitTicks, DurableJsonBytes, SqlCommits;
    public double TransactionFlushMs;
    public static void Commit(System.Data.Common.DbTransaction transaction)
    {
        transaction.Commit();
        if (Active.Value is { } metrics) Interlocked.Increment(ref metrics.SqlCommits);
    }
    public static void Flush(FileStream file)
    {
        var metrics = Active.Value;
        long start = metrics == null ? 0 : Stopwatch.GetTimestamp();
        file.Flush(true);
        if (metrics == null) return;
        long elapsed = Stopwatch.GetTimestamp() - start;
        Interlocked.Increment(ref metrics.FlushCount);
        Interlocked.Add(ref metrics.FlushTicks, elapsed);
        if (metrics.stage == "transaction") metrics.TransactionFlushMs += elapsed * 1000d / Stopwatch.Frequency;
    }
    int tasks;
    public void Next(string name, string? from = null)
    {
        if (from != null && stage != from) return;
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
