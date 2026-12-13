using System.Runtime.InteropServices;
namespace HoYoShared.Core;

internal sealed class MemoryPolicy(Func<long>? available = null)
{
    readonly object gate = new();
    long refreshed;
    long free;
    public long Available
    {
        get { lock (gate) { if (Environment.TickCount64 - refreshed > 1000 || refreshed == 0) { free = Math.Max(0, (available ?? Native.AvailableMemory)()); refreshed = Environment.TickCount64; } return free; } }
    }
    public int HotBytes => (int)Math.Clamp(Available / 16, 16L << 20, 256L << 20);
    public const int MaximumPayload = 512 << 20;
    public int PayloadBytes => (int)Math.Clamp(Available / 12, 128L << 20, MaximumPayload);
    public int Network => Available < (1L << 30) ? 4 : 16;
    public int Decode => Math.Min(Environment.ProcessorCount, Available switch
    {
        < (1L << 30) => 1, < (4L << 30) => 2, _ => 8
    });
    public int WindowBytes => Available < (1L << 30) ? 256 << 10 : 1 << 20;
    public int Files => Available < (1L << 30) ? 2 : 4;
}
public static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus { public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    internal static long AvailableMemory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? (long)Math.Min(status.AvailablePhysical, (ulong)long.MaxValue) : 256L << 20;
    }
}
