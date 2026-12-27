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
    long remaining, received, networkStart, sampledAt, sampledBytes;
    double recentSpeed;
    Dictionary<ChunkKey, long>? pending;
    bool preparing;
    (int Files, long Verified, long Partial, long Estimate, bool Corrected, Dictionary<ChunkKey, long>? Blocks) resume;
    static string PrefixHint(long bytes) => bytes == 0 ? "" : $"，另有 {bytes / 1048576.0:F1} MiB 待校验";
    public void Resume(Entry file, long verified, long partial, Dictionary<ChunkKey, long> missing, CancellationToken token = default)
    {
        lock (gate)
        {
            long estimate = 0, added = 0;
            foreach (var (key, bytes) in missing)
            {
                token.ThrowIfCancellationRequested();
                estimate += bytes;
                if (pending?.TryGetValue(key, out long planned) == true && bytes < planned) SetRemaining(key, bytes);
                // Count only the larger remaining transfer across files with different prefixes.
                if (resume.Blocks == null) continue;
                ref long prior = ref CollectionsMarshal.GetValueRefOrAddDefault(resume.Blocks, key, out _);
                if (bytes <= prior) continue;
                added += bytes - prior;
                prior = bytes;
            }
            resume.Estimate += resume.Blocks == null ? estimate : added;
            resume.Blocks ??= missing;
            resume.Files++;
            resume.Verified += verified;
            resume.Partial += partial;
            report($"续传：本文件已校验 {ByteProgress(verified, file.Size)}{PrefixHint(partial)}，待补 {missing.Count} 块，预计还需下载 {estimate / 1048576.0:F1} MiB · {file.Name}");
        }
    }
    public void EndDownloads()
    {
        // All file workers have drained, including on cancellation.
        var total = resume;
        resume = default;
        BeginDownloads([]);
        if (total.Files > 1 || total.Corrected)
            Notice($"续传汇总：{total.Files} 个文件，已校验复用 {total.Verified / 1048576.0:F1} MiB{PrefixHint(total.Partial)}，合计预计下载 {total.Estimate / 1048576.0:F1} MiB（已计入本地复用和跨文件去重）。");
    }
    public void BeginDownloads(IEnumerable<Chunk> chunks, CancellationToken token = default,
        Func<ChunkKey, bool>? local = null)
    {
        lock (gate)
        {
            remaining = received = networkStart = 0;
            ResetSample();
            pending = null;
            foreach (var chunk in chunks)
            {
                token.ThrowIfCancellationRequested();
                if (local?.Invoke(chunk.Key) == true) continue;
                if ((pending ??= []).TryAdd(chunk.Key, chunk.TransferSize)) remaining += chunk.TransferSize;
            }
        }
    }
    // An indexed candidate can fail verification, and the alternate may use different compression.
    public void Expect(Chunk chunk, bool switched = false, long? transfer = null)
    {
        long bytes = transfer ?? chunk.TransferSize;
        lock (gate)
        {
            if (resume.Blocks?.TryGetValue(chunk.Key, out long estimate) == true && estimate == 0)
            {
                resume.Blocks[chunk.Key] = bytes;
                resume.Estimate += bytes;
                resume.Corrected = true;
            }
            if (switched) ResetSample();
            SetRemaining(chunk.Key, bytes);
        }
    }
    void ResetSample() => (recentSpeed, sampledAt, sampledBytes) = (0, 0, received);
    void SetRemaining(ChunkKey key, long size)
    {
        ref long previous = ref CollectionsMarshal.GetValueRefOrAddDefault(pending ??= [], key, out _);
        remaining += size - previous;
        previous = size;
    }
    public void Supplied(Chunk chunk, bool last = false)
    {
        lock (gate)
        {
            if (last && resume.Blocks?.Remove(chunk.Key) == true && resume.Blocks.Count == 0) resume.Blocks = null;
            if (pending?.Remove(chunk.Key, out long bytes) != true) return;
            remaining -= bytes;
            if (remaining == 0 && bytes > 0 && received > 0) ResetSample();
        }
    }
    public void StartPreparation(string client, IReadOnlyCollection<Entry> files, CancellationToken token = default) =>
        StartCount("准备" + client, files.Count, "文件", files.Sum(x => { token.ThrowIfCancellationRequested(); return x.Size; }), preparing: true);
    public void StartCount(string label, int count, string unit, long bytes = 0, bool preparing = false)
    {
        lock (gate)
        {
            (stage, this.unit, this.preparing) = (label, unit, preparing);
            (totalItems, totalBytes) = (count, bytes);
            completedBytes = completedItems = 0;
            started = !preparing && bytes > 0 ? Stopwatch.GetTimestamp() : 0;
            Emit("");
        }
    }
    bool Due => timer.Elapsed >= TimeSpan.FromSeconds(1);
    internal bool CanFormat { get { lock (gate) return Due || stage != null && completedItems + 1 == totalItems; } }
    public void Prepared(Entry file) => Advance($"已校验：{file.Name}", file.Size);
    public void Advance([InterpolatedStringHandlerArgument("")] ref ProgressText message, long bytes = 0) => Advance(message.GetText() ?? "", bytes);
    public void Advance(string message, long bytes = 0, int items = 1)
    {
        lock (gate)
        {
            completedItems += items;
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
    public void Notice(string message) { lock (gate) report(message); }
    public void Report([InterpolatedStringHandlerArgument("")] ref ProgressText message)
    {
        if (message.GetText() is { } text) Report(text);
    }
    public void Report(string message) { lock (gate) if (Due) Emit(message); }
    public void ReportNow(string message) { lock (gate) Emit(message); }
    // Logical throughput includes reuse and cache hits. Download speed only counts received bytes.
    internal static string Rate(long done, long left, long started)
    {
        if (started == 0 || done < 1048576 || left <= 0) return "";
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        if (seconds < 1) return "";
        double speed = done / seconds;
        return $" · 处理 {speed / 1048576:F1} MiB/s · 约剩 {Math.Ceiling(left / speed):F0} 秒";
    }
    string DownloadRate()
    {
        if (received == 0) return "";
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(networkStart, now).TotalSeconds;
        if (elapsed < 1) return "";
        // Keep the session average on screen. Sample ETA by time, not callback count.
        double seconds = sampledAt == 0 ? 0 : Stopwatch.GetElapsedTime(sampledAt, now).TotalSeconds;
        if (seconds >= 1 && received > sampledBytes)
        {
            double rate = (received - sampledBytes) / seconds;
            recentSpeed = recentSpeed == 0 ? rate : recentSpeed + (rate - recentSpeed) * seconds / (4 + seconds);
            (sampledAt, sampledBytes) = (now, received);
        }
        string speed = $" · 下载 {received / elapsed / 1048576:F1} MiB/s";
        if (remaining == 0) return speed;
        return speed + $" · 预计剩 {remaining / 1048576.0:F1} MiB" +
            (recentSpeed == 0 ? "" : $" · 约 {Math.Ceiling(remaining / recentSpeed)} 秒");
    }
    void Emit(string message)
    {
        if (stage != null)
        {
            double percent = completedItems == totalItems ? 100 : Math.Min(99.9,
                totalBytes > 0 ? completedBytes * 100.0 / totalBytes : completedItems * 100.0 / totalItems);
            string size = preparing ? DownloadRate() : started == 0 ? ""
                : $" · {completedBytes / 1073741824.0:F2}/{totalBytes / 1073741824.0:F2} GiB{Rate(completedBytes, totalBytes - completedBytes, started)}";
            message = $"{stage} {percent:F1}% · {completedItems}/{totalItems} {unit}{size}" + (message.Length == 0 ? "" : " · " + message);
        }
        report(message);
        timer.Restart();
    }
    internal static string ByteProgress(long done, long total)
    {
        double percent = total == 0 ? 100 : Math.Clamp(done * 100.0 / total, 0, 100);
        return $"{percent:F1}% · {done / 1048576.0:F1}/{total / 1048576.0:F1} MiB";
    }
    public void Bytes([InterpolatedStringHandlerArgument("")] ref ProgressText phase, long done, long total)
    {
        if (phase.GetText() is { } text) Bytes(text, done, total);
    }
    public void Bytes(string phase, long done, long total, bool force = false)
    {
        lock (gate)
        {
            if (!force && !Due) return;
            Emit($"当前 {ByteProgress(done, total)} · {phase}");
        }
    }
    public void Transfer(TransferProgress value)
    {
        lock (gate)
        {
            if (stage != null && preparing)
            {
                if (value.Retry) ResetSample();
                else if (sampledAt == 0) sampledAt = Stopwatch.GetTimestamp();
                if (networkStart == 0) networkStart = sampledAt;
                received += value.Received;
                if (value.Block is { } chunk) SetRemaining(chunk.Key, Math.Max(0, (value.Total ?? chunk.TransferSize) - value.Bytes));
            }
            if (!value.Retry && !Due) return;
            Emit(value.Retry ? $"连接暂时不可用，正在重试（第 {value.Attempt}/4 次）…"
                : value.Total is > 0 ? "下载资源块 " + ByteProgress(value.Bytes, value.Total.Value)
                : $"下载资源块 · {value.Bytes / 1048576.0:F1} MiB" + (value.Total is { } total ? $"/{total / 1048576.0:F1} MiB" : ""));
        }
    }
}

[InterpolatedStringHandler]
internal ref struct ProgressText
{
    DefaultInterpolatedStringHandler text;
    readonly bool enabled;
    public ProgressText(int literalLength, int formattedCount, StageProgress progress, out bool enabled)
    {
        this.enabled = enabled = progress.CanFormat;
        text = enabled ? new(literalLength, formattedCount) : default;
    }
    public void AppendLiteral(string value) => text.AppendLiteral(value);
    public void AppendFormatted<T>(T value, string? format = null) => text.AppendFormatted(value, format);
    public string? GetText() => enabled ? text.ToStringAndClear() : null;
}
