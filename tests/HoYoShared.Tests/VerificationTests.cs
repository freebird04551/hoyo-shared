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
            using var hashes = new Hashes(data, "hashes.json", cancellation.Token, (e, bytes) => { if (e.Name == entry.Name && bytes > 0) cancellation.Cancel(); });
            if (!hashes.Matches(smallFile, small)) throw new Exception("Small fixture mismatch");
            hashes.Matches(file, entry);
        }
        catch (OperationCanceledException) { didCancel = true; }
        var cache = Json.Read<Dictionary<string, string>>(Path.Combine(data, "hashes.json"))!;
        Test("Cancellation saves completed files but never caches a partially read file", () => didCancel && cache.ContainsKey(Native.Stat(smallFile).Fingerprint) && !cache.ContainsKey(Native.Stat(file).Fingerprint));
        int reads = 0;
        using (var resumed = new Hashes(data, "hashes.json", progress: (_, _) => reads++))
        {
            Test("A resumed check reuses completed-file cache without reading its bytes again", () => resumed.Matches(smallFile, small) && reads == 0);
            Test("The interrupted file is fully verified on resume", () => resumed.Matches(file, entry) && reads > 1);
        }
        using (var checkpoint = new Hashes(Path.Combine(root, "Checkpoint"), "hashes.json"))
        {
            for (int i = 0; i < 64; i++)
            {
                string next = Path.Combine(root, "checkpoint-" + i);
                File.WriteAllBytes(next, [1, 2, 3]);
                if (!checkpoint.Matches(next, small)) throw new Exception("Checkpoint mismatch");
            }
            Test("Long scans checkpoint verified files before the operation completes", () => Json.Read<Dictionary<string, string>>(Path.Combine(root, "Checkpoint", "hashes.json"))?.Count == 64);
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
        using (var changed = new Hashes(data, "hashes.json"))
            Test("A changed file cannot reuse the earlier successful hash result", () => !changed.Matches(file, entry));
        return passed;
    }
}
