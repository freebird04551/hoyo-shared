using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using HoYoShared.Core;

internal static class Benchmark
{
    static readonly string[] Daily = ["unchanged", "check", "fallback", "delta1"];
    static readonly string[] Other = ["delta10", "install", "install-alloc", "patch", "three", "six", "ram512", "ram2048", "ram8192", "catalog", "cancel", "stall", "kill", "reorder", "gap"];
    static readonly string[] Extended = ["verify", "large", "deltaLarge", "runtime", "mixed", "broken", "independent", "private", "soak", "adopt", "resume"];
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
            if (!Daily.Contains(name) && !Other.Contains(name) && !Extended.Contains(name)) throw new ArgumentException("Unknown case " + name);
            int count = args.Length > 2 && args[2] != "auto" ? int.Parse(args[2]) : name == "soak" ? 100 : Daily.Contains(name) ? 30 : 10;
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(args));
            var runs = new List<Dictionary<string, double>>();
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
                early?.Sample();
                control = baseline?.Sample();
                late?.Sample();
            }
            if (name is "reorder" or "gap" && control != null && !control.ContainsKey("seekPenalty"))
                throw new InvalidDataException("Both test runners must use the same out-of-order workload.");
            if (name == "verify" && control != null && control["hashBytes"] != 10002 * 256)
                throw new InvalidDataException("Both runners must support the full verification workload.");
            if (Extended.Contains(name) && control != null && (!control.ContainsKey("runtimeScans") || name == "private" && !control.ContainsKey("privateReplaced")))
                throw new InvalidDataException("Extended workloads require the instrumented baseline.");
            const int seed = 20261220;
            var random = new Random(seed);
            bool[] order = [];
            for (int i = 1; i <= count; i++)
            {
                // Complement pairs two apart so each worker visits all four time slots.
                int slot = (i - 1) % 4;
                if (slot == 0)
                {
                    bool a = i == 1 || random.Next(2) == 0;
                    bool b = count - i == 1 ? !a : random.Next(2) == 0;
                    order = [a, b, !a, !b];
                }
                void Collect(Runner runner, int version)
                {
                    var row = runner.Sample();
                    row["candidate"] = version;
                    row["sample"] = i;
                    row["position"] = baseline == null ? 1 : runs.Count % 2 + 1;
                    runs.Add(row);
                }
                bool baselineFirst = order[slot] != reverse;
                if (baselineFirst && baseline != null) Collect(baseline, 0);
                Collect(candidate, 1);
                if (!baselineFirst && baseline != null) Collect(baseline, 0);
                Console.WriteLine($"{name} {i}/{count}: {string.Join(" / ", runs.TakeLast(baseline == null ? 1 : 2).OrderBy(r => r["candidate"]).Select(r => r["ms"].ToString("F2")))} ms");
            }
            var columns = runs.SelectMany(r => r.Keys).Distinct().ToArray();
            string file = Path.Combine(output, name);
            File.WriteAllLines(file + ".csv", runs.Select(r => string.Join(',', columns.Select(c => r.GetValueOrDefault(c)))).Prepend(string.Join(',', columns)));
            var summary = runs.GroupBy(r => r["candidate"]).Select(group =>
            {
                double[] ms = group.Select(r => r["ms"]).Order().ToArray();
                return new { candidate = group.Key, count, median = (ms[count / 2] + ms[(count - 1) / 2]) / 2, p95 = ms[(int)Math.Ceiling(count * .95) - 1] };
            });
            bool sameVersion = baseline != null && Path.GetFullPath(args[3]).Equals(current, StringComparison.OrdinalIgnoreCase);
            Json.Write(file + ".json", new { name, seed, reverse, sameVersion, warmups, summary, runs });
        }
        return 0;
    }

    sealed class Runner : IDisposable
    {
        readonly Process child;
        public Runner(string assembly, string name)
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (string arg in new[] { Path.GetFullPath(assembly), "--benchmark-worker", name }) start.ArgumentList.Add(arg);
            child = Process.Start(start)!;
            if (child.StandardOutput.ReadLine() != "ready") throw new IOException("Benchmark setup failed: " + name);
        }
        public Dictionary<string, double> Sample()
        {
            child.StandardInput.WriteLine("run");
            return JsonSerializer.Deserialize<Dictionary<string, double>>(child.StandardOutput.ReadLine() ?? throw new IOException("Benchmark worker stopped."))!;
        }
        public void Dispose()
        {
            child.StandardInput.Close();
            child.WaitForExit();
            using (child) if (child.ExitCode != 0) throw new IOException("Benchmark cleanup failed.");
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
            var row = Measure(fixture);
            fixture.Validate(row);
            Console.WriteLine(JsonSerializer.Serialize(row));
        }
        return 0;
    }

    static Dictionary<string, double> Measure(BenchmarkFixture fixture)
    {
        using var process = Process.GetCurrentProcess();
        using var stop = new ManualResetEventSlim();
        long working = 0;
        int handles = 0;
        void Sample()
        {
            process.Refresh();
            working = Math.Max(working, process.WorkingSet64);
            handles = Math.Max(handles, process.HandleCount);
        }
        if (!fixture.Soak) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        var monitor = new Thread(() => { while (!stop.Wait(20)) Sample(); }) { IsBackground = true };
        Sample();
        monitor.Start();
        try
        {
            int[] gc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
            long allocated = GC.GetTotalAllocatedBytes(true);
            ulong[] before = Io();
            var metrics = OperationMetrics.Active.Value = new();
            var watch = Stopwatch.StartNew();
            fixture.Execute().GetAwaiter().GetResult();
            watch.Stop();
            metrics.Next("end");
            ulong[] after = Io();
            stop.Set();
            monitor.Join();
            Sample();
            var result = new Dictionary<string, double>
            {
                ["writeOps"] = after[1] - before[1], ["ms"] = watch.Elapsed.TotalMilliseconds, ["readBytes"] = after[3] - before[3], ["writeBytes"] = after[4] - before[4],
                ["nativeOpens"] = metrics.NativeOpens, ["metadataQueries"] = metrics.MetadataQueries,
                ["directoryScans"] = metrics.DirectoryScans, ["runtimeScans"] = metrics.RuntimeScans, ["sqlReads"] = metrics.SqlReads,
                ["flushCount"] = metrics.FlushCount, ["flushMs"] = metrics.FlushTicks * 1000d / Stopwatch.Frequency,
                ["transactionFlushMs"] = metrics.TransactionFlushMs, ["sqlCommits"] = metrics.SqlCommits,
                ["checkpointWaitMs"] = metrics.CheckpointWaitTicks * 1000d / Stopwatch.Frequency, ["durableJsonBytes"] = metrics.DurableJsonBytes,
                ["hashBytes"] = metrics.HashBytes, ["skipped"] = metrics.Skipped, ["lookups"] = metrics.Lookups,
                ["rebuildBytes"] = metrics.RebuildBytes, ["undoBytes"] = metrics.UndoBytes,
                ["allocated"] = GC.GetTotalAllocatedBytes(true) - allocated, ["workingSet"] = working, ["handles"] = handles,
                ["payloadPeak"] = metrics.PeakPayload, ["ioPeak"] = metrics.PeakTasks, ["queuePeak"] = metrics.PeakQueue
            };
            for (int i = 0; i < 3; i++) result["gc" + i] = GC.CollectionCount(i) - gc[i];
            foreach (var stage in metrics.Stages) result[stage.Key + "Ms"] = stage.Value;
            if (result.TryGetValue("spaceCheckMs", out double spaceCheck))
                result["planMs"] = result["transactionMs"] + result["patchPlanMs"] + result["runtimeScanMs"] + result["estimateMs"] + spaceCheck;
            return result;
        }
        finally { OperationMetrics.Active.Value = null; stop.Set(); monitor.Join(); }
    }
}
