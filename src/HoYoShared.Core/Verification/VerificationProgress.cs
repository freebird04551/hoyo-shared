namespace HoYoShared.Core;

// Logical checked bytes include cache hits; active file reads may finish out of order.
internal sealed class VerificationProgress(Action<string> report)
{
    readonly Stopwatch timer = Stopwatch.StartNew();
    readonly Dictionary<Entry, long> active = new(ReferenceEqualityComparer.Instance);
    string? phase;
    int index, count;
    long completed, total, started, skipped;

    public void Start(string label, IReadOnlyCollection<Entry> files, int verified = 0, long verifiedBytes = 0)
    {
        lock (timer)
        {
            phase = label; index = verified; count = files.Count;
            skipped = completed = verifiedBytes;
            total = verified == count ? verifiedBytes : files.Sum(file => file.Size);
            started = Stopwatch.GetTimestamp();
            active.Clear(); Emit(force: true);
        }
    }
    public void Begin(Entry entry)
    {
        lock (timer) { active.Add(entry, 0); index++; Emit(entry); }
    }
    public void Read(Entry entry, long bytes)
    {
        lock (timer)
        {
            if (phase == null)
            {
                if (timer.Elapsed < TimeSpan.FromSeconds(1)) return;
                report($"读取校验 {StageProgress.ByteProgress(bytes, entry.Size)} · {entry.Name}");
                timer.Restart(); return;
            }
            if (!active.ContainsKey(entry)) return;
            active[entry] = Math.Clamp(bytes, 0, entry.Size);
            Emit(entry);
        }
    }
    public void Complete(Entry entry)
    {
        lock (timer)
        {
            if (!active.Remove(entry)) throw new InvalidOperationException("文件校验已结束。");
            completed += entry.Size;
            Emit(force: index == count && active.Count == 0);
        }
    }
    public void End() { lock (timer) { phase = null; active.Clear(); } }
    void Emit(Entry? current = null, bool force = false)
    {
        if (!force && timer.Elapsed < TimeSpan.FromSeconds(1)) return;
        current ??= active.Keys.FirstOrDefault();
        long bytes = completed + active.Values.Sum();
        string file = current == null ? "" : $" · {current.Name}（当前文件 {active[current] / 1048576.0:F1}/{current.Size / 1048576.0:F1} MiB）";
        report($"{phase}：{index}/{count} 文件 · {bytes / 1073741824.0:F2}/{total / 1073741824.0:F2} GiB（{(total == 0 ? 100 : bytes * 100.0 / total):F1}%）{StageProgress.Rate(bytes - skipped, total - bytes, started)}{file}");
        timer.Restart();
    }
}
