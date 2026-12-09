using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft;
using PCL.Core.Minecraft.Java.Parser;
using PCL.Core.Minecraft.Java.Scanner;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class JavaServiceIntegrationTests
{
    [TestMethod]
    public async Task JavaManager_WithMacOsScannerAndMachOParser_ShouldScanAndResolveUnixJava()
    {
        using var fixture = new MacOsJdkTreeFixture();
        var homeDir = Path.Combine(fixture.RootDir, "Users", "tester");

        var manager = new JavaManager(
            new MachOHeaderParser(),
            [
                new MacOsJavaScanner(fixture.RootDir, homeDir, fixture.PathDir, includePathScanner: true, bypassPlatformCheck: true)
            ]);

        await manager.ScanJavaAsync(force: true);
        var list = manager.GetSortedJavaList();

        Assert.IsGreaterThanOrEqualTo(7, list.Count);
        Assert.IsTrue(manager.Exist(fixture.Zulu21JavaPath));

        var zuluEntry = list.Find(e => string.Equals(
            Path.GetFullPath(manager.GetJavaExecutablePath(e.Installation)),
            Path.GetFullPath(fixture.Zulu21JavaPath),
            StringComparison.OrdinalIgnoreCase));
        Assert.IsNotNull(zuluEntry);
        Assert.IsTrue(manager.IsInstallationAvailable(zuluEntry.Installation));
        Assert.IsTrue(zuluEntry.IsEnabled);

        var suitable = await manager.SelectSuitableJavaAsync(new Version(1, 17, 0), new Version(21, 99, 0));
        Assert.IsNotEmpty(suitable);
    }

    [TestMethod]
    public void JavaService_CreatePlatformManager_ShouldCreateBothTargetsSafely()
    {
        var macManager = JavaService.CreatePlatformManager(isWindows: false);
        Assert.IsNotNull(macManager);

        var winManager = JavaService.CreatePlatformManager(isWindows: true);
        Assert.IsNotNull(winManager);
    }
}
