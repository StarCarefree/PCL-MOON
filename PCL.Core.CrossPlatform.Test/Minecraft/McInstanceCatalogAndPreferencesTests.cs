using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class McInstanceCatalogAndPreferencesTests
{
    [TestMethod]
    public void ScanInstances_WithInheritsFromAndLoaders_ShouldMergeAndDetectLoaders()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pcl-catalog-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var versionsDir = Path.Combine(tempRoot, "versions");

            // 1. 原版 1.20.1 父版本
            var v1201Dir = Path.Combine(versionsDir, "1.20.1");
            Directory.CreateDirectory(v1201Dir);
            File.WriteAllText(Path.Combine(v1201Dir, "1.20.1.json"), """
            {
              "id": "1.20.1",
              "type": "release",
              "releaseTime": "2023-06-12T10:00:00+00:00",
              "javaVersion": { "majorVersion": 17 },
              "mainClass": "net.minecraft.client.main.Main",
              "arguments": { "game": [ "--username", "${auth_player_name}" ], "jvm": [ "-cp", "${classpath}" ] },
              "libraries": [
                {
                  "name": "com.mojang:brigadier:1.1.8",
                  "downloads": { "artifact": { "path": "com/mojang/brigadier/1.1.8/brigadier-1.1.8.jar", "size": 100 } }
                }
              ]
            }
            """);

            // 2. Fabric 1.20.1 子版本（继承 1.20.1）
            var fabricDir = Path.Combine(versionsDir, "fabric-loader-0.15.11-1.20.1");
            Directory.CreateDirectory(fabricDir);
            File.WriteAllText(Path.Combine(fabricDir, "fabric-loader-0.15.11-1.20.1.json"), VersionJsonFixtures.Fabric1201);

            // 3. Forge 1.12.2（无父文件时安全保留自身并触发 Rosetta 回退）
            var forgeDir = Path.Combine(versionsDir, "1.12.2-forge-14.23.5.2860");
            Directory.CreateDirectory(forgeDir);
            File.WriteAllText(Path.Combine(forgeDir, "1.12.2-forge-14.23.5.2860.json"), VersionJsonFixtures.Forge1122);

            // 4. NeoForge 与 Quilt 识别
            var neoDir = Path.Combine(versionsDir, "neoforge-21.1.77");
            Directory.CreateDirectory(neoDir);
            File.WriteAllText(Path.Combine(neoDir, "neoforge-21.1.77.json"), """
            {
              "id": "neoforge-21.1.77",
              "inheritsFrom": "1.21.1",
              "releaseTime": "2024-11-01T00:00:00+00:00",
              "mainClass": "cpw.mods.bootstraplauncher.BootstrapLauncher",
              "libraries": [ { "name": "net.neoforged:neoforge:21.1.77" } ]
            }
            """);

            var quiltDir = Path.Combine(versionsDir, "quilt-loader-0.26.0-1.20.1");
            Directory.CreateDirectory(quiltDir);
            File.WriteAllText(Path.Combine(quiltDir, "quilt-loader-0.26.0-1.20.1.json"), """
            {
              "id": "quilt-loader-0.26.0-1.20.1",
              "inheritsFrom": "1.20.1",
              "mainClass": "org.quiltmc.loader.impl.launch.knot.KnotClient",
              "libraries": [ { "name": "org.quiltmc:quilt-loader:0.26.0" } ]
            }
            """);

            var instances = McInstanceCatalog.ScanInstances(tempRoot, McPlatformTarget.MacOsArm64(), useIsolatedGameDirectory: true);
            Assert.HasCount(5, instances);

            var fabric = instances.Single(static i => i.Id == "fabric-loader-0.15.11-1.20.1");
            Assert.AreEqual(McModLoaderType.Fabric, fabric.LoaderType);
            Assert.AreEqual("0.15.11", fabric.LoaderVersion);
            Assert.AreEqual("1.20.1", fabric.MinecraftVersion);
            Assert.AreEqual(17, fabric.RequiredJavaMajorVersion);
            Assert.AreEqual(fabricDir, fabric.GameDirectory);
            Assert.IsFalse(fabric.NativeSummary.RequiresRosetta);
            Assert.IsGreaterThanOrEqualTo(5, fabric.NativeSummary.TotalLibrariesCount);

            var forge = instances.Single(static i => i.Id == "1.12.2-forge-14.23.5.2860");
            Assert.AreEqual(McModLoaderType.Forge, forge.LoaderType);
            Assert.AreEqual("1.12.2", forge.MinecraftVersion);
            Assert.AreEqual(8, forge.RequiredJavaMajorVersion);
            Assert.IsTrue(forge.NativeSummary.RequiresRosetta);
            Assert.IsTrue(forge.NativeSummary.Describe().Contains("Rosetta x64"));

            var neo = instances.Single(static i => i.Id == "neoforge-21.1.77");
            Assert.AreEqual(McModLoaderType.NeoForge, neo.LoaderType);
            Assert.AreEqual("21.1.77", neo.LoaderVersion);
            Assert.AreEqual(21, neo.RequiredJavaMajorVersion);

            var quilt = instances.Single(static i => i.Id == "quilt-loader-0.26.0-1.20.1");
            Assert.AreEqual(McModLoaderType.Quilt, quilt.LoaderType);
            Assert.AreEqual("0.26.0", quilt.LoaderVersion);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [TestMethod]
    public void LoadMergedVersionJson_CircularInheritsFrom_ShouldThrowInvalidData()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pcl-cycle-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var versionsDir = Path.Combine(tempRoot, "versions");
            var aDir = Path.Combine(versionsDir, "a");
            var bDir = Path.Combine(versionsDir, "b");
            Directory.CreateDirectory(aDir);
            Directory.CreateDirectory(bDir);

            var aJson = Path.Combine(aDir, "a.json");
            var bJson = Path.Combine(bDir, "b.json");
            File.WriteAllText(aJson, """{ "id": "a", "inheritsFrom": "b" }""");
            File.WriteAllText(bJson, """{ "id": "b", "inheritsFrom": "a" }""");

            Assert.Throws<InvalidDataException>(() => McInstanceCatalog.LoadMergedVersionJson(aJson, versionsDir));
            Assert.IsNull(McInstanceCatalog.LoadInstance(aJson, tempRoot));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [TestMethod]
    public async Task McLauncherPreferences_SaveAndLoadAsync_ShouldRoundTrip()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pcl-prefs-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var prefsPath = Path.Combine(tempRoot, "mac-launcher-settings.json");
            var defaults = McLauncherPreferences.Load(prefsPath);
            Assert.IsTrue(defaults.AutoMemory);
            Assert.AreEqual(McDownloadMirror.Official, defaults.DownloadMirror);

            var prefs = new McLauncherPreferences
            {
                MinecraftDirectory = "/Users/tester/Library/Application Support/minecraft",
                SelectedInstanceId = "1.21.4",
                PreferredJavaPath = "/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java",
                CustomJavaPaths = ["/opt/homebrew/opt/openjdk@21/libexec/openjdk.jdk/Contents/Home/bin/java"],
                AutoMemory = false,
                MemoryMb = 4096,
                UseIsolatedGameDirectory = true,
                DownloadMirror = McDownloadMirror.BmclApi,
                LanguageCode = "en-US",
                ExtraJvmArguments = "-XX:+UseG1GC"
            };

            await McLauncherPreferences.SaveAsync(prefs, prefsPath);
            var loaded = await McLauncherPreferences.LoadAsync(prefsPath);
            Assert.AreEqual(prefs.MinecraftDirectory, loaded.MinecraftDirectory);
            Assert.AreEqual(prefs.SelectedInstanceId, loaded.SelectedInstanceId);
            Assert.AreEqual(prefs.MemoryMb, loaded.MemoryMb);
            Assert.IsFalse(loaded.AutoMemory);
            Assert.IsTrue(loaded.UseIsolatedGameDirectory);
            Assert.AreEqual(McDownloadMirror.BmclApi, loaded.DownloadMirror);
            Assert.AreEqual("en-US", loaded.LanguageCode);
            Assert.HasCount(1, loaded.CustomJavaPaths);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
