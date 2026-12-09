using System;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Utils.Native;
using PCL.Core.Utils.OS;

namespace PCL.Core.CrossPlatform.Test.Native;

[TestClass]
public class PclNativeInteropTests
{
    [TestMethod]
    public void NativeFileNameAndPlatformInfo_ShouldMatchCurrentOs()
    {
        var fileName = PclNativeInterop.GetNativeLibraryFileName();
        if (OperatingSystem.IsWindows())
            Assert.AreEqual("pcl_native.dll", fileName);
        else if (OperatingSystem.IsMacOS())
            Assert.AreEqual("libpcl_native.dylib", fileName);
        else if (OperatingSystem.IsLinux())
            Assert.AreEqual("libpcl_native.so", fileName);

        var memory = HardwareInfo.GetPhysicalMemoryBytes();
        Assert.IsTrue(memory.Total > 0);
        _ = ProcessInterop.IsAdmin();
        ProcessInterop.SetGpuPreference(Environment.ProcessPath ?? "java", true);
    }

    [TestMethod]
    public void ProcessInterop_KillNonStartedProcess_ShouldThrowInvalidOperation()
    {
        using var process = new Process();
        Assert.Throws<InvalidOperationException>(() => ProcessInterop.Kill(process, timeout: 0, force: false));
    }
}
