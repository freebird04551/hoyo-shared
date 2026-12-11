using System.Diagnostics;

namespace HoYoShared.Core;

internal sealed class StageProgress(Action<string> report)
{
    readonly object gate = new();
    readonly Stopwatch timer = Stopwatch.StartNew();
    string? preparation;
    int preparedFiles, totalFiles;
    long preparedBytes, totalBytes;
    public void StartPreparation(string client, IReadOnlyCollection<Entry> files)
    {
        lock (gate)
        {
            preparation = "准备" + client;
            preparedFiles = 0;
            preparedBytes = 0;
            totalFiles = files.Count;
            totalBytes = files.Sum(x => x.Size);
            Report("开始准备资源", true);
        }
    }
    public void Prepared(Entry file)
    {
        lock (gate)
        {
            preparedFiles++;
            preparedBytes += file.Size;
            Report("已校验：" + file.Name, preparedFiles == totalFiles);
        }
    }
    public void EndPreparation() { lock (gate) preparation = null; }
    public void Report(string message, bool force = false)
    {
        lock (gate)
        {
            if (!force && timer.Elapsed < TimeSpan.FromSeconds(1))
                return;
            double percent = preparedFiles == totalFiles ? 100 : Math.Min(99.9,
                totalBytes > 0 ? preparedBytes * 100.0 / totalBytes : preparedFiles * 100.0 / totalFiles);
            report(preparation == null ? message : $"{preparation} {percent:F1}% · {preparedFiles}/{totalFiles} 文件 · {message}");
            timer.Restart();
        }
    }
    public void Bytes(string phase, long done, long total, bool force = false) => Report($"当前 {(total == 0 ? 100 : Math.Clamp(done * 100.0 / total, 0, 100)):F1}% · {done / 1048576.0:F1}/{total / 1048576.0:F1} MiB · {phase}", force);
    public void Transfer(TransferProgress value) => Report(value.Retry
        ? $"连接暂时不可用，正在重试（第 {value.Attempt}/4 次）…"
        : "下载资源块" + (value.Total is > 0 ? $" {Math.Clamp(value.Bytes * 100.0 / value.Total.Value, 0, 100):F1}%" : "")
            + $" · {value.Bytes / 1048576.0:F1} MiB" + (value.Total is { } total ? $"/{total / 1048576.0:F1} MiB" : ""), value.Retry);
}
