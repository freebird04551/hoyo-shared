using HoYoShared.Core;

internal static class VerificationTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check)
        {
            if (!check()) throw new Exception(name);
            passed++;
            Console.WriteLine("PASS " + name);
        }
        string root = Path.Combine(temporaryRoot, "Verification");
        Directory.CreateDirectory(root);
        byte[] content = new byte[5 * 1024 * 1024 + 19];
        new Random(41).NextBytes(content);
        string file = Path.Combine(root, "large.bin");
        File.WriteAllBytes(file, content);
        var entry = new Entry { Name = "large.bin", Size = content.Length, Md5 = Hashes.Digest(content) };
        List<long> samples = [];
        Test("Streaming file hash matches the byte-array hash", () => Hashes.Digest(file, progress: samples.Add) == entry.Md5);
        Test("A single large file reports incremental bytes before completion", () => samples[0] == 0 && samples[^1] == content.Length && samples.Any(x => x > 0 && x < content.Length) && samples.SequenceEqual(samples.Order()));
        using var cancelled = new CancellationTokenSource();
        long stoppedAt = 0;
        bool didCancel = false;
        try
        {
            Hashes.Digest(file, cancelled.Token, read => { stoppedAt = read; if (read > 0) cancelled.Cancel(); });
        }
        catch (OperationCanceledException) { didCancel = true; }
        Test("Cancellation interrupts inside a large file rather than waiting for its EOF", () => didCancel && stoppedAt > 0 && stoppedAt < content.Length);
        var empty = Path.Combine(root, "empty.bin");
        File.WriteAllBytes(empty, []);
        Test("Streaming hashing preserves empty-file MD5", () => Hashes.Digest(empty) == Hashes.Digest([]));

        string smallFile = Path.Combine(root, "small.bin");
        File.WriteAllBytes(smallFile, [1, 2, 3]);
        var small = new Entry { Name = "small.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        string data = Path.Combine(root, "Data");
        using var cancellation = new CancellationTokenSource();
        didCancel = false;
        try
        {
            using var hashes = new Hashes(data, cancellation.Token, (e, bytes) => { if (e.Name == entry.Name && bytes > 0) cancellation.Cancel(); });
            if (!hashes.Matches(smallFile, small)) throw new Exception("Small fixture mismatch");
            hashes.Matches(file, entry);
        }
        catch (OperationCanceledException) { didCancel = true; }
        var cache = Json.Read<Dictionary<string, string>>(Path.Combine(data, "hashes.json"))!;
        Test("Cancellation saves completed files but never caches a partially read file", () => didCancel && cache.ContainsKey(Native.Stat(smallFile).Fingerprint) && !cache.ContainsKey(Native.Stat(file).Fingerprint));
        int reads = 0;
        using (var resumed = new Hashes(data, progress: (_, _) => reads++))
        {
            Test("A resumed check reuses completed-file cache without reading its bytes again", () => resumed.Matches(smallFile, small) && reads == 0);
            Test("The interrupted file is fully verified on resume", () => resumed.Matches(file, entry) && reads > 1);
        }
        using (var checkpoint = new Hashes(Path.Combine(root, "Checkpoint")))
        {
            for (int i = 0; i < 64; i++)
            {
                string next = Path.Combine(root, "checkpoint-" + i);
                File.WriteAllBytes(next, [1, 2, 3]);
                if (!checkpoint.Matches(next, small)) throw new Exception("Checkpoint mismatch");
            }
            Test("Fast scans batch verified fingerprints instead of rewriting the cache every 64 files", () => !File.Exists(Path.Combine(root, "Checkpoint", "hashes.json")));
        }
        Test("Finishing a batched scan saves all completed fingerprints", () => Json.Read<Dictionary<string, string>>(Path.Combine(root, "Checkpoint", "hashes.json"))?.Count == 64);
        string timedData = Path.Combine(root, "TimedCheckpoint"), timedFile = Path.Combine(timedData, "hashes.json");
        using (var timed = new Hashes(timedData) { CheckpointInterval = TimeSpan.Zero })
        {
            Test("Long-running scans retain periodic checkpoints before disposal", () => timed.Matches(smallFile, small) && Json.Read<Dictionary<string, string>>(timedFile)?.Count == 1);
            string identity = Native.Stat(timedFile).Id;
            timed.Matches(smallFile, small, force: true);
            timed.Save();
            Test("Unchanged forced verification does not rewrite the saved cache", () => Native.Stat(timedFile).Id == identity);
        }
        List<string> progress = [];
        var reporter = new VerificationProgress(progress.Add);
        reporter.Start("核对官服", [small, entry]);
        reporter.Begin(small);
        reporter.Complete();
        reporter.Begin(entry);
        reporter.Read(entry, entry.Size / 2);
        reporter.Complete();
        reporter.End();
        Test("A scan reports its file total immediately and complete capacity at the end", () => progress.First().Contains("0/2 文件") && progress.Last().Contains("2/2 文件") && progress.Last().Contains("100.0%"));
        File.WriteAllBytes(file, new byte[content.Length]);
        using (var changed = new Hashes(data))
            Test("A changed file cannot reuse the earlier successful hash result", () => !changed.Matches(file, entry));

        var first = new Entry { Name = "first.bin", Size = 25 };
        var second = new Entry { Name = new string('x', 300) + ".blk", Size = 75 };
        var preparing = new StageProgress(progress.Add);
        preparing.StartPreparation("国际服", [first, second]);
        Test("Preparation shows its client, percentage and file count immediately", () => progress[^1].StartsWith("准备国际服 0.0%") && progress[^1].Contains("0/2 文件"));
        preparing.Prepared(first);
        preparing.Bytes("重建 " + second.Name, 30, 75, true);
        Test("Long resource paths leave overall and current-file percentages at the front", () => progress[^1].StartsWith("准备国际服 25.0% · 1/2 文件 · 当前 40.0%") && progress[^1].IndexOf(second.Name, StringComparison.Ordinal) > 0);
        Thread.Sleep(1100);
        preparing.Transfer(new(50, 100, 1));
        Test("Downloaded bytes cannot advance the completed preparation percentage", () => progress[^1].StartsWith("准备国际服 25.0%") && progress[^1].Contains("下载资源块 50.0%"));
        preparing.Transfer(new(0, null, 2, true));
        Test("Network retries preserve the preparation total and completed file count", () => progress[^1].StartsWith("准备国际服 25.0% · 1/2 文件") && progress[^1].Contains("正在重试"));
        preparing.Prepared(second);
        Test("Preparation reaches 100 percent only after all resources are verified", () => progress[^1].StartsWith("准备国际服 100.0% · 2/2 文件"));
        preparing.EndStage();
        preparing.Report("保留运行文件", true);
        Test("Subsequent stages cannot inherit a completed preparation percentage", () => progress[^1] == "保留运行文件");
        preparing.StartPreparation("官服", [new() { Name = "empty-a" }, new() { Name = "empty-b" }]);
        preparing.Prepared(new());
        preparing.Report("核对空文件", true);
        Test("Zero-byte resources use completed file counts without dividing by zero", () => progress[^1].StartsWith("准备官服 50.0% · 1/2 文件"));
        preparing.EndStage();
        preparing.Report("已取消", true);
        Test("Ending incomplete preparation does not announce false completion", () => progress[^1] == "已取消");
        preparing.StartPreparation("国际服", [new() { Size = 1000000 }, new() { Size = 1 }]);
        preparing.Prepared(new() { Size = 1000000 });
        preparing.Report("仍有文件未校验", true);
        Test("Rounding cannot display 100 percent before the last resource completes", () => progress[^1].StartsWith("准备国际服 99.9% · 1/2 文件"));
        preparing.EndStage();
        return passed;
    }
}
