using System.Diagnostics;

namespace HoYoShared.Core;

internal sealed class StageProgress(Action<string> report)
{
    readonly object gate = new();
    readonly Stopwatch timer = Stopwatch.StartNew();
    public void Report(string message, bool force = false)
    {
        lock (gate)
        {
            if (!force && timer.Elapsed < TimeSpan.FromSeconds(1))
                return;
            report(message);
            timer.Restart();
        }
    }
    public void Bytes(string phase, long done, long total, bool force = false) => Report($"{phase}：{done / 1048576.0:F1}/{total / 1048576.0:F1} MiB", force);
    public void Transfer(TransferProgress value) => Report(value.Retry
        ? $"连接暂时不可用，正在重试（第 {value.Attempt}/4 次）…"
        : $"正在下载：已接收 {value.Bytes / 1048576.0:F1} MiB" + (value.Total is { } total ? $"/{total / 1048576.0:F1} MiB" : ""), value.Retry);
}
