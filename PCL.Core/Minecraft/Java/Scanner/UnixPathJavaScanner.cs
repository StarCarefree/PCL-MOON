using System;
using System.Collections.Generic;
using System.IO;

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

    internal static string[] SplitPathEntries(string pathVariable)
    {
        if (pathVariable.Contains(';'))
            return pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries);

        // 仅当整条路径以单盘符（如 C:\...）开头时视作单条 Windows 路径，避免误把 POSIX PATH 中的 "bin:/var" 当盘符。
        var trimmed = pathVariable.Trim().Trim('"');
        if (trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] is '\\' or '/')
            return [trimmed];

        return pathVariable.Split(':', StringSplitOptions.RemoveEmptyEntries);
    }
}
