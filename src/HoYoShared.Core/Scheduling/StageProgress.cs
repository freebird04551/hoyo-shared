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
    long completedBytes, totalBytes;
    public void StartPreparation(string client, IReadOnlyCollection<Entry> files) => Start("准备" + client, files.Count, files.Sum(x => x.Size), "文件");
    public void StartCount(string label, int count, string unit) => Start(label, count, 0, unit);
    void Start(string label, int count, long bytes, string unit)
    {
        lock (gate)
        {
            stage = label;
            this.unit = unit;
            completedItems = 0;
            completedBytes = 0;
            totalItems = count;
            totalBytes = bytes;
            Report("", true);
        }
    }
    internal bool CanFormat { get { lock (gate) return timer.Elapsed >= TimeSpan.FromSeconds(1) || stage != null && completedItems + 1 == totalItems; } }
    public void Prepared(Entry file) => Advance($"已校验：{file.Name}", file.Size);
    public void Advance([InterpolatedStringHandlerArgument("")] ref ProgressText message, long bytes = 0) => Advance(message.GetText(), bytes);
    public void Advance(string message, long bytes = 0)
    {
        lock (gate)
        {
            completedItems++;
            completedBytes += bytes;
            Report(message, completedItems == totalItems);
        }
    }
    public void Count(int completed, string message = "", bool force = false)
    {
        lock (gate) { completedItems = Math.Clamp(completed, 0, totalItems); Report(message, force || completedItems == totalItems); }
    }
    public void EndStage() { lock (gate) stage = null; }
    public void Report([InterpolatedStringHandlerArgument("")] ref ProgressText message)
    {
        if (message.Enabled) Report(message.GetText());
    }
    public void Report(string message, bool force = false)
    {
        lock (gate)
        {
            if (!force && timer.Elapsed < TimeSpan.FromSeconds(1))
                return;
            double percent = completedItems == totalItems ? 100 : Math.Min(99.9,
                totalBytes > 0 ? completedBytes * 100.0 / totalBytes : completedItems * 100.0 / totalItems);
            report(stage == null ? message : $"{stage} {percent:F1}% · {completedItems}/{totalItems} {unit}" + (message.Length == 0 ? "" : " · " + message));
            timer.Restart();
        }
    }
    public void Bytes([InterpolatedStringHandlerArgument("")] ref ProgressText phase, long done, long total)
    {
        if (phase.Enabled) Bytes(phase.GetText(), done, total);
    }
    public void Bytes(string phase, long done, long total, bool force = false)
    {
        lock (gate)
        {
            if (!force && timer.Elapsed < TimeSpan.FromSeconds(1)) return;
            Report($"当前 {(total == 0 ? 100 : Math.Clamp(done * 100.0 / total, 0, 100)):F1}% · {done / 1048576.0:F1}/{total / 1048576.0:F1} MiB · {phase}", force);
        }
    }
    public void Transfer(TransferProgress value)
    {
        lock (gate)
        {
            if (!value.Retry && timer.Elapsed < TimeSpan.FromSeconds(1)) return;
            Report(value.Retry
                ? $"连接暂时不可用，正在重试（第 {value.Attempt}/4 次）…"
                : "下载资源块" + (value.Total is > 0 ? $" {Math.Clamp(value.Bytes * 100.0 / value.Total.Value, 0, 100):F1}%" : "")
                    + $" · {value.Bytes / 1048576.0:F1} MiB" + (value.Total is { } total ? $"/{total / 1048576.0:F1} MiB" : ""), value.Retry);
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
