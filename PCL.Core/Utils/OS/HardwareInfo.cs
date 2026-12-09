using System;
using System.Collections.Generic;
#if WINDOWS
using System.Management;
#else
using System.Diagnostics;
using System.IO;
#endif
using PCL.Core.Logging;

namespace PCL.Core.Utils.OS;

public static class HardwareInfo
{
    private static readonly object _Lock = new();
    
    /// <summary>
    /// 系统 CPU 信息
    /// </summary>
    public static string CPUName = "Unknown";

    /// <summary>
    /// 系统 GPU 信息
    /// </summary>
    public static IReadOnlyList<GPUInfo> GPUs { get; private set; } = [];

    /// <summary>
    /// 已安装物理内存大小，单位 MiB
    /// </summary>
    public static long SystemMemorySize = (long)(GetPhysicalMemoryBytes().Total / 1024 / 1024);

    public readonly record struct GPUInfo(string Name, string DriverVersion, long Memory);

    /// <summary>
    /// 获取系统总物理内存与可用物理内存字节数。
    /// </summary>
    public static (ulong Total, ulong Available) GetPhysicalMemoryBytes()
    {
#if WINDOWS
        return KernelInterop.GetPhysicalMemoryBytes();
#else
        var gcInfo = GC.GetGCMemoryInfo();
        var fallbackTotal = gcInfo.TotalAvailableMemoryBytes > 0
            ? (ulong)gcInfo.TotalAvailableMemoryBytes
            : 0UL;

        if (OperatingSystem.IsLinux())
        {
            if (_TryReadLinuxMemInfo(out var total, out var available))
                return (total, available);
        }
        else if (OperatingSystem.IsMacOS())
        {
            var sysctlOutput = _TryRunCommand("sysctl", "-n hw.memsize");
            if (ulong.TryParse(sysctlOutput, out var total) && total > 0)
                return (total, fallbackTotal > 0 && fallbackTotal <= total ? fallbackTotal : total);
        }

        return (fallbackTotal, fallbackTotal);
#endif
    }

    /// <summary>
    /// 获取系统信息，例如 CPU 与 GPU，并存储到 CPUName 和 GPUs
    /// </summary>
    public static void GetHardwareInfo()
    {
        var cpuName = (string?)null;
        var gpuList = new List<GPUInfo>();

#if WINDOWS
        // CPU
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\CIMV2", "SELECT * FROM Win32_Processor");
            foreach (ManagementObject queryObj in searcher.Get())
            {
                cpuName = queryObj["Name"]?.ToString()?.Trim();
                break;
            }
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "获取 CPU 信息时出错");
        }

        // GPU
        try
        {
            using var searcher =
                new ManagementObjectSearcher(@"root\CIMV2", "SELECT * FROM Win32_VideoController");
            foreach (ManagementObject queryObj in searcher.Get())
            {
                var gpuInfo = new GPUInfo
                {
                    Name = queryObj["Name"]?.ToString() ?? "",
                    DriverVersion = queryObj["DriverVersion"]?.ToString() ?? "",
                    Memory = queryObj["AdapterRAM"] is not null and not DBNull
                        ? Convert.ToInt64(queryObj["AdapterRAM"]) / (1024 * 1024)
                        : 0
                };
                gpuList.Add(gpuInfo);
            }
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "获取 GPU 信息时出错");
        }
#else
        if (OperatingSystem.IsMacOS())
        {
            cpuName = _TryRunCommand("sysctl", "-n machdep.cpu.brand_string");
            if (string.IsNullOrWhiteSpace(cpuName))
                cpuName = _TryRunCommand("sysctl", "-n hw.model");
        }
        else if (OperatingSystem.IsLinux())
        {
            cpuName = _TryReadLinuxCpuModel();
        }
#endif

        lock (_Lock)
        {
            if (!string.IsNullOrWhiteSpace(cpuName))
                CPUName = cpuName;
            if (gpuList.Count > 0)
                GPUs = gpuList;
        }
        LogWrapper.Info("已获取系统硬件信息");
    }

#if !WINDOWS
    private static string? _TryRunCommand(string fileName, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(1500);
            return string.IsNullOrWhiteSpace(output) ? null : output;
        }
        catch
        {
            return null;
        }
    }

    private static string? _TryReadLinuxCpuModel()
    {
        try
        {
            if (!File.Exists("/proc/cpuinfo")) return null;
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase))
                {
                    var colon = line.IndexOf(':');
                    if (colon >= 0) return line[(colon + 1)..].Trim();
                }
            }
        }
        catch { /* Ignore */ }
        return null;
    }

    private static bool _TryReadLinuxMemInfo(out ulong total, out ulong available)
    {
        total = 0;
        available = 0;
        try
        {
            if (!File.Exists("/proc/meminfo")) return false;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    total = _ParseKbValue(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    available = _ParseKbValue(line);
                if (total > 0 && available > 0) break;
            }
            if (available == 0) available = total;
            return total > 0;
        }
        catch
        {
            return false;
        }

        static ulong _ParseKbValue(string line)
        {
            var colon = line.IndexOf(':');
            if (colon < 0) return 0;
            var parts = line[(colon + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 && ulong.TryParse(parts[0], out var kb) ? kb * 1024 : 0;
        }
    }
#endif
}