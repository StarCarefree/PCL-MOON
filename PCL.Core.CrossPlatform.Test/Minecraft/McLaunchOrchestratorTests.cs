using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Core.Minecraft.Java;
using PCL.Core.Utils;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class McLaunchOrchestratorTests
{
    [TestMethod]
    public void SelectSuitableJava_ShouldRespectMajorVersionAndRosettaArch()
    {
        var javas = new List<JavaInstallation>
        {
            new("/jdk-8-x64/bin", new Version(1, 8, 0, 432), JavaBrandType.Zulu, MachineType.AMD64, true, false),
            new("/jdk-21-arm64/bin", new Version(21, 0, 5), JavaBrandType.Zulu, MachineType.ARM64, true, false),
            new("/jdk-21-x64/bin", new Version(21, 0, 4), JavaBrandType.EclipseTemurin, MachineType.AMD64, true, false)
        };

        var nativeArm = McLaunchOrchestrator.SelectSuitableJava(javas, 21, McPlatformTarget.MacOsArm64(), requiresRosetta: false);
        Assert.IsNotNull(nativeArm);
        Assert.AreEqual("/jdk-21-arm64/bin", nativeArm.JavaFolder);

        var rosetta = McLaunchOrchestrator.SelectSuitableJava(javas, 21, McPlatformTarget.MacOsX64(), requiresRosetta: true);
        Assert.IsNotNull(rosetta);
        Assert.AreEqual("/jdk-21-x64/bin", rosetta.JavaFolder);

        var legacy8 = McLaunchOrchestrator.SelectSuitableJava(javas, 8, McPlatformTarget.MacOsX64(), requiresRosetta: true);
        Assert.IsNotNull(legacy8);
        Assert.AreEqual(8, legacy8.MajorVersion);
    }

    [TestMethod]
    public void PrepareLaunchPlanAndExportScript_ShouldExtractNativesDetectMissingAndWriteScript()
    {
        var tempMc = Path.Combine(Path.GetTempPath(), "pcl-orchestrator-" + Guid.NewGuid().ToString("N"));
        try
        {
            var versionsDir = Path.Combine(tempMc, "versions");
            var vDir = Path.Combine(versionsDir, "1.21.4");
            var libFile = Path.Combine(tempMc, "libraries", "org", "lwjgl", "lwjgl", "3.3.3", "lwjgl-3.3.3-natives-macos-arm64.jar");
            Directory.CreateDirectory(vDir);
            Directory.CreateDirectory(Path.GetDirectoryName(libFile)!);

            File.WriteAllText(Path.Combine(vDir, "1.21.4.jar"), "client");
            File.WriteAllBytes(libFile, ArchiveTestFixtures.CreateZipBytes(
                ("macos/arm64/liblwjgl.dylib", ArchiveTestFixtures.Utf8("dylib"))));

            var jsonPath = Path.Combine(vDir, "1.21.4.json");
            File.WriteAllText(jsonPath, VersionJsonFixtures.Mojang1214);

            var instance = McInstanceCatalog.LoadInstance(jsonPath, tempMc, McPlatformTarget.MacOsArm64());
            Assert.IsNotNull(instance);

            var orchestrator = new McLaunchOrchestrator();
            var stages = new List<McLaunchStage>();
            var plan = orchestrator.PrepareLaunchPlan(
                new McLaunchRequest(
                    Instance: instance,
                    Target: McPlatformTarget.MacOsArm64(),
                    Account: new McLauncherAccount("offline:1", McAccountType.Offline, "Tester", "00112233445566778899aabbccddeeff"),
                    AvailableJavas: [new JavaInstallation("/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin", new Version(21, 0, 5), JavaBrandType.Zulu, MachineType.ARM64, true, false)],
                    MaxMemoryMb: 2048),
                new SynchronousProgress<McLaunchStage>(stages.Add));

            Assert.IsTrue(File.Exists(Path.Combine(plan.NativesDirectory, "macos", "arm64", "liblwjgl.dylib")));
            Assert.IsTrue(plan.MissingFiles.Count > 0);
            Assert.Contains(McLaunchBuilderFlag(), plan.Command.ArgumentList);
            Assert.Contains(McLaunchStage.ExtractingNatives, stages);

            var scriptPath = Path.Combine(tempMc, "launch.sh");
            var script = McLaunchOrchestrator.ExportLaunchScript(plan.Command, scriptPath);
            Assert.IsTrue(File.Exists(scriptPath));
            Assert.IsTrue(script.Contains("-XstartOnFirstThread"));

            static string McLaunchBuilderFlag() => McLaunchCommandBuilder.MacOsFirstThreadFlag;
        }
        finally
        {
            try { Directory.Delete(tempMc, true); } catch { }
        }
    }

    [TestMethod]
    public async Task StartProcessAsync_ShouldStreamStdoutStderrAndHandleKillCancellation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-proc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var orchestrator = new McLaunchOrchestrator();
            var logs = new ConcurrentQueue<McProcessLogLine>();
            var stages = new ConcurrentQueue<McLaunchStage>();

            var echoCmd = OperatingSystem.IsWindows()
                ? new McLaunchCommand("cmd.exe", ["/c", "echo out-hello & echo err-world 1>&2 & exit 0"], tempDir, new Dictionary<string, string>(), McPlatformTarget.WindowsX64())
                : new McLaunchCommand("/bin/sh", ["-c", "echo out-hello; echo err-world >&2; exit 0"], tempDir, new Dictionary<string, string>(), McPlatformTarget.Current());

            using var session = await orchestrator.StartProcessAsync(
                echoCmd,
                logs.Enqueue,
                new SynchronousProgress<McLaunchStage>(stages.Enqueue));

            var exitCode = await session.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, exitCode);
            Assert.AreEqual(McLaunchStage.Exited, session.Stage);
            Assert.IsTrue(logs.ToArray() is var captured &&
                          Array.Exists(captured, static l => !l.IsError && l.Line.Contains("out-hello", StringComparison.Ordinal)) &&
                          Array.Exists(captured, static l => l.IsError && l.Line.Contains("err-world", StringComparison.Ordinal)));

            // 测试 CancellationToken 触发强制终止进程
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var sleepCmd = OperatingSystem.IsWindows()
                ? new McLaunchCommand("cmd.exe", ["/c", "ping -n 30 127.0.0.1 > nul"], tempDir, new Dictionary<string, string>(), McPlatformTarget.WindowsX64())
                : new McLaunchCommand("/bin/sh", ["-c", "sleep 30"], tempDir, new Dictionary<string, string>(), McPlatformTarget.Current());

            using var cancelSession = await orchestrator.StartProcessAsync(sleepCmd, cancellationToken: cts.Token);
            await Assert.ThrowsAsync<TaskCanceledException>(() => cancelSession.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.AreEqual(McLaunchStage.Cancelled, cancelSession.Stage);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
