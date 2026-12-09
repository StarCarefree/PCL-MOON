using System;
using System.IO;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Core.Minecraft.Java;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class MacOsJdkDownloadPlannerTests
{
    [TestMethod]
    public void BuildUrls_ZuluAndAdoptium_ShouldTargetMacOsArm64AndX64()
    {
        var zuluArm64 = MacOsJdkDownloadPlanner.BuildZuluListUrl(21, McArchType.Arm64);
        Assert.IsTrue(zuluArm64.Contains("os=macos"));
        Assert.IsTrue(zuluArm64.Contains("arch=arm"));
        Assert.IsTrue(zuluArm64.Contains("hw_bitness=64"));

        var zuluX64 = MacOsJdkDownloadPlanner.BuildZuluListUrl(17, McArchType.X64);
        Assert.IsTrue(zuluX64.Contains("os=macos"));
        Assert.IsTrue(zuluX64.Contains("arch=x86"));

        var adoptiumArm64 = MacOsJdkDownloadPlanner.BuildAdoptiumReleasesUrl(21, McArchType.Arm64);
        Assert.IsTrue(adoptiumArm64.Contains("os=mac"));
        Assert.IsTrue(adoptiumArm64.Contains("architecture=aarch64"));

        var adoptiumBinaryX64 = MacOsJdkDownloadPlanner.BuildAdoptiumLatestBinaryUrl(17, McArchType.X64);
        Assert.IsTrue(adoptiumBinaryX64.Contains("/17/ga/mac/x64/jdk/"));

        Assert.Throws<ArgumentOutOfRangeException>(() => MacOsJdkDownloadPlanner.BuildZuluListUrl(21, McArchType.X86));
        Assert.Throws<ArgumentOutOfRangeException>(() => MacOsJdkDownloadPlanner.BuildAdoptiumReleasesUrl(21, McArchType.X86));
    }

    [TestMethod]
    public void SelectZuluCandidates_ShouldPreferTarGzOverZipAndExcludeDmgOrInvalidPackages()
    {
        var sha1 = new string('a', 64);
        var sha2 = new string('b', 64);
        var sha3 = new string('c', 64);

        var packages = JsonNode.Parse($$"""
        [
          {
            "package_uuid": "11111111-1111-1111-1111-111111111111",
            "name": "zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.dmg",
            "os": "macos", "arch": "arm", "hw_bitness": 64,
            "archive_type": "dmg", "javafx_bundled": false, "crac_supported": false,
            "java_version": [21, 0, 5],
            "download_url": "https://cdn.azul.com/zulu/bin/zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.dmg",
            "sha256_hash": "{{sha1}}", "size": 200000000
          },
          {
            "package_uuid": "22222222-2222-2222-2222-222222222222",
            "name": "zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.zip",
            "os": "macos", "arch": "arm", "hw_bitness": 64,
            "archive_type": "zip", "javafx_bundled": false, "crac_supported": false,
            "java_version": [21, 0, 5],
            "download_url": "https://cdn.azul.com/zulu/bin/zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.zip",
            "sha256_hash": "{{sha2}}", "size": 195000000
          },
          {
            "package_uuid": "33333333-3333-3333-3333-333333333333",
            "name": "zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.tar.gz",
            "os": "macos", "arch": "arm", "hw_bitness": 64,
            "archive_type": "tar.gz", "javafx_bundled": false, "crac_supported": false,
            "java_version": [21, 0, 5],
            "download_url": "https://cdn.azul.com/zulu/bin/zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.tar.gz",
            "sha256_hash": "{{sha3}}", "size": 190000000
          },
          {
            "package_uuid": "44444444-4444-4444-4444-444444444444",
            "name": "zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.tar.gz",
            "os": "macos", "arch": "arm", "hw_bitness": 64,
            "archive_type": "tar.gz", "javafx_bundled": false, "crac_supported": false,
            "java_version": [21, 0, 5],
            "download_url": "https://evil.example.com/fake.tar.gz",
            "sha256_hash": "{{sha3}}", "size": 100
          }
        ]
        """)!.AsArray();

        var candidates = MacOsJdkDownloadPlanner.SelectZuluCandidates(packages, 21, McArchType.Arm64);
        Assert.HasCount(2, candidates);
        Assert.AreEqual("tar.gz", candidates[0].ArchiveType);
        Assert.AreEqual("zip", candidates[1].ArchiveType);

        var withInstallers = MacOsJdkDownloadPlanner.SelectZuluCandidates(packages, 21, McArchType.Arm64, excludeInstallers: false);
        Assert.HasCount(3, withInstallers);
        Assert.AreEqual("dmg", withInstallers[2].ArchiveType);
    }

    [TestMethod]
    public void SelectAdoptiumCandidates_ShouldFilterAndPrioritizeTarGz()
    {
        var sha1 = new string('d', 64);
        var sha2 = new string('e', 64);

        var releases = JsonNode.Parse($$"""
        [
          {
            "version_data": { "major": 21, "minor": 0, "security": 5 },
            "binaries": [
              {
                "os": "mac",
                "architecture": "aarch64",
                "image_type": "jdk",
                "package": {
                  "name": "OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.5_11.tar.gz",
                  "link": "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.5%2B11/OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.5_11.tar.gz",
                  "checksum": "{{sha1}}",
                  "size": 198000000
                },
                "installer": {
                  "name": "OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.5_11.pkg",
                  "link": "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.5%2B11/OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.5_11.pkg",
                  "checksum": "{{sha2}}",
                  "size": 205000000
                }
              }
            ]
          }
        ]
        """)!.AsArray();

        var selected = MacOsJdkDownloadPlanner.SelectAdoptiumCandidates(
            releases,
            new JavaDownloadRequest(21, true),
            McArchType.Arm64);
        Assert.HasCount(1, selected);
        Assert.AreEqual(MacOsJdkVendor.EclipseAdoptium, selected[0].Vendor);
        Assert.AreEqual("tar.gz", selected[0].ArchiveType);
    }

    [TestMethod]
    public void FindExtractedJdkLayout_ShouldLocateContentsHomeAndDirectBinJava()
    {
        using var fixture = new MacOsJdkTreeFixture();

        // 1. 根目录直接包含 Contents/Home/bin/java
        var bundleRoot = Directory.GetParent(Directory.GetParent(Directory.GetParent(Path.GetDirectoryName(fixture.Zulu21JavaPath)!)!.FullName)!.FullName)!;
        var rootBundleLayout = MacOsJdkDownloadPlanner.FindExtractedJdkLayout(bundleRoot.FullName);
        Assert.IsNotNull(rootBundleLayout);
        Assert.IsTrue(rootBundleLayout.IsBundleLayout);
        Assert.AreEqual(Path.GetFullPath(fixture.Zulu21JavaPath), rootBundleLayout.JavaBinaryPath);

        // 2. 顶级解压目录包含 <jdk>.jdk/Contents/Home/bin/java
        var nestedLayout = MacOsJdkDownloadPlanner.FindExtractedJdkLayout(fixture.SystemJvmDir);
        Assert.IsNotNull(nestedLayout);
        Assert.IsTrue(nestedLayout.IsBundleLayout);
        Assert.AreEqual(Path.GetFullPath(fixture.Zulu21JavaPath), nestedLayout.JavaBinaryPath);

        // 3. 标准 bin/java 布局
        var directLayout = MacOsJdkDownloadPlanner.FindExtractedJdkLayout(fixture.SdkmanDir);
        Assert.IsNotNull(directLayout);
        Assert.IsFalse(directLayout.IsBundleLayout);
        Assert.AreEqual(Path.GetFullPath(fixture.SdkmanJavaPath), directLayout.JavaBinaryPath);
    }
}
