using System;
using System.Collections.Generic;
using System.Management;
using PCL.Core.Logging;

namespace PCL.Core.Utils.OS;

public static class HardwareInfo
{
    private static readonly object _Lock = new();
    private static volatile bool _initialized;
    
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
    public static long SystemMemorySize = (long)KernelInterop.GetPhysicalMemoryBytes().Total / 1024 / 1024;

    public readonly record struct GPUInfo(string Name, string DriverVersion, long Memory);

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_Lock)
        {
            if (_initialized) return;
            GetHardwareInfo();
        }
    }

    /// <summary>
    /// 获取系统信息，例如 CPU 与 GPU，并存储到 CPUName 和 GPUs
    /// </summary>
    public static void GetHardwareInfo()
    {
        // CPU
        var cpuName = (string?)null;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\CIMV2", "SELECT Name FROM Win32_Processor");
            using var results = searcher.Get();
            foreach (ManagementObject queryObj in results)
            {
                using (queryObj)
                    cpuName = queryObj["Name"]?.ToString()?.Trim();
                break;
            }
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "获取 CPU 信息时出错");
        }

        // GPU
        var gpuList = new List<GPUInfo>();
        try
        {
            using var searcher =
                new ManagementObjectSearcher(@"root\CIMV2", "SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController");
            using var results = searcher.Get();
            foreach (ManagementObject queryObj in results)
            {
                using (queryObj)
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
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "获取 GPU 信息时出错");
        }

        lock (_Lock)
        {
            if (cpuName is not null)
                CPUName = cpuName;
            if (gpuList.Count > 0)
                GPUs = gpuList;
            _initialized = true;
        }
        LogWrapper.Info("已获取系统硬件信息");
    }
}