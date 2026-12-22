using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using HoYoShared.Core;
using Microsoft.Win32.SafeHandles;

// Sample from the coordinator so monitoring doesn't inflate worker allocations or I/O.
internal sealed class BenchmarkLoad : IDisposable
{
    const int DiskLimit = 25;
    readonly SafeFileHandle volume = Native.OpenVolume(Native.VolumeRoot(Path.GetTempPath()));
    readonly long[] counters = new long[11];
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool DeviceIoControl(SafeFileHandle handle, uint code,
        nint input, int size, [Out] long[] output, int length, out int returned, nint overlapped);

    (long Total, long Idle, long Time, long DiskIdle) Read(Process? worker = null)
    {
        // IOCTL_DISK_PERFORMANCE: IdleTime and QueryTime are in 100 ns units.
        if (volume.IsInvalid || !DeviceIoControl(volume, 0x70020, 0, 0, counters, counters.Length * sizeof(long), out int bytes, 0)
            || bytes < 64 || !GetSystemTimes(out long idle, out long kernel, out long user))
            throw new IOException("Cannot monitor CPU or temporary volume activity.");
        // The worker's own CPU time isn't external load.
        return (kernel + user, idle + (worker?.TotalProcessorTime.Ticks ?? 0), counters[7], counters[4]);
    }

    static int Flags(double cpu, double disk, long freeMiB) =>
        (cpu >= 20 ? 1 : 0) | (disk >= DiskLimit ? 2 : 0) | (freeMiB < 1024 ? 4 : 0);

    static double Busy(long total, long idle) => total <= 0 ? 0 : Math.Clamp(100d * (total - idle) / total, 0, 100);

    public bool WaitForIdle()
    {
        var start = Stopwatch.StartNew();
        var last = Read();
        while (true)
        {
            Thread.Sleep(250);
            var now = Read();
            double cpu = Busy(now.Total - last.Total, now.Idle - last.Idle);
            double disk = Busy(now.Time - last.Time, now.DiskIdle - last.DiskIdle);
            long free = Native.AvailableMemory() >> 20;
            if (Flags(cpu, disk, free) == 0) return true;
            if (start.Elapsed.TotalSeconds >= 60)
            {
                Console.Error.WriteLine("Timed out waiting for an idle system.");
                return false;
            }
            if (start.ElapsedMilliseconds < 500)
                Console.Error.WriteLine($"Benchmark paused: CPU {cpu:F1}%, disk {disk:F1}%, free {free} MiB.");
            last = now;
        }
    }

    public Dictionary<string, double> Sample(Process worker)
    {
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long free = Native.AvailableMemory() >> 20;
        double cpu = 0, disk = 0, after = 0;
        var last = Read(worker);
        worker.StandardInput.WriteLine("run");
        var response = worker.StandardOutput.ReadLineAsync();
        bool done;
        do
        {
            done = response.Wait(500);
            var now = Read(worker);
            cpu = Math.Max(cpu, Busy(now.Total - last.Total, now.Idle - last.Idle));
            disk = Math.Max(disk, Busy(now.Time - last.Time, now.DiskIdle - last.DiskIdle));
            free = Math.Min(free, Native.AvailableMemory() >> 20);
            last = now;
        } while (!done);
        // The worker can saturate the volume itself. Require activity after it has stopped as well.
        if (disk >= DiskLimit)
        {
            Thread.Sleep(250);
            var now = Read();
            after = Busy(now.Time - last.Time, now.DiskIdle - last.DiskIdle);
        }
        var row = JsonSerializer.Deserialize<Dictionary<string, double>>(response.Result ?? throw new IOException("Benchmark worker stopped."))!;
        row["utcMs"] = utc;
        row["externalCpuPct"] = cpu;
        row["diskBusyPct"] = disk;
        row["diskAfterPct"] = after;
        row["suspectedDisk"] = disk >= DiskLimit && after < DiskLimit ? 1 : 0;
        row["minFreeMiB"] = free;
        row["interference"] = Flags(cpu, after, free);
        return row;
    }

    public void Dispose() => volume.Dispose();
}
