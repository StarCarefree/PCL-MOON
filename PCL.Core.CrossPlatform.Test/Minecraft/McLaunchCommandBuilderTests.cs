using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class McLaunchCommandBuilderTests
{
    [TestMethod]
    public void DefaultMinecraftDirectoryAndJavaExecutable_ShouldMatchTargetPlatform()
    {
        Assert.AreEqual("/Users/tester/Library/Application Support/minecraft",
            McLaunchCommandBuilder.GetDefaultMinecraftDirectory(McPlatformTarget.MacOsArm64(), "/Users/tester"));
        Assert.AreEqual("/home/tester/.minecraft",
            McLaunchCommandBuilder.GetDefaultMinecraftDirectory(McPlatformTarget.LinuxX64(), "/home/tester"));
        Assert.AreEqual(@"C:\Users\tester\AppData\Roaming\.minecraft",
            McLaunchCommandBuilder.GetDefaultMinecraftDirectory(McPlatformTarget.WindowsX64(), @"C:\Users\tester\AppData\Roaming"));

        Assert.AreEqual("/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java",
            McLaunchCommandBuilder.ResolveJavaExecutable("/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/javaw", McPlatformTarget.MacOsArm64()));
        Assert.AreEqual("java", McLaunchCommandBuilder.ResolveJavaExecutable(null, McPlatformTarget.MacOsArm64()));
        Assert.AreEqual("javaw.exe", McLaunchCommandBuilder.ResolveJavaExecutable(null, McPlatformTarget.WindowsX64()));
    }

    [TestMethod]
    public void BuildFromVersionJson_MacOs1201And189_ShouldInjectMacFlagsColonClasspathAndDisableWindowsHooks()
    {
        var fabric1201 = JsonNode.Parse(VersionJsonFixtures.Fabric1201)!.AsObject();
        var macCmd = McLaunchCommandBuilder.BuildFromVersionJson(
            fabric1201,
            new McLaunchCommandOptions
            {
                Target = McPlatformTarget.MacOsArm64("14.6"),
                HomeDirectory = "/Users/tester",
                JavaExecutablePath = "/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java",
                MaxMemoryMb = 4096,
                PlayerName = "Steve",
                EnvironmentVariables = new Dictionary<string, string> { ["JAVA_TOOL_OPTIONS"] = "-Dfile.encoding=UTF-8" }
            },
            new Dictionary<string, bool> { ["has_custom_resolution"] = true });

        Assert.AreEqual("/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java", macCmd.FileName);
        Assert.AreEqual("/Users/tester/Library/Application Support/minecraft", macCmd.WorkingDirectory);

        // -XstartOnFirstThread 不应重复注入
        Assert.AreEqual(1, macCmd.ArgumentList.Count(static a => a == McLaunchCommandBuilder.MacOsFirstThreadFlag));
        Assert.IsTrue(macCmd.ArgumentList.Contains(McLaunchCommandBuilder.FrameGenDisabledFlag));
        Assert.IsTrue(macCmd.ArgumentList.Contains(McLaunchCommandBuilder.MmcssDisabledFlag));
        Assert.IsFalse(macCmd.ArgumentList.Any(static a => a.Contains("MojangTricksIntelDriversForPerformance")));

        var cpIndex = macCmd.ArgumentList.ToList().IndexOf("-cp");
        Assert.IsGreaterThanOrEqualTo(0, cpIndex);
        var classpath = macCmd.ArgumentList[cpIndex + 1];
        Assert.IsTrue(classpath.Contains(':'));
        Assert.IsFalse(classpath.Contains(';'));
        Assert.IsTrue(macCmd.ArgumentList.Contains("--width"));
        Assert.IsFalse(macCmd.ArgumentList.Contains("--demo"));

        // Windows 目标不注入 macOS 参数且使用 ; 分隔符
        var winCmd = McLaunchCommandBuilder.BuildFromVersionJson(
            fabric1201,
            new McLaunchCommandOptions
            {
                Target = McPlatformTarget.WindowsX64(),
                MinecraftDirectory = @"C:\Games\.minecraft"
            });
        Assert.AreEqual("javaw.exe", winCmd.FileName);
        Assert.IsFalse(winCmd.ArgumentList.Contains(McLaunchCommandBuilder.MacOsFirstThreadFlag));
        Assert.IsFalse(winCmd.ArgumentList.Contains(McLaunchCommandBuilder.FrameGenDisabledFlag));
        Assert.IsFalse(winCmd.ArgumentList.Contains(McLaunchCommandBuilder.MmcssDisabledFlag));
        var winCpIdx = winCmd.ArgumentList.ToList().IndexOf("-cp");
        Assert.IsTrue(winCmd.ArgumentList[winCpIdx + 1].Contains(';'));

        // Legacy 1.8.9 也应自动注入 -XstartOnFirstThread
        var doc189 = JsonNode.Parse(VersionJsonFixtures.Mojang189)!.AsObject();
        var legacyMacCmd = McLaunchCommandBuilder.BuildFromVersionJson(
            doc189,
            new McLaunchCommandOptions
            {
                Target = McPlatformTarget.MacOsArm64(),
                HomeDirectory = "/Users/tester",
                PlayerName = "Alex"
            });
        Assert.AreEqual(McLaunchCommandBuilder.MacOsFirstThreadFlag, legacyMacCmd.ArgumentList[0]);
        Assert.IsTrue(legacyMacCmd.ArgumentList.Contains("Alex"));

        // 1.21.4 Quick Play 特性与 jna.tmpdir 占位符替换
        var doc1214 = JsonNode.Parse(VersionJsonFixtures.Mojang1214)!.AsObject();
        var cmd1214 = McLaunchCommandBuilder.BuildFromVersionJson(
            doc1214,
            new McLaunchCommandOptions
            {
                Target = McPlatformTarget.MacOsArm64(),
                HomeDirectory = "/Users/tester",
                NativesDirectory = "/Users/tester/mc/natives"
            },
            new Dictionary<string, bool> { ["is_quick_play_singleplayer"] = true });
        Assert.IsTrue(cmd1214.ArgumentList.Contains("-Djna.tmpdir=/Users/tester/mc/natives"));
        Assert.IsTrue(cmd1214.ArgumentList.Contains("--quickPlaySingleplayer"));
    }

    [TestMethod]
    public void CreateProcessStartInfoAndExportShellScript_ShouldPreserveArgumentListAndEscapeShellArgs()
    {
        var cmd = McLaunchCommandBuilder.Build(new McLaunchCommandOptions
        {
            Target = McPlatformTarget.MacOsArm64(),
            JavaExecutablePath = "/Library/Java/JavaVirtualMachines/zulu 21.jdk/Contents/Home/bin/java",
            MinecraftDirectory = "/Users/tester/Library/Application Support/minecraft",
            ClasspathEntries = ["/path/a.jar", "/path/b.jar"],
            ExtraGameArguments = ["--name", "O'Brien"],
            EnvironmentVariables = new Dictionary<string, string> { ["TEST_VAR"] = "val 1" }
        });

        var psi = cmd.CreateProcessStartInfo();
        Assert.AreEqual(cmd.FileName, psi.FileName);
        Assert.IsFalse(psi.UseShellExecute);
        CollectionAssert.AreEqual(cmd.ArgumentList.ToArray(), psi.ArgumentList.ToArray());
        Assert.AreEqual("val 1", psi.Environment["TEST_VAR"]);

        var sh = cmd.ToShellScript();
        Assert.IsTrue(sh.StartsWith("#!/usr/bin/env bash\nset -euo pipefail\n", StringComparison.Ordinal));
        Assert.IsTrue(sh.Contains("cd '/Users/tester/Library/Application Support/minecraft'", StringComparison.Ordinal));
        Assert.IsTrue(sh.Contains("export TEST_VAR='val 1'", StringComparison.Ordinal));
        Assert.IsTrue(sh.Contains("exec '/Library/Java/JavaVirtualMachines/zulu 21.jdk/Contents/Home/bin/java'", StringComparison.Ordinal));
        Assert.IsTrue(sh.Contains("'/path/a.jar:/path/b.jar'", StringComparison.Ordinal));
        Assert.IsTrue(sh.Contains("'O'\"'\"'Brien'", StringComparison.Ordinal));
    }
}
