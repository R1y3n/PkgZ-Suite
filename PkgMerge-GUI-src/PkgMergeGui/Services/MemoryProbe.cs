#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PkgMergeGui.Services;

/// <summary>Reads total and currently available physical memory of the computer in a cross-platform way.</summary>
internal static class MemoryProbe
{
    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    public static bool TryRead(out long total, out long available)
    {
        total = 0; available = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref m)) { total = (long)m.ullTotalPhys; available = (long)m.ullAvailPhys; return total > 0; }
            }
            else if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
            {
                long t = 0, a = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:")) t = Kb(line);
                    else if (line.StartsWith("MemAvailable:")) a = Kb(line);
                    if (t > 0 && a > 0) break;
                }
                if (t > 0) { total = t; available = a; return true; }
            }
            // Fallback (macOS and others): what the runtime knows about the machine.
            var gc = GC.GetGCMemoryInfo();
            total = gc.TotalAvailableMemoryBytes;
            available = Math.Max(0, total - gc.MemoryLoadBytes);
            return total > 0;
        }
        catch { return false; }
    }

    static long Kb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out var kb) ? kb * 1024 : 0;
    }
}
