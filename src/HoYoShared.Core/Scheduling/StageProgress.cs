using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HoYoShared.Core;

internal sealed class StageProgress(Action<string> report)
{
    readonly object gate = new();
    readonly Stopwatch timer = Stopwatch.StartNew();
    string? stage;
    string unit = "文件";
    int completedItems, totalItems;
    long completedBytes, totalBytes, started;
    public void StartPreparation(string client, IReadOnlyCollection<Entry> files) =>
        StartCount("准备" + client, files.Count, "文件", files.Sum(x => x.Size), showRate: false);
    public void StartCount(string label, int count, string unit, long bytes = 0, bool showRate = true)
    {
        lock (gate)
        {
            stage = label;
            started = showRate && bytes > 0 ? Stopwatch.GetTimestamp() : 0;
            this.unit = unit;
            completedItems = 0;
            completedBytes = 0;
            totalItems = count;
            totalBytes = bytes;
            Emit("");
        }
    }
    bool Due => timer.Elapsed >= TimeSpan.FromSeconds(1);
    internal bool CanFormat { get { lock (gate) return Due || stage != null && completedItems + 1 == totalItems; } }
    public void Prepared(Entry file) => Advance($"已校验：{file.Name}", file.Size);
    public void Advance([InterpolatedStringHandlerArgument("")] ref ProgressText message, long bytes = 0) => Advance(message.GetText(), bytes);
    public void Advance(string message, long bytes = 0)
    {
        lock (gate)
        {
            completedItems++;
            completedBytes += bytes;
            if (completedItems == totalItems || Due) Emit(message);
        }
    }
    public void FinishCount(string message)
    {
        lock (gate)
        {
            completedItems = totalItems;
            Emit(message);
            stage = null;
        }
    }
    public void EndStage() { lock (gate) stage = null; }
    public void Report([InterpolatedStringHandlerArgument("")] ref ProgressText message)
    {
        if (message.Enabled) Report(message.GetText());
    }
    public void Report(string message, bool force = false)
    {
        lock (gate) if (force || Due) Emit(message);
    }
    // Logical throughput includes reuse and cache hits, not just physical reads.
    internal static string Rate(long done, long total, long started)
    {
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        if (seconds < 1 || done < 1048576 || done >= total) return "";
        double speed = done / seconds;
        return $" · 处理 {speed / 1048576:F1} MiB/s · 约剩 {Math.Ceiling((total - done) / speed):F0} 秒";
    }
    void Emit(string message)
    {
        if (stage != null)
        {
            double percent = completedItems == totalItems ? 100 : Math.Min(99.9,
                totalBytes > 0 ? completedBytes * 100.0 / totalBytes : completedItems * 100.0 / totalItems);
            string size = started == 0 ? ""
                : $" · {completedBytes / 1073741824.0:F2}/{totalBytes / 1073741824.0:F2} GiB{Rate(completedBytes, totalBytes, started)}";
            message = $"{stage} {percent:F1}% · {completedItems}/{totalItems} {unit}{size}" + (message.Length == 0 ? "" : " · " + message);
        }
        report(message);
        timer.Restart();
    }
    public void Bytes([InterpolatedStringHandlerArgument("")] ref ProgressText phase, long done, long total)
    {
        if (phase.Enabled) Bytes(phase.GetText(), done, total);
    }
    public void Bytes(string phase, long done, long total, bool force = false)
    {
        lock (gate)
        {
            if (!force && !Due) return;
            Emit($"当前 {(total == 0 ? 100 : Math.Clamp(done * 100.0 / total, 0, 100)):F1}% · {done / 1048576.0:F1}/{total / 1048576.0:F1} MiB · {phase}");
        }
    }
    public void Transfer(TransferProgress value)
    {
        lock (gate)
        {
            if (!value.Retry && !Due) return;
            Emit(value.Retry
                ? $"连接暂时不可用，正在重试（第 {value.Attempt}/4 次）…"
                : "下载资源块" + (value.Total is > 0 ? $" {Math.Clamp(value.Bytes * 100.0 / value.Total.Value, 0, 100):F1}%" : "")
                    + $" · {value.Bytes / 1048576.0:F1} MiB" + (value.Total is { } total ? $"/{total / 1048576.0:F1} MiB" : ""));
        }
    }
}

[InterpolatedStringHandler]
internal ref struct ProgressText
{
    DefaultInterpolatedStringHandler text;
    public bool Enabled { get; }
    public ProgressText(int literalLength, int formattedCount, StageProgress progress, out bool enabled)
    {
        Enabled = enabled = progress.CanFormat;
        text = enabled ? new(literalLength, formattedCount) : default;
    }
    public void AppendLiteral(string value) => text.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => text.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => text.AppendFormatted(value, format);
    public string GetText() => Enabled ? text.ToStringAndClear() : "";
}
