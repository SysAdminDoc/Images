using System.Runtime.InteropServices;

namespace Images.Benchmarks;

/// <summary>
/// What the rest of the machine was doing just before a run: available memory, commit headroom
/// and how busy the processors were over a short sample. The benchmark is idle while it samples.
/// </summary>
internal sealed record Load(long AvailableMb, long CommitHeadroomMb, double CpuBusyPercent)
{
    public static Load Take(int sampleMs)
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory))
            throw new InvalidOperationException("GlobalMemoryStatusEx failed.");

        var busy = double.NaN;
        if (sampleMs > 0 && GetSystemTimes(out var idle0, out var kernel0, out var user0))
        {
            Thread.Sleep(sampleMs);
            if (GetSystemTimes(out var idle1, out var kernel1, out var user1))
            {
                // Kernel time includes idle time.
                var total = (kernel1 - kernel0) + (user1 - user0);
                busy = total <= 0 ? 0 : 100.0 * (total - (idle1 - idle0)) / total;
            }
        }

        return new Load(
            (long)(memory.AvailablePhysical / (1024 * 1024)),
            (long)(memory.AvailablePageFile / (1024 * 1024)),
            busy);
    }

    public override string ToString()
        => $"available {AvailableMb} MB, commit headroom {CommitHeadroomMb} MB" +
           (double.IsNaN(CpuBusyPercent) ? "" : $", busy CPU {CpuBusyPercent:F0}%");

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
