using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class McRuleAndNativeResolverTests
{
    [TestMethod]
    public void McRuleEvaluator_ShouldEvaluateOsNameArchVersionAndFeatures()
    {
        var rules = JsonNode.Parse("""
        [
          { "action": "allow" },
          { "action": "disallow", "os": { "name": "osx", "version": "^10\\.5\\.\\d$" } }
        ]
        """);

        Assert.IsTrue(McRuleEvaluator.Evaluate(rules, McPlatformTarget.MacOsArm64("14.6")));
        Assert.IsFalse(McRuleEvaluator.Evaluate(rules, McPlatformTarget.MacOsX64("10.5.8")));
        Assert.IsTrue(McRuleEvaluator.Evaluate(rules, McPlatformTarget.WindowsX64("10.0")));

        var macosAliasRule = JsonNode.Parse("""
        [
          { "action": "allow", "os": { "name": "macos", "arch": "arm64" } }
        ]
        """);
        Assert.IsTrue(McRuleEvaluator.Evaluate(macosAliasRule, McPlatformTarget.MacOsArm64()));
        Assert.IsFalse(McRuleEvaluator.Evaluate(macosAliasRule, McPlatformTarget.MacOsX64()));
        Assert.IsTrue(McRuleEvaluator.ContainsExplicitArchRule(macosAliasRule, McOsType.Osx, McArchType.Arm64));

        var featureRule = JsonNode.Parse("""
        [
          { "action": "allow", "features": { "is_demo_user": true, "has_custom_resolution": false } }
        ]
        """);
        Assert.IsTrue(McRuleEvaluator.Evaluate(featureRule, McPlatformTarget.MacOsArm64(),
            new Dictionary<string, bool> { ["is_demo_user"] = true }));
        Assert.IsFalse(McRuleEvaluator.Evaluate(featureRule, McPlatformTarget.MacOsArm64(),
            new Dictionary<string, bool> { ["is_demo_user"] = true, ["has_custom_resolution"] = true }));
    }

    [TestMethod]
    public void McNativeLibraryResolver_Legacy189AndForge1122_ShouldResolveOsxClassifiersAndRosettaFallback()
    {
        var doc189 = JsonNode.Parse(VersionJsonFixtures.Mojang189)!.AsObject();
        var arm64Res = McNativeLibraryResolver.Resolve(doc189, McPlatformTarget.MacOsArm64("14.6"), "/Users/tester/mc/libraries");

        Assert.IsTrue(arm64Res.RequiresRosetta);
        Assert.AreEqual(McArchType.X64, arm64Res.EffectiveTarget.Arch);
        Assert.IsTrue(arm64Res.ClasspathLibraries.Any(static l => l.OriginalName == "ca.weblite:java-objc-bridge:1.0.0"));
        Assert.IsTrue(arm64Res.NativeLibraries.Any(static l => l.Classifier == "natives-osx" && l.OriginalName.StartsWith("org.lwjgl.lwjgl:lwjgl-platform")));
        Assert.IsTrue(arm64Res.NativeLibraries.Any(static l => l.Classifier == "natives-osx" && l.OriginalName.StartsWith("tv.twitch:twitch-platform")));
        Assert.IsFalse(arm64Res.NativeLibraries.Any(static l => l.Classifier?.Contains("windows") == true));

        var noFallbackRes = McNativeLibraryResolver.Resolve(doc189, McPlatformTarget.MacOsArm64("14.6"), allowRosettaFallback: false);
        Assert.IsFalse(noFallbackRes.RequiresRosetta);
        Assert.AreEqual(McArchType.Arm64, noFallbackRes.EffectiveTarget.Arch);

        var winRes = McNativeLibraryResolver.Resolve(doc189, McPlatformTarget.WindowsX64(), @"C:\mc\libraries");
        Assert.IsFalse(winRes.RequiresRosetta);
        Assert.IsTrue(winRes.NativeLibraries.Any(static l => l.Classifier == "natives-windows-64"));
        Assert.IsFalse(winRes.ClasspathLibraries.Any(static l => l.OriginalName.StartsWith("ca.weblite:java-objc-bridge")));

        var forge1122 = JsonNode.Parse(VersionJsonFixtures.Forge1122)!.AsObject();
        var forgeMacRes = McNativeLibraryResolver.Resolve(forge1122, McPlatformTarget.MacOsArm64("14.6"), "/Users/tester/mc/libraries");
        Assert.IsTrue(forgeMacRes.RequiresRosetta);
        Assert.IsTrue(forgeMacRes.ClasspathLibraries.Any(static l => l.OriginalName.StartsWith("net.minecraftforge:forge:")));
        Assert.IsTrue(forgeMacRes.NativeLibraries.Any(static l => l.Classifier == "natives-osx"));

        var forgeOldOsx = McNativeLibraryResolver.Resolve(forge1122, McPlatformTarget.MacOsX64("10.5.8"), "/Users/tester/mc/libraries");
        Assert.IsEmpty(forgeOldOsx.NativeLibraries);
    }

    [TestMethod]
    public void McNativeLibraryResolver_ModernLwjgl33_ShouldResolveNativeMacOsArm64WithoutRosetta()
    {
        var fabric1201 = JsonNode.Parse(VersionJsonFixtures.Fabric1201)!.AsObject();
        var macArm64 = McNativeLibraryResolver.Resolve(fabric1201, McPlatformTarget.MacOsArm64("14.6"), "/Users/tester/mc/libraries");

        Assert.IsFalse(macArm64.RequiresRosetta);
        Assert.AreEqual(McArchType.Arm64, macArm64.EffectiveTarget.Arch);
        Assert.IsTrue(macArm64.NativeLibraries.Any(static l => l.Classifier == "natives-macos-arm64"));
        Assert.IsTrue(macArm64.NativeLibraries.Any(static l => l.Classifier == "natives-macos"));
        Assert.IsFalse(macArm64.NativeLibraries.Any(static l => l.Classifier == "natives-windows"));
        Assert.IsTrue(macArm64.ClasspathLibraries.Any(static l => l.OriginalName == "net.fabricmc:fabric-loader:0.15.11" &&
            l.Url == "https://maven.fabricmc.net/net/fabricmc/fabric-loader/0.15.11/fabric-loader-0.15.11.jar"));

        var mojang1214 = JsonNode.Parse(VersionJsonFixtures.Mojang1214)!.AsObject();
        var mac1214 = McNativeLibraryResolver.Resolve(mojang1214, McPlatformTarget.MacOsArm64("15.0"), "/Users/tester/mc/libraries");
        Assert.IsFalse(mac1214.RequiresRosetta);
        Assert.IsTrue(mac1214.NativeLibraries.Any(static l => l.Classifier == "natives-macos-arm64"));
        Assert.IsTrue(mac1214.NativeLibraries.Any(static l => l.Classifier == "natives-macos-patch"));
        Assert.IsFalse(mac1214.NativeLibraries.Any(static l => l.Classifier == "natives-linux"));
    }

    [TestMethod]
    public void McNativeLibraryResolver_PathTraversalArtifact_ShouldBeRejectedSafely()
    {
        var malicious = JsonNode.Parse("""
        {
          "libraries": [
            {
              "name": "com.example:evil:1.0",
              "downloads": {
                "artifact": {
                  "path": "../../evil.jar",
                  "url": "https://example.com/evil.jar"
                }
              }
            }
          ]
        }
        """)!.AsObject();

        var res = McNativeLibraryResolver.Resolve(malicious, McPlatformTarget.MacOsArm64());
        Assert.IsEmpty(res.Libraries);
    }
}
