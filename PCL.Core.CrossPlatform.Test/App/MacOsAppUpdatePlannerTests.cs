using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Updates;

namespace PCL.Core.CrossPlatform.Test.App;

[TestClass]
public class MacOsAppUpdatePlannerTests
{
    [TestMethod]
    public void SemVerComparison_ShouldHandleStableAndPreReleaseVersions()
    {
        Assert.IsTrue(MacOsAppUpdatePlanner.IsNewerVersion("2.17.1-beta.1", "2.17.1-beta.2"));
        Assert.IsTrue(MacOsAppUpdatePlanner.IsNewerVersion("2.17.1-beta.2", "2.17.1"));
        Assert.IsTrue(MacOsAppUpdatePlanner.IsNewerVersion("v2.17.1", "v2.18.0"));
        Assert.IsFalse(MacOsAppUpdatePlanner.IsNewerVersion("2.18.0", "2.17.9"));
        Assert.AreEqual(0, MacOsAppUpdatePlanner.CompareVersions("2.17.1", "v2.17.1"));
    }

    [TestMethod]
    public void CreatePlan_ShouldFilterPlatformExtensionsValidateSha256AndRankArchitecture()
    {
        var sha = new string('a', 64);
        var assets = new[]
        {
            new MacOsReleaseAsset("PCL-MOON-win-x64.exe", "https://github.com/org/repo/releases/download/v2.18.0/PCL-MOON-win-x64.exe", 100, sha),
            new MacOsReleaseAsset("PCL-MOON-2.18.0-osx-arm64.dmg", "https://github.com/org/repo/releases/download/v2.18.0/PCL-MOON-2.18.0-osx-arm64.dmg", 100, sha),
            new MacOsReleaseAsset("PCL-MOON-2.18.0-osx-arm64.zip", "https://github.com/org/repo/releases/download/v2.18.0/PCL-MOON-2.18.0-osx-arm64.zip", 100, sha),
            new MacOsReleaseAsset("PCL-MOON-2.18.0-osx-universal.zip", "https://github.com/org/repo/releases/download/v2.18.0/PCL-MOON-2.18.0-osx-universal.zip", 100, sha),
            new MacOsReleaseAsset("PCL-MOON-2.18.0-osx-x64.zip", "http://insecure.example.com/x64.zip", 100, sha)
        };

        var armPlan = MacOsAppUpdatePlanner.CreatePlan(
            "2.17.1",
            "2.18.0",
            assets,
            MacOsArchitecture.Arm64,
            allowedHosts: ["github.com"]);
        Assert.IsNotNull(armPlan);
        Assert.AreEqual("PCL-MOON-2.18.0-osx-arm64.zip", armPlan.SelectedAsset.FileName);
        Assert.AreEqual(MacOsUpdatePackageKind.Zip, armPlan.PackageKind);
        Assert.AreEqual(MacOsArchitecture.Arm64, armPlan.MatchedArchitecture);

        // x64 请求因 x64.zip 是 http 非受信，应安全回退至受信任的 universal.zip
        var x64Plan = MacOsAppUpdatePlanner.CreatePlan(
            "2.17.1",
            "2.18.0",
            assets,
            MacOsArchitecture.X64,
            allowedHosts: ["github.com"]);
        Assert.IsNotNull(x64Plan);
        Assert.AreEqual("PCL-MOON-2.18.0-osx-universal.zip", x64Plan.SelectedAsset.FileName);

        Assert.IsNull(MacOsAppUpdatePlanner.CreatePlan("2.18.0", "2.17.1", assets, MacOsArchitecture.Arm64));
    }

    [TestMethod]
    public void VerifySha256AndBuildUpgradeScript_ShouldVerifyFileAndGenerateAtomicQuarantineScript()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), "pcl-update-sha-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            var payload = Encoding.UTF8.GetBytes("mac-update-zip-content");
            File.WriteAllBytes(tempFile, payload);
            var expected = Convert.ToHexStringLower(SHA256.HashData(payload));

            Assert.IsTrue(MacOsAppUpdatePlanner.VerifySha256(tempFile, expected.ToUpperInvariant()));
            Assert.IsFalse(MacOsAppUpdatePlanner.VerifySha256(tempFile, new string('0', 64)));
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }

        var script = MacOsAppUpdatePlanner.BuildAppUpgradeScript(
            "/tmp/PCL-MOON Update/PCL-MOON.app",
            "/Applications/PCL-MOON.app",
            parentPid: 12345,
            relaunch: true);

        Assert.IsTrue(script.StartsWith("#!/usr/bin/env bash\nset -euo pipefail\n", StringComparison.Ordinal));
        Assert.IsTrue(script.Contains("xattr -dr com.apple.quarantine", StringComparison.Ordinal));
        Assert.IsTrue(script.Contains("kill -0 \"$PARENT_PID\"", StringComparison.Ordinal));
        Assert.IsTrue(script.Contains("open -n \"$TARGET_APP\"", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => MacOsAppUpdatePlanner.BuildAppUpgradeScript("/tmp/not-bundle", "/Applications/PCL-MOON.app"));
    }
}
