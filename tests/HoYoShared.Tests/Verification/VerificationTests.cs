internal static class VerificationTests
{
    public static void Run(TestRun tests)
    {
        string root = tests.CreateDirectory("Verification");
        var content = FixtureBytes.Seeded(41, 5 * 1024 * 1024 + 19);
        string file = Path.Combine(root, "large.bin");
        File.WriteAllBytes(file, content);
        var entry = new Entry { Name = "large.bin", Size = content.Length, Md5 = Hashes.Digest(content) };
        List<long> samples = [];
        tests.Check("Streaming file hash matches the byte-array hash", Hashes.Digest(file, progress: samples.Add) == entry.Md5);
        tests.Check("A single large file reports incremental bytes before completion", samples[0] == 0 && samples[^1] == content.Length && samples.Any(x => x > 0 && x < content.Length) && samples.SequenceEqual(samples.Order()));
        using var cancelled = new CancellationTokenSource();
        long stoppedAt = 0;
        bool didCancel = TestRun.FailsWith<OperationCanceledException>(
            () => Hashes.Digest(file, cancelled.Token, read => { stoppedAt = read; if (read > 0) cancelled.Cancel(); }));
        tests.Check("Cancellation interrupts inside a large file rather than waiting for its EOF", didCancel && stoppedAt > 0 && stoppedAt < content.Length);
        var empty = Path.Combine(root, "empty.bin");
        File.WriteAllBytes(empty, []);
        tests.Check("Streaming hashing preserves empty-file MD5", Hashes.Digest(empty) == Hashes.Digest([]));

        string smallFile = Path.Combine(root, "small.bin");
        File.WriteAllBytes(smallFile, [1, 2, 3]);
        var small = new Entry { Name = "small.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        string data = Path.Combine(root, "Data");
        using var cancellation = new CancellationTokenSource();
        didCancel = TestRun.FailsWith<OperationCanceledException>(() =>
        {
            using var hashes = new Hashes(data, cancellation.Token, (e, bytes) => { if (e.Name == entry.Name && bytes > 0) cancellation.Cancel(); });
            if (!hashes.Matches(smallFile, small)) throw new Exception("Small fixture mismatch");
            hashes.Matches(file, entry);
        });
        var cache = TestDatabase.PhysicalHashes(Path.Combine(data, "verification.db"));
        tests.Check("Cancellation saves completed files but never caches a partially read file", didCancel && cache.ContainsKey(Native.Stat(smallFile).Fingerprint) && !cache.ContainsKey(Native.Stat(file).Fingerprint));
        int reads = 0;
        using (var resumed = new Hashes(data, progress: (_, _) => reads++))
        {
            tests.Check("A resumed check reuses completed-file cache without reading its bytes again", resumed.Matches(smallFile, small) && reads == 0);
            tests.Check("The interrupted file is fully verified on resume", resumed.Matches(file, entry) && reads > 1);
        }
        using (var checkpoint = new Hashes(Path.Combine(root, "Checkpoint")))
        {
            for (int i = 0; i < 64; i++)
            {
                string next = Path.Combine(root, "checkpoint-" + i);
                File.WriteAllBytes(next, [1, 2, 3]);
                if (!checkpoint.Matches(next, small)) throw new Exception("Checkpoint mismatch");
            }
            tests.Check("Fast scans batch verified fingerprints instead of rewriting the cache every 64 files", !File.Exists(Path.Combine(root, "Checkpoint", "verification.db")));
        }
        tests.Check("Finishing a batched scan saves all completed fingerprints", TestDatabase.PhysicalHashes(Path.Combine(root, "Checkpoint", "verification.db")).Count == 64);
        string timedData = Path.Combine(root, "TimedCheckpoint"), timedFile = Path.Combine(timedData, "verification.db");
        using (var timed = new Hashes(timedData) { CheckpointInterval = TimeSpan.Zero })
        {
            tests.Check("Long-running scans retain periodic checkpoints before disposal", timed.Matches(smallFile, small) && TestDatabase.PhysicalHashes(timedFile).Count == 1);
            string identity = Native.Stat(timedFile).Id;
            timed.Matches(smallFile, small, force: true);
            timed.Save();
            tests.Check("Unchanged forced verification does not rewrite the saved cache", Native.Stat(timedFile).Id == identity);
        }
        List<string> progress = [];
        var reporter = new VerificationProgress(progress.Add);
        reporter.Start("核对官服", [small, entry]);
        reporter.Begin(small);
        reporter.Complete(small);
        reporter.Begin(entry);
        reporter.Read(entry, entry.Size / 2);
        reporter.Complete(entry);
        reporter.End();
        tests.Check("A scan reports its file total immediately and complete capacity at the end", progress.First().Contains("0/2 文件") && progress.Last().Contains("2/2 文件") && progress.Last().Contains("100.0%"));
        File.WriteAllBytes(file, new byte[content.Length]);
        using (var changed = new Hashes(data))
            tests.Check("A changed file cannot reuse the earlier successful hash result", !changed.Matches(file, entry));

        var first = new Entry { Name = "first.bin", Size = 25 };
        var second = new Entry { Name = new string('x', 300) + ".blk", Size = 75 };
        var preparing = new StageProgress(progress.Add);
        var cached = new Chunk { Size = 1 << 20 };
        var damaged = new Chunk { Size = 2 << 20 };
        preparing.BeginDownloads([cached, cached]);
        preparing.StartPreparation("国际服", [first, second]);
        preparing.Transfer(new(0, null, 1));
        tests.Check("Preparation shows its client, percentage and file count immediately", progress[^1].StartsWith("准备国际服 0.0%") && progress[^1].Contains("0/2 文件"));
        preparing.Prepared(first);
        preparing.Bytes("重建 " + second.Name, 30, 75, true);
        tests.Check("Long resource paths leave overall and current-file percentages at the front", progress[^1].StartsWith("准备国际服 25.0% · 1/2 文件 · 当前 40.0%") && progress[^1].IndexOf(second.Name, StringComparison.Ordinal) > 0);
        Thread.Sleep(1100);
        preparing.Supplied(cached);
        preparing.Expect(damaged with { CompressedSize = 100 });
        preparing.Expect(damaged);
        preparing.Transfer(new(1 << 20, 2 << 20, 1) { Received = 1 << 20 });
        tests.Check("Network transfer shows speed and remaining bytes independently of file progress",
            progress[^1].Contains("MiB/s") && progress[^1].Contains("预计剩 2.0 MiB") && progress[^1].Contains("秒"));
        tests.Check("Downloaded bytes cannot advance the completed preparation percentage", progress[^1].StartsWith("准备国际服 25.0%") && progress[^1].Contains("下载资源块 50.0%"));
        preparing.Transfer(new(1 << 20, 2 << 20, 1) { Received = 1024, Block = damaged });
        preparing.ReportNow("续传");
        tests.Check("Resumed bytes reduce the estimate without counting unverified files as complete",
            progress[^1].Contains("预计剩 1.0 MiB") && progress[^1].StartsWith("准备国际服 25.0%"));
        preparing.Expect(damaged);
        preparing.Transfer(new(1 << 19, null, 1) { Block = damaged with { CompressedSize = 1 << 20 }, Received = 1 << 19 });
        preparing.ReportNow("下载");
        tests.Check("A compressed transfer without Content-Length uses the planned wire size", progress[^1].Contains("预计剩 0.5 MiB"));
        preparing.Transfer(new(0, null, 2, true) { Block = damaged });
        tests.Check("Retry restores the outstanding block size", progress[^1].Contains("预计剩 2.0 MiB"));
        tests.Check("Network retries preserve the preparation total and completed file count", progress[^1].StartsWith("准备国际服 25.0% · 1/2 文件") && progress[^1].Contains("正在重试"));
        preparing.Expect(damaged, switched: true);
        preparing.ReportNow("切换");
        tests.Check("Switching nodes keeps the byte estimate without a stale ETA", progress[^1].Contains("预计剩 2.0 MiB") && !progress[^1].Contains("秒"));
        preparing.Supplied(damaged);
        preparing.ReportNow("命中");
        tests.Check("A cache hit removes the final outstanding transfer", !progress[^1].Contains("预计剩"));
        preparing.Prepared(second);
        tests.Check("Preparation reaches 100 percent only after all resources are verified", progress[^1].StartsWith("准备国际服 100.0% · 2/2 文件"));
        preparing.EndStage();
        preparing.ReportNow("保留运行文件");
        tests.Check("Subsequent stages cannot inherit a completed preparation percentage", progress[^1] == "保留运行文件");
        preparing.StartPreparation("官服", [new() { Name = "empty-a" }, new() { Name = "empty-b" }]);
        preparing.Prepared(new());
        preparing.ReportNow("核对空文件");
        tests.Check("Zero-byte resources use completed file counts without dividing by zero", progress[^1].StartsWith("准备官服 50.0% · 1/2 文件"));
        preparing.EndStage();
        preparing.ReportNow("已取消");
        tests.Check("Ending incomplete preparation does not announce false completion", progress[^1] == "已取消");
        preparing.StartPreparation("国际服", [new() { Size = 1000000 }, new() { Size = 1 }]);
        preparing.Prepared(new() { Size = 1000000 });
        preparing.ReportNow("仍有文件未校验");
        tests.Check("Rounding cannot display 100 percent before the last resource completes", progress[^1].StartsWith("准备国际服 99.9% · 1/2 文件"));
        preparing.EndStage();
    }
}
