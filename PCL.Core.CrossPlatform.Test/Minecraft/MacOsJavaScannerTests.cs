using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.Java.Scanner;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class MacOsJavaScannerTests
{
    [TestMethod]
    public void Scan_SimulatedMacOsJdkTree_ShouldDiscoverAllStandardAndManagerPathsWithoutDuplicates()
    {
        using var fixture = new MacOsJdkTreeFixture();
        var homeDir = Path.Combine(fixture.RootDir, "Users", "tester");
        var results = new List<string>();

        var scanner = new MacOsJavaScanner(
            fixture.RootDir,
            homeDir,
            fixture.PathDir,
            includePathScanner: true,
            bypassPlatformCheck: true);
        scanner.Scan(results);

        var expectedPaths = new[]
        {
            fixture.Zulu21JavaPath,
            fixture.Temurin17JavaPath,
            fixture.HomebrewOpenJdk21JavaPath,
            fixture.IntelHomebrewOpenJdk17JavaPath,
            fixture.SdkmanJavaPath,
            fixture.AsdfJavaPath,
            fixture.MiseJavaPath,
            fixture.PathJavaPath
        }.Select(Path.GetFullPath).ToArray();

        foreach (var expected in expectedPaths)
            Assert.IsTrue(results.Contains(expected, StringComparer.OrdinalIgnoreCase), $"未扫描到路径：{expected}");

        Assert.AreEqual(results.Distinct(StringComparer.OrdinalIgnoreCase).Count(), results.Count);

        // 二次扫描传入同一集合不应产生重复项
        scanner.Scan(results);
        Assert.AreEqual(expectedPaths.Length, results.Count);
    }

    [TestMethod]
    public void Scan_PlatformGuardEnabled_ShouldBeEmptyOnNonTargetOs()
    {
        if (!OperatingSystem.IsMacOS())
        {
            var results = new List<string>();
            new MacOsJavaScanner().Scan(results);
            Assert.IsEmpty(results);
        }

        if (OperatingSystem.IsWindows())
        {
            var results = new List<string>();
            new UnixPathJavaScanner().Scan(results);
            Assert.IsEmpty(results);
        }
    }

    [TestMethod]
    public void UnixPathScanner_ShouldParseMultiplePathEntriesAndDeduplicate()
    {
        using var fixture = new MacOsJdkTreeFixture();
        var bin1 = Path.GetDirectoryName(fixture.Zulu21JavaPath)!;
        var bin2 = Path.GetDirectoryName(fixture.PathJavaPath)!;
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        var pathVar = $"{bin1}{sep}{bin2}{sep}{bin1}{sep}/non-existent-dir";

        var results = new List<string>();
        new UnixPathJavaScanner(pathVar, bypassPlatformCheck: true).Scan(results);

        Assert.HasCount(2, results);
        Assert.IsTrue(results.Contains(Path.GetFullPath(fixture.Zulu21JavaPath), StringComparer.OrdinalIgnoreCase));
        Assert.IsTrue(results.Contains(Path.GetFullPath(fixture.PathJavaPath), StringComparer.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void SplitPathEntries_ShouldHandlePosixColonsWithoutMisdetectingDriveLetters()
    {
        var posix = UnixPathJavaScanner.SplitPathEntries("/var/folders/xx/bin:/opt/homebrew/bin:/usr/bin");
        CollectionAssert.AreEqual(new[] { "/var/folders/xx/bin", "/opt/homebrew/bin", "/usr/bin" }, posix);

        var relativePosix = UnixPathJavaScanner.SplitPathEntries("relative/bin:/usr/local/bin");
        CollectionAssert.AreEqual(new[] { "relative/bin", "/usr/local/bin" }, relativePosix);

        var singleWin = UnixPathJavaScanner.SplitPathEntries(@"C:\Temp\jdk\bin");
        CollectionAssert.AreEqual(new[] { @"C:\Temp\jdk\bin" }, singleWin);

        var multiWin = UnixPathJavaScanner.SplitPathEntries(@"C:\Temp\a\bin;D:\Temp\b\bin");
        CollectionAssert.AreEqual(new[] { @"C:\Temp\a\bin", @"D:\Temp\b\bin" }, multiWin);
    }
}
