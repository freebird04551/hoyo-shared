using HoYoShared.Core;

// Deterministic controls: fixed permits, no future hints, and immediate writes.
// The synthetic completion trace is not a measurement of hardware latency.
internal static class PolicyComparison
{
    public static int Run(string output)
    {
        var rows = new List<string> { "policy,enabled,workload,cost,unit" };
        foreach (bool enabled in new[] { false, true })
        {
            foreach (int capacity in new[] { 2, 8 })
                rows.Add($"feedback,{enabled},capacity-{capacity},{Service(enabled, capacity)},simulated-ms");
            rows.Add($"future,{enabled},16MiB,{Misses(enabled)},cache-misses");
            foreach (int delay in new[] { 1, 20 })
            {
                var (wait, seeks) = Writes(enabled, delay);
                rows.Add($"adjacent,{enabled},gap-{delay}ms,{wait},simulated-wait-ms");
                rows.Add($"adjacent,{enabled},gap-{delay}ms,{seeks},nonsequential-writes");
            }
        }
        File.WriteAllLines(Path.Combine(output, "policies.csv"), rows);
        foreach (string row in rows) Console.WriteLine(row);
        return 0;
    }

    static double Service(bool adaptive, int capacity)
    {
        double clock = 0;
        var feedback = new ConcurrencyFeedback(8, 2, 50, () => clock);
        for (int left = 4096; left > 0;)
        {
            int count = Math.Min(left, adaptive ? feedback.Limit : 2);
            double latency = 10d * Math.Max(1d, (double)count / capacity);
            for (int i = 0; i < count; i++) feedback.Started();
            clock += latency;
            for (int i = 0; i < count; i++) feedback.Completed(1 << 20, latency, true);
            left -= count;
        }
        return Math.Round(clock, 2);
    }

    static int Misses(bool planned)
    {
        using var reuse = new BlockReuse(new MemoryPolicy(() => 256L << 20));
        var blocks = Enumerable.Range(0, 64).Select(i =>
        {
            var bytes = new byte[1 << 20];
            bytes[0] = (byte)i;
            return (Bytes: bytes, Key: new Chunk { Size = bytes.Length, Md5 = Hashes.Digest(bytes) });
        }).ToArray();
        var sequence = blocks.Concat(blocks.Take(8)).ToArray();
        if (planned) reuse.Plan(sequence.CountBy(x => (x.Key.Md5, x.Key.Size)).ToDictionary());
        int misses = 0;
        foreach (var (bytes, key) in sequence)
        {
            if (reuse.Read(key, default).GetAwaiter().GetResult() == null)
            {
                misses++;
                reuse.Remember(key, bytes);
            }
            reuse.Consumed(key);
        }
        return misses;
    }

    static (int Wait, int Seeks) Writes(bool coalesce, int delay)
    {
        int waiting = 0, seeks = 0, position = 0;
        for (int start = 0; start < 1024; start += 4)
        {
            int pause = coalesce ? Math.Min(RebuildExecutor.CoalesceMilliseconds, delay) : 0;
            waiting += pause;
            int[] order = pause == delay ? [0, 1, 2, 3] : [1, 2, 3, 0];
            foreach (int offset in order)
            {
                if (start + offset != position) seeks++;
                position = start + offset + 1;
            }
        }
        return (waiting, seeks);
    }
}
