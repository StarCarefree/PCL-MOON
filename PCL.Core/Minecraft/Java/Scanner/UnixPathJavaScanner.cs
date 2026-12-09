using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.Java.Scanner;

public class UnixPathJavaScanner : IJavaScanner
{
    private readonly string? _customPathVariable;
    private readonly bool _bypassPlatformCheck;

    public UnixPathJavaScanner()
    {
    }

    public UnixPathJavaScanner(string? pathVariable, bool bypassPlatformCheck = true)
    {
        _customPathVariable = pathVariable;
        _bypassPlatformCheck = bypassPlatformCheck;
    }

    public void Scan(ICollection<string> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        if (!_bypassPlatformCheck && OperatingSystem.IsWindows())
            return;

        var pathVar = _customPathVariable ?? Environment.GetEnvironmentVariable("PATH");
        ScanPathString(pathVar, results);
    }

    public static void ScanPathString(string? pathVariable, ICollection<string> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        if (string.IsNullOrWhiteSpace(pathVariable))
            return;

        var seen = new HashSet<string>(results, OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var rawDir in SplitPathEntries(pathVariable))
        {
            var dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
                continue;

            try
            {
                if (!Directory.Exists(dir))
                    continue;

                var javaBinary = Path.Combine(dir, "java");
                if (File.Exists(javaBinary))
                {
                    var fullPath = Path.GetFullPath(javaBinary);
                    if (seen.Add(fullPath))
                        results.Add(fullPath);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
            {
            }
        }
    }

    private static string[] SplitPathEntries(string pathVariable)
    {
        if (pathVariable.Contains(';'))
            return pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries);

        // Windows 下单测目录可能带盘符（如 C:\...），不能按冒号盲切。
        if (Regex.IsMatch(pathVariable, @"[A-Za-z]:[/\\]"))
            return [pathVariable];

        return pathVariable.Split(':', StringSplitOptions.RemoveEmptyEntries);
    }
}
