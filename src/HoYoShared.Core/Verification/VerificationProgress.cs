using System.Diagnostics;

namespace HoYoShared.Core;

// Logical checked bytes include cache hits; active file reads may finish out of order.
internal sealed class VerificationProgress(Action<string> report)
{
    readonly Stopwatch timer = Stopwatch.StartNew();
    readonly Dictionary<Entry, long> active = new(ReferenceEqualityComparer.Instance);
    string? phase;
    int index, count;
    long completed, total, started;
    Entry? current;

    public void Start(string label, IReadOnlyCollection<Entry> files)
    {
        lock (timer)
        {
            phase = label; index = 0; count = files.Count; completed = 0;
            started = Stopwatch.GetTimestamp();
            total = files.Sum(x => x.Size); active.Clear(); current = null; Emit(true);
        }
    }
    public void Begin(Entry entry)
    {
        lock (timer) { active.Add(entry, 0); current = entry; index++; Emit(); }
    }
    public void Read(Entry entry, long bytes)
    {
        lock (timer)
        {
            if (phase == null)
            {
                if (timer.Elapsed < TimeSpan.FromSeconds(1)) return;
                report($"读取校验 {(entry.Size == 0 ? 100 : Math.Clamp(bytes * 100.0 / entry.Size, 0, 100)):F1}% · {bytes / 1048576.0:F1}/{entry.Size / 1048576.0:F1} MiB · {entry.Name}");
                timer.Restart(); return;
            }
            if (!active.ContainsKey(entry)) return;
            active[entry] = Math.Clamp(bytes, 0, entry.Size); current = entry; Emit();
        }
    }
    public void Complete(Entry entry)
    {
        lock (timer)
        {
            if (!active.Remove(entry)) throw new InvalidOperationException("文件校验已结束。");
            completed += entry.Size;
            current = active.Keys.FirstOrDefault(); Emit(index == count && active.Count == 0);
        }
    }
    public void End() { lock (timer) { phase = null; active.Clear(); current = null; } }
    void Emit(bool force = false)
    {
        if (!force && timer.Elapsed < TimeSpan.FromSeconds(1)) return;
        long bytes = completed + active.Values.Sum();
        string file = current == null ? "" : $" · {current.Name}（当前文件 {active[current] / 1048576.0:F1}/{current.Size / 1048576.0:F1} MiB）";
        report($"{phase}：{index}/{count} 文件 · {bytes / 1073741824.0:F2}/{total / 1073741824.0:F2} GiB（{(total == 0 ? 100 : bytes * 100.0 / total):F1}%）{StageProgress.Rate(bytes, total, started)}{file}");
        timer.Restart();
    }
}
