using System.Runtime.InteropServices;

namespace CocAutoplay.Core;

public readonly record struct MemorySnapshot(
    long TotalPhysicalMb,
    long AvailablePhysicalMb,
    int MemoryLoadPercent)
{
    public bool IsKnown => TotalPhysicalMb > 0;
    public double TotalGb => TotalPhysicalMb / 1024.0;
    public double AvailableGb => AvailablePhysicalMb / 1024.0;
    public double UsedGb => Math.Max(0.0, (TotalPhysicalMb - AvailablePhysicalMb) / 1024.0);
    public bool HasHeadroom(long minFreeMb) => !IsKnown || AvailablePhysicalMb >= minFreeMb;
}

public interface IMemoryProbe
{
    MemorySnapshot Capture();
}

/// <summary>
/// Lightweight zero-allocation Windows physical RAM probe using <c>GlobalMemoryStatusEx</c>
/// (zero unsafe code). Falls back to GC memory info on non-Windows hosts.
/// </summary>
public sealed class SystemMemoryProbe : IMemoryProbe
{
    public static SystemMemoryProbe Instance { get; } = new();

    public MemorySnapshot Capture()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                var totalMb = (long)(status.ullTotalPhys / (1024UL * 1024UL));
                var availMb = (long)(status.ullAvailPhys / (1024UL * 1024UL));
                return new MemorySnapshot(totalMb, availMb, (int)status.dwMemoryLoad);
            }
        }

        var gcInfo = GC.GetGCMemoryInfo();
        if (gcInfo.TotalAvailableMemoryBytes > 0)
        {
            var totalMb = gcInfo.TotalAvailableMemoryBytes / (1024L * 1024L);
            return new MemorySnapshot(totalMb, totalMb / 2, 0);
        }

        return new MemorySnapshot(0, 0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
