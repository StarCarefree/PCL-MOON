using System;
using System.Collections.Generic;
using System.IO;

namespace PCL.Core.Minecraft.Java.Scanner;

public class MacOsJavaScanner : IJavaScanner
{
    private readonly string? _customSystemRoot;
    private readonly string? _customHomeDirectory;
    private readonly string? _customPathEnvironment;
    private readonly bool _includePathScanner;
    private readonly bool _bypassPlatformCheck;

    public MacOsJavaScanner()
    {
        _includePathScanner = true;
    }

    public MacOsJavaScanner(
        string systemRoot,
        string? homeDirectory = null,
        string? pathEnvironment = null,
        bool includePathScanner = true,
        bool bypassPlatformCheck = true)
    {
        _customSystemRoot = systemRoot;
        _customHomeDirectory = homeDirectory;
        _customPathEnvironment = pathEnvironment;
        _includePathScanner = includePathScanner;
        _bypassPlatformCheck = bypassPlatformCheck;
    }

    public void Scan(ICollection<string> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        if (!_bypassPlatformCheck && !OperatingSystem.IsMacOS())
            return;

        var systemRoot = _customSystemRoot ?? "/";
        var homeDir = _customHomeDirectory ?? (OperatingSystem.IsMacOS()
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : null);

        var seen = new HashSet<string>(results, StringComparer.OrdinalIgnoreCase);

        void AddIfExists(string candidatePath)
        {
            try
            {
                if (!File.Exists(candidatePath))
                    return;

                var fullPath = Path.GetFullPath(candidatePath);
                if (seen.Add(fullPath))
                    results.Add(fullPath);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
            {
            }
        }

        // /Library/Java/JavaVirtualMachines/*/Contents/Home/bin/java
        ScanChildLayouts(
            CombineRelative(systemRoot, "Library", "Java", "JavaVirtualMachines"),
            dir => Path.Combine(dir, "Contents", "Home", "bin", "java"),
            AddIfExists);

        // /Library/Internet Plug-Ins/JavaAppletPlugin.plugin/Contents/Home/bin/java
        AddIfExists(CombineRelative(
            systemRoot,
            "Library", "Internet Plug-Ins", "JavaAppletPlugin.plugin", "Contents", "Home", "bin", "java"));

        // Homebrew OpenJDK (Apple Silicon & Intel)
        ScanPatternedChildren(
            CombineRelative(systemRoot, "opt", "homebrew", "opt"),
            "openjdk*",
            dir =>
            {
                AddIfExists(Path.Combine(dir, "libexec", "openjdk.jdk", "Contents", "Home", "bin", "java"));
                AddIfExists(Path.Combine(dir, "bin", "java"));
            });

        ScanPatternedChildren(
            CombineRelative(systemRoot, "usr", "local", "opt"),
            "openjdk*",
            dir =>
            {
                AddIfExists(Path.Combine(dir, "libexec", "openjdk.jdk", "Contents", "Home", "bin", "java"));
                AddIfExists(Path.Combine(dir, "bin", "java"));
            });

        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            // ~/Library/Java/JavaVirtualMachines/*/Contents/Home/bin/java
            ScanChildLayouts(
                CombineRelative(homeDir, "Library", "Java", "JavaVirtualMachines"),
                dir => Path.Combine(dir, "Contents", "Home", "bin", "java"),
                AddIfExists);

            // SDKMAN: ~/.sdkman/candidates/java/*/bin/java
            ScanChildLayouts(
                CombineRelative(homeDir, ".sdkman", "candidates", "java"),
                dir =>
                {
                    AddIfExists(Path.Combine(dir, "bin", "java"));
                    return Path.Combine(dir, "Contents", "Home", "bin", "java");
                },
                AddIfExists,
                skipSymlinkCurrent: true);

            // asdf: ~/.asdf/installs/java/*/bin/java
            ScanChildLayouts(
                CombineRelative(homeDir, ".asdf", "installs", "java"),
                dir =>
                {
                    AddIfExists(Path.Combine(dir, "bin", "java"));
                    return Path.Combine(dir, "Contents", "Home", "bin", "java");
                },
                AddIfExists);

            // mise: ~/.local/share/mise/installs/java/*/bin/java 与 ~/Library/Application Support/mise/installs/java/*/bin/java
            foreach (var miseBase in new[]
                     {
                         CombineRelative(homeDir, ".local", "share", "mise", "installs", "java"),
                         CombineRelative(homeDir, "Library", "Application Support", "mise", "installs", "java")
                     })
            {
                ScanChildLayouts(
                    miseBase,
                    dir =>
                    {
                        AddIfExists(Path.Combine(dir, "bin", "java"));
                        return Path.Combine(dir, "Contents", "Home", "bin", "java");
                    },
                    AddIfExists);
            }
        }

        if (_includePathScanner)
        {
            var pathVar = _customPathEnvironment ?? (OperatingSystem.IsMacOS() ? Environment.GetEnvironmentVariable("PATH") : null);
            if (!string.IsNullOrWhiteSpace(pathVar))
                UnixPathJavaScanner.ScanPathString(pathVar, results);
        }
    }

    private static void ScanChildLayouts(
        string parentDir,
        Func<string, string> resolveCandidate,
        Action<string> addIfExists,
        bool skipSymlinkCurrent = false)
    {
        if (!Directory.Exists(parentDir))
            return;

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(parentDir))
            {
                if (skipSymlinkCurrent &&
                    string.Equals(Path.GetFileName(subDir), "current", StringComparison.OrdinalIgnoreCase) &&
                    new DirectoryInfo(subDir).LinkTarget is not null)
                    continue;

                addIfExists(resolveCandidate(subDir));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
        }
    }

    private static void ScanPatternedChildren(string parentDir, string searchPattern, Action<string> onMatch)
    {
        if (!Directory.Exists(parentDir))
            return;

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(parentDir, searchPattern))
                onMatch(subDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
        }
    }

    private static string CombineRelative(string root, params string[] segments)
    {
        var current = root;
        foreach (var segment in segments)
            current = Path.Combine(current, segment);
        return current;
    }
}
