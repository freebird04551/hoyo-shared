using System.Diagnostics;

namespace HoYoShared.Core;

// One throttled reporter covers cache hits, missing files and long file reads.
// Bytes describe the logical files checked, including verified cache hits.
internal sealed class VerificationProgress(Action<string> report)
{
    readonly Stopwatch timer = Stopwatch.StartNew();
    string? phase;
    int index, count;
    long completed, total, currentBytes;
    Entry? current;

    public void Start(string label, IReadOnlyCollection<Entry> files)
    {
        phase = label;
        index = 0;
        count = files.Count;
        completed = currentBytes = 0;
        total = files.Sum(x => x.Size);
        current = null;
        Emit(true);
    }
    public void Begin(Entry entry)
    {
        current = entry;
        currentBytes = 0;
        index++;
        Emit();
    }
    public void Read(Entry entry, long bytes)
    {
        if (phase == null)
        {
            lock (timer)
            {
                if (timer.Elapsed < TimeSpan.FromSeconds(1))
                    return;
                report($"读取校验 {(entry.Size == 0 ? 100 : Math.Clamp(bytes * 100.0 / entry.Size, 0, 100)):F1}% · {bytes / 1048576.0:F1}/{entry.Size / 1048576.0:F1} MiB · {entry.Name}");
                timer.Restart();
            }
            return;
        }
        currentBytes = Math.Min(bytes, entry.Size);
        Emit();
    }
    public void Complete()
    {
        completed += current!.Size;
        currentBytes = 0;
        current = null;
        Emit(index == count);
    }
    public void End() { phase = null; current = null; }
    void Emit(bool force = false)
    {
        if (!force && timer.Elapsed < TimeSpan.FromSeconds(1))
            return;
        long bytes = completed + currentBytes;
        string file = current == null ? "" : $" · {current.Name}（当前文件 {currentBytes / 1048576.0:F1}/{current.Size / 1048576.0:F1} MiB）";
        report($"{phase}：{index}/{count} 文件 · {bytes / 1073741824.0:F2}/{total / 1073741824.0:F2} GiB（{(total == 0 ? 100 : bytes * 100.0 / total):F1}%）{file}");
        timer.Restart();
    }
}
