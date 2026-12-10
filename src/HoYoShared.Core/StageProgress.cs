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
        ? $"网络请求暂未完成，正在重试 {value.Attempt}/4：{value.Host}"
        : $"官方网络请求 {value.Host}：已接收 {value.Bytes / 1048576.0:F1} MiB" + (value.Total is { } total ? $"/{total / 1048576.0:F1} MiB" : "（总大小未知）"), value.Retry);
}
