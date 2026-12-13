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
    public void Metadata(int count = 1) => Interlocked.Add(ref MetadataQueries, count);
    public void Scan() => Interlocked.Increment(ref DirectoryScans);
    public void Runtime() => Interlocked.Increment(ref RuntimeScans);
    public void Query() => Interlocked.Increment(ref SqlReads);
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
