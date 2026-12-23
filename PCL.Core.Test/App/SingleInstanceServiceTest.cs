using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Essentials;

namespace PCL.Core.Test.App;

[TestClass]
public class SingleInstanceServiceTest
{
    [TestMethod]
    public void ParseLockInfo_ShouldSupportLegacyAndThreeLineFormats()
    {
        var oneLine = SingleInstanceService.ParseLockInfo("1234");
        Assert.IsNotNull(oneLine);
        Assert.AreEqual("1234", oneLine.Value.Pid);
        Assert.IsNull(oneLine.Value.Directory);
        Assert.IsNull(oneLine.Value.ExecutablePath);

        var twoLine = SingleInstanceService.ParseLockInfo("5678\r\nD:\\Games\\PCL\r\n");
        Assert.IsNotNull(twoLine);
        Assert.AreEqual("5678", twoLine.Value.Pid);
        Assert.AreEqual(@"D:\Games\PCL", twoLine.Value.Directory);
        Assert.IsNull(twoLine.Value.ExecutablePath);

        var threeLine = SingleInstanceService.ParseLockInfo("9999\nD:\\Games\\PCL\nD:\\Games\\PCL\\PCL-MOON-v2.exe");
        Assert.IsNotNull(threeLine);
        Assert.AreEqual("9999", threeLine.Value.Pid);
        Assert.AreEqual(@"D:\Games\PCL", threeLine.Value.Directory);
        Assert.AreEqual(@"D:\Games\PCL\PCL-MOON-v2.exe", threeLine.Value.ExecutablePath);
        Assert.IsNull(threeLine.Value.ProcessExecutablePath);
        Assert.IsNull(threeLine.Value.VersionName);

        var fiveLine = SingleInstanceService.ParseLockInfo(
            "4321\r\nD:\\Games\\PCL\r\nD:\\Games\\PCL\\PCL-MOON.exe\r\nC:\\Users\\Test\\AppData\\Local\\PCL-MOON\\single\\abc\\Plain Craft Launcher 2.exe\r\n2.18.1\r\n");
        Assert.IsNotNull(fiveLine);
        Assert.AreEqual("4321", fiveLine.Value.Pid);
        Assert.AreEqual(@"D:\Games\PCL", fiveLine.Value.Directory);
        Assert.AreEqual(@"D:\Games\PCL\PCL-MOON.exe", fiveLine.Value.ExecutablePath);
        Assert.AreEqual(@"C:\Users\Test\AppData\Local\PCL-MOON\single\abc\Plain Craft Launcher 2.exe", fiveLine.Value.ProcessExecutablePath);
        Assert.AreEqual("2.18.1", fiveLine.Value.VersionName);

        Assert.IsNull(SingleInstanceService.ParseLockInfo("  \r\n  "));
    }

    [TestMethod]
    public void ShouldSwitchInstance_ShouldMatchDirectoryAndExecutablePathRules()
    {
        var sameDirLegacy = new SingleInstanceService.LockInfo("100", @"D:\PCL", null);
        Assert.IsFalse(SingleInstanceService.ShouldSwitchInstance(sameDirLegacy, @"d:\pcl", @"D:\PCL\A.exe"));

        var sameDirSameExe = new SingleInstanceService.LockInfo("100", @"D:\PCL", @"D:\PCL\A.exe");
        Assert.IsFalse(SingleInstanceService.ShouldSwitchInstance(sameDirSameExe, @"d:\pcl", @"d:\pcl\a.exe"));

        var sameDirDiffExe = new SingleInstanceService.LockInfo("100", @"D:\PCL", @"D:\PCL\A.exe");
        Assert.IsTrue(SingleInstanceService.ShouldSwitchInstance(sameDirDiffExe, @"D:\PCL", @"D:\PCL\B.exe"));

        var diffDir = new SingleInstanceService.LockInfo("100", @"D:\Other", @"D:\Other\A.exe");
        Assert.IsTrue(SingleInstanceService.ShouldSwitchInstance(diffDir, @"D:\PCL", @"D:\PCL\A.exe"));

        var missingDir = new SingleInstanceService.LockInfo("100", null, @"D:\PCL\A.exe");
        Assert.IsFalse(SingleInstanceService.ShouldSwitchInstance(missingDir, @"D:\PCL", @"D:\PCL\B.exe"));
        Assert.IsTrue(SingleInstanceService.ShouldSwitchInstance(
            missingDir, @"D:\PCL", @"D:\PCL\A.exe", forceSwitchOnSameTarget: true));

        var legacyAfterUpdate = new SingleInstanceService.LockInfo("100", @"D:\PCL", @"D:\PCL\PCL-MOON.exe");
        Assert.IsFalse(SingleInstanceService.ShouldSwitchInstance(
            legacyAfterUpdate, @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\new\PCL.exe", "2.18.1", false));
        Assert.IsTrue(SingleInstanceService.ShouldSwitchInstance(
            legacyAfterUpdate, @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\new\PCL.exe", "2.18.1", true));

        var sameHostDiffPayload = new SingleInstanceService.LockInfo(
            "100", @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\old\PCL.exe", "2.17.3");
        Assert.IsTrue(SingleInstanceService.ShouldSwitchInstance(
            sameHostDiffPayload, @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\new\PCL.exe", "2.17.3"));

        var sameHostDiffVersion = new SingleInstanceService.LockInfo(
            "100", @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\same\PCL.exe", "2.17.3");
        Assert.IsTrue(SingleInstanceService.ShouldSwitchInstance(
            sameHostDiffVersion, @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\same\PCL.exe", "2.18.1"));

        var exactSame = new SingleInstanceService.LockInfo(
            "100", @"D:\PCL", @"D:\PCL\PCL-MOON.exe", @"C:\single\same\PCL.exe", "2.18.1");
        Assert.IsFalse(SingleInstanceService.ShouldSwitchInstance(
            exactSame, @"d:\pcl", @"d:\pcl\pcl-moon.exe", @"c:\single\same\pcl.exe", "2.18.1"));
    }

    [TestMethod]
    public void IsRpcSuccessResponse_ShouldParseStatusHeader()
    {
        Assert.IsTrue(SingleInstanceService.IsRpcSuccessResponse("SUCCESS empty"));
        Assert.IsTrue(SingleInstanceService.IsRpcSuccessResponse("SUCCESS text hello"));
        Assert.IsTrue(SingleInstanceService.IsRpcSuccessResponse("  success"));
        Assert.IsFalse(SingleInstanceService.IsRpcSuccessResponse("FAILURE empty"));
        Assert.IsFalse(SingleInstanceService.IsRpcSuccessResponse("ERR text 不存在函数 exit"));
        Assert.IsFalse(SingleInstanceService.IsRpcSuccessResponse("SUCCESSFUL"));
        Assert.IsFalse(SingleInstanceService.IsRpcSuccessResponse(null));
        Assert.IsFalse(SingleInstanceService.IsRpcSuccessResponse(""));
    }
}
