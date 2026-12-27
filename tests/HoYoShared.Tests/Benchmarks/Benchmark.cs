using System.Globalization;
using System.Runtime.InteropServices;

internal static class Benchmark
{
    static readonly string[] Daily = ["unchanged", "check", "fallback", "delta1"];
    static readonly string[] Other = ["delta10", "install", "install-alloc", "patch", "three", "six", "ram512", "ram2048", "ram8192", "catalog", "cancel", "stall", "kill", "reorder", "gap"];
    static readonly string[] Extended = ["verify", "verify-linked", "delta-linked", "large", "deltaLarge", "runtime", "mixed", "broken", "independent", "private", "soak", "adopt", "resume", "partial", "six-large"];
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(nint process, [Out] ulong[] counters);
    static ulong[] Io()
    {
        ulong[] values = new ulong[6];
        if (!GetProcessIoCounters(-1, values)) throw new IOException("Cannot sample process I/O.");
        return values;
    }

    public static int Run(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string output = Path.GetFullPath(args.ElementAtOrDefault(0) ?? "benchmark");
        Directory.CreateDirectory(output);
        string[] names = args.ElementAtOrDefault(1) switch
        {
            "extended" => Extended, "daily" => Daily, "other" => Other, null or "all" => [.. Daily, .. Other],
            string list => list.Split(',')
        };
        bool reverse = args.ElementAtOrDefault(4) == "candidate-first";
        if (args.Length > 4 && !reverse) throw new ArgumentException("Expected candidate-first");
        foreach (string name in names)
        {
            bool daily = Daily.Contains(name);
            if (!daily && !Other.Contains(name) && !Extended.Contains(name)) throw new ArgumentException("Unknown case " + name);
            int count = args.Length > 2 && args[2] != "auto" ? int.Parse(args[2]) : name == "soak" ? 100 : daily ? 30 : 10;
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(args));
            using var load = new BenchmarkLoad();
            if (!load.WaitForIdle()) return 2;
            var runs = new List<Dictionary<string, double>>();
            var unflagged = new List<Dictionary<string, double>>();
            string current = typeof(Benchmark).Assembly.Location;
            // Balance fixture age and JIT warmup by reversing launch order on repeat runs.
            using var early = reverse ? new Runner(current, name) : null;
            using var baseline = args.Length > 3 ? new Runner(args[3], name) : null;
            using var late = reverse ? null : new Runner(current, name);
            var candidate = early ?? late!;
            // Short cases can still be settling after the first run. Warm both workers equally.
            int warmups = name switch { "check" => 20, "catalog" => 6, _ => 1 };
            Dictionary<string, double>? control = null;
            for (int i = 0; i < warmups; i++)
            {
                if (early != null) load.Sample(early.Child);
                if (baseline != null) control = load.Sample(baseline.Child);
                if (late != null) load.Sample(late.Child);
            }
            if (name is "reorder" or "gap" && control != null && !control.ContainsKey("seekPenalty"))
                throw new InvalidDataException("Both test runners must use the same out-of-order workload.");
            if (name == "verify" && control != null && control["hashBytes"] != 10002 * 256)
                throw new InvalidDataException("Both runners must support the full verification workload.");
            if (name == "private" && control != null && !control.ContainsKey("privateReplaced"))
                throw new InvalidDataException("Extended workloads require the instrumented baseline.");
            const int seed = 20261220;
            var random = new Random(seed);
            bool[] order = [];
            int size = baseline == null ? 1 : 2;
            var pair = new List<Dictionary<string, double>>(size);
            int accepted = 0, retries = 0;
            for (int attempt = 1; accepted < count && retries < 3; attempt++)
            {
                // Complement pairs two apart so each worker visits all four time slots.
                int slot = accepted % 4;
                if (slot == 0 && retries == 0)
                {
                    bool a = accepted == 0 || random.Next(2) == 0;
                    bool b = count - accepted == 2 ? !a : random.Next(2) == 0;
                    order = [a, b, !a, !b];
                }
                pair.Clear();
                int baselinePosition = order[slot] != reverse ? 1 : 2;
                for (int pos = 1; pos <= size; pos++)
                {
                    if (!load.WaitForIdle()) break;
                    var runner = pos == baselinePosition && baseline != null ? baseline : candidate;
                    var row = load.Sample(runner.Child);
                    row["candidate"] = runner == candidate ? 1 : 0;
                    row["sample"] = attempt;
                    row["position"] = pos;
                    pair.Add(row);
                }
                bool excluded = pair.Count != size || pair.Any(r => r["interference"] != 0);
                bool suspected = pair.Any(r => r["suspectedDisk"] != 0);
                if (!excluded && !suspected) unflagged.AddRange(pair);
                foreach (var row in pair) row["excluded"] = excluded ? 1 : 0;
                runs.AddRange(pair);
                if (pair.Count != size) break;
                if (excluded) retries++;
                else { accepted++; retries = 0; }
                string times = string.Join(" / ", pair.OrderBy(r => r["candidate"]).Select(r => r["ms"].ToString("F2")));
                string note = excluded ? " (interference, excluded)" : suspected ? " (suspected disk, retained)" : "";
                Console.WriteLine($"{name} {accepted}/{count}: {times} ms{note}");
            }
            var columns = runs.SelectMany(r => r.Keys).Distinct().ToArray();
            string file = Path.Combine(output, name);
            File.WriteAllLines(file + ".csv", runs.Select(r => string.Join(',', columns.Select(c => r.GetValueOrDefault(c)))).Prepend(string.Join(',', columns)));
            static IEnumerable<object> Summary(IEnumerable<Dictionary<string, double>> rows) => rows.GroupBy(r => r["candidate"]).Select(group =>
            {
                double[] ms = group.Select(r => r["ms"]).Order().ToArray();
                int n = ms.Length;
                return new { candidate = group.Key, count = n, median = (ms[n / 2] + ms[(n - 1) / 2]) / 2, p95 = ms[(int)Math.Ceiling(n * .95) - 1] };
            });
            bool sameVersion = baseline != null && Path.GetFullPath(args[3]).Equals(current, StringComparison.OrdinalIgnoreCase);
            Json.Write(file + ".json", new { name, seed, reverse, sameVersion, warmups, requested = count, accepted,
                summary = Summary(runs.Where(r => r["excluded"] == 0)), withoutSuspected = Summary(unflagged), runs });
            if (accepted < count)
            {
                Console.Error.WriteLine($"{name}: system busy, saved {accepted}/{count} clean samples.");
                return 2;
            }
        }
        return 0;
    }

    sealed class Runner : IDisposable
    {
        public readonly Process Child;
        public Runner(string assembly, string name)
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (string arg in new[] { Path.GetFullPath(assembly), "--benchmark-worker", name }) start.ArgumentList.Add(arg);
            Child = Process.Start(start)!;
            if (Child.StandardOutput.ReadLine() != "ready") throw new IOException("Benchmark setup failed: " + name);
        }
        public void Dispose()
        {
            Child.StandardInput.Close();
            Child.WaitForExit();
            using (Child) if (Child.ExitCode != 0) throw new IOException("Benchmark cleanup failed.");
        }
    }

    public static int Worker(string name)
    {
        using var directory = new TestDirectory("Benchmark-");
        bool stress = name == "install-alloc";
        var fixture = new BenchmarkFixture(directory.Root, stress ? "install" : name, stress);
        fixture.Initialize();
        Console.WriteLine("ready");
        while (Console.ReadLine() == "run")
        {
            fixture.Prepare();
            var row = Measure(fixture, name is "six" or "six-large" or "partial" ? new DriveInfo(Native.VolumeRoot(directory.Root)) : null);
            fixture.Validate(row);
            Console.WriteLine(JsonSerializer.Serialize(row));
        }
        return 0;
    }

    static Dictionary<string, double> Measure(BenchmarkFixture fixture, DriveInfo? disk)
    {
        using var process = Process.GetCurrentProcess();
        using var stop = new ManualResetEventSlim();
        long initial = disk?.AvailableFreeSpace ?? 0, minimum = initial, free = initial;
        long working = 0;
        int handles = 0;
        void Sample()
        {
            if (disk != null)
            {
                free = disk.AvailableFreeSpace;
                minimum = Math.Min(minimum, free);
            }
            process.Refresh();
            working = Math.Max(working, process.WorkingSet64);
            handles = Math.Max(handles, process.HandleCount);
        }
        if (!fixture.Soak) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        var monitor = new Thread(() => { while (!stop.Wait(20)) Sample(); }) { IsBackground = true };
        Sample();
        int[] gc;
        long allocated;
        ulong[] before, after;
        OperationMetrics metrics;
        Stopwatch watch;
        monitor.Start();
        try
        {
            gc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
            allocated = GC.GetTotalAllocatedBytes(true);
            before = Io();
            using var measurement = metrics = OperationMetrics.Start();
            watch = Stopwatch.StartNew();
            fixture.Execute().GetAwaiter().GetResult();
            watch.Stop();
            metrics.Next("end");
            after = Io();
        }
        finally { stop.Set(); monitor.Join(); }
        Sample();
        var result = new Dictionary<string, double>
        {
            ["writeOps"] = after[1] - before[1], ["ms"] = watch.Elapsed.TotalMilliseconds, ["readBytes"] = after[3] - before[3], ["writeBytes"] = after[4] - before[4],
            ["nativeOpens"] = metrics.NativeOpens, ["metadataQueries"] = metrics.MetadataQueries,
            ["directoryScans"] = metrics.DirectoryScans, ["sqlReads"] = metrics.SqlReads,
            ["flushCount"] = metrics.FlushCount, ["flushMs"] = metrics.FlushTicks * 1000d / Stopwatch.Frequency,
            ["transactionFlushMs"] = metrics.TransactionFlushMs, ["sqlCommits"] = metrics.SqlCommits,
            ["sqlCommitMs"] = metrics.CommitTicks * 1000d / Stopwatch.Frequency,
            ["journalFlushMs"] = metrics.JournalFlushTicks * 1000d / Stopwatch.Frequency,
            ["checkpointWaitMs"] = metrics.CheckpointWaitTicks * 1000d / Stopwatch.Frequency, ["durableJsonBytes"] = metrics.DurableJsonBytes,
            ["hashBytes"] = metrics.HashBytes, ["aliasBytes"] = metrics.AliasBytes, ["skipped"] = metrics.Skipped, ["lookups"] = metrics.Lookups,
            ["rebuildBytes"] = metrics.RebuildBytes, ["provenGroups"] = metrics.ProvenGroups,
            ["allocated"] = GC.GetTotalAllocatedBytes(true) - allocated, ["workingSet"] = working, ["handles"] = handles,
            ["payloadPeak"] = metrics.PeakPayload, ["ioPeak"] = metrics.PeakTasks, ["queuePeak"] = metrics.PeakQueue
        };
        if (disk != null)
        {
            result["diskPeakBytes"] = initial - minimum;
            result["diskNetBytes"] = initial - free;
            result["diskTemporaryBytes"] = Math.Min(initial, free) - minimum;
        }
        for (int i = 0; i < 3; i++) result["gc" + i] = GC.CollectionCount(i) - gc[i];
        foreach (var stage in metrics.Stages) result[stage.Key + "Ms"] = stage.Value;
        if (result.TryGetValue("transactionMs", out double plan)) result["planMs"] = plan;
        return result;
    }
}
