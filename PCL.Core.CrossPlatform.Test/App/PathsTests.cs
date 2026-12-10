using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App;

namespace PCL.Core.CrossPlatform.Test.App;

[TestClass]
public class PathsTests
{
    [TestMethod]
    public void ResolveDefaultPaths_MacOsRelease_ShouldUseApplicationSupportAndCaches()
    {
        var home = "/Users/tester";
        var bundleExeDir = "/Applications/PCL-MOON.app/Contents/MacOS";
        var temp = "/var/folders/tmp";

        var resolved = Paths.ResolveDefaultPaths(
            "osx",
            home,
            bundleExeDir,
            temp,
            "/ignored/appdata",
            "/ignored/localappdata",
            isDebug: false);

        var expectedSupport = Path.Combine(home, "Library", "Application Support", "PCL-MOON");
        var expectedCaches = Path.Combine(home, "Library", "Caches", "PCL-MOON");
        Assert.AreEqual(expectedSupport, resolved.Data);
        Assert.AreEqual(expectedSupport, resolved.SharedData);
        Assert.AreEqual(expectedCaches, resolved.SharedLocalData);
        Assert.AreEqual(Path.Combine(temp, "PCL-MOON"), resolved.Temp);
        Assert.AreEqual(Path.Combine(home, "Library", "Application Support", ".PCL-MOON"), resolved.OldSharedData);
        Assert.IsFalse(resolved.Data.StartsWith(bundleExeDir));
    }

    [TestMethod]
    public void ResolveDefaultPaths_MacOsDebug_ShouldUseDebugSuffixForDataAndKeepCachesShared()
    {
        var home = "/Users/tester";
        var resolved = Paths.ResolveDefaultPaths(
            "osx",
            home,
            "/Users/tester/dev/bin/Debug",
            "/tmp",
            "/ignored",
            "/ignored",
            isDebug: true);

        var expectedSupport = Path.Combine(home, "Library", "Application Support", "PCL-MOON_Debug");
        Assert.AreEqual(expectedSupport, resolved.Data);
        Assert.AreEqual(expectedSupport, resolved.SharedData);
        Assert.AreEqual(Path.Combine(home, "Library", "Caches", "PCL-MOON"), resolved.SharedLocalData);
        Assert.AreEqual(Path.Combine("/tmp", "PCL-MOON_Debug"), resolved.Temp);
    }

    [TestMethod]
    public void ResolveDefaultPaths_Linux_ShouldRespectXdgAndDefaultFallback()
    {
        var home = "/home/tester";

        var fallback = Paths.ResolveDefaultPaths(
            "linux",
            home,
            "/opt/pcl-moon",
            "/tmp",
            "/ignored",
            "/ignored",
            isDebug: false);

        Assert.AreEqual(Path.Combine(home, ".local", "share", "PCL-MOON"), fallback.Data);
        Assert.AreEqual(Path.Combine(home, ".local", "share", "PCL-MOON"), fallback.SharedData);
        Assert.AreEqual(Path.Combine(home, ".cache", "PCL-MOON"), fallback.SharedLocalData);

        var customXdg = Paths.ResolveDefaultPaths(
            "linux",
            home,
            "/opt/pcl-moon",
            "/tmp",
            "/ignored",
            "/ignored",
            isDebug: true,
            xdgDataHome: "/mnt/data/xdg-share",
            xdgCacheHome: "/mnt/cache/xdg-cache");

        Assert.AreEqual(Path.Combine("/mnt/data/xdg-share", "PCL-MOON_Debug"), customXdg.Data);
        Assert.AreEqual(Path.Combine("/mnt/data/xdg-share", "PCL-MOON_Debug"), customXdg.SharedData);
        Assert.AreEqual(Path.Combine("/mnt/cache/xdg-cache", "PCL-MOON_Debug"), customXdg.SharedLocalData);
    }

    [TestMethod]
    public void ResolveDefaultPaths_Windows_ShouldPreserveOriginalLayout()
    {
        var exeDir = @"C:\Games\PCL";
        var appData = @"C:\Users\tester\AppData\Roaming";
        var localAppData = @"C:\Users\tester\AppData\Local";
        var temp = @"C:\Temp";

        var release = Paths.ResolveDefaultPaths("windows", @"C:\Users\tester", exeDir, temp, appData, localAppData, false);
        Assert.AreEqual(Path.Combine(exeDir, "PCL"), release.Data);
        Assert.AreEqual(Path.Combine(appData, "PCLCE"), release.SharedData);
        Assert.AreEqual(Path.Combine(localAppData, "PCLCE"), release.SharedLocalData);
        Assert.AreEqual(Path.Combine(temp, "PCLCE"), release.Temp);
        Assert.AreEqual(Path.Combine(appData, ".PCLCE"), release.OldSharedData);
    }

    [TestMethod]
    public void ResolveDefaultPaths_WindowsCrossPlatformBuild_ShouldIsolateFromWindowsNativePclce()
    {
        var exeDir = @"C:\Games\PCL";
        var appData = @"C:\Users\tester\AppData\Roaming";
        var localAppData = @"C:\Users\tester\AppData\Local";
        var temp = @"C:\Temp";

        var release = Paths.ResolveDefaultPaths(
            "windows", @"C:\Users\tester", exeDir, temp, appData, localAppData, isDebug: false, useWindowsNativeStorage: false);
        Assert.AreEqual(Path.Combine(appData, "PCL-MOON_CrossPlatform"), release.SharedData);
        Assert.AreEqual(Path.Combine(localAppData, "PCL-MOON_CrossPlatform"), release.SharedLocalData);
        Assert.AreEqual(Path.Combine(temp, "PCL-MOON_CrossPlatform"), release.Temp);
        Assert.IsFalse(release.SharedData.Contains("PCLCE", StringComparison.OrdinalIgnoreCase));

        var debug = Paths.ResolveDefaultPaths(
            "windows", @"C:\Users\tester", exeDir, temp, appData, localAppData, isDebug: true, useWindowsNativeStorage: false);
        Assert.AreEqual(Path.Combine(appData, "PCL-MOON_CrossPlatform_Debug"), debug.SharedData);
        Assert.AreEqual(Path.Combine(localAppData, "PCL-MOON_CrossPlatform_Debug"), debug.SharedLocalData);
        Assert.AreEqual(Path.Combine(temp, "PCL-MOON_CrossPlatform_Debug"), debug.Temp);
    }

    [TestMethod]
    public void BasicsMetadata_CrossPlatform_ShouldFallbackSafelyWithoutNre()
    {
        Assert.IsNotNull(Basics.Metadata);
        Assert.IsFalse(string.IsNullOrWhiteSpace(Basics.VersionName));
        Assert.IsNotNull(Basics.VersionBranch);
        Assert.IsFalse(string.IsNullOrWhiteSpace(Basics.ExecutableDirectory));
    }
}
