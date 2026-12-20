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
