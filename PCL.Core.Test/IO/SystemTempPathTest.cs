using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.IO;

namespace PCL.Core.Test.IO;

[TestClass]
public class SystemTempPathTest
{
    private static readonly string[] DefaultRoots =
    [
        @"C:\Users\Alice\AppData\Local\Temp\",
        @"C:\Windows\Temp"
    ];

    [TestMethod]
    [DataRow(@"C:\Users\Alice\AppData\Local\Temp")]
    [DataRow(@"C:\Users\Alice\AppData\Local\Temp\")]
    [DataRow(@"C:\Users\Alice\AppData\Local\Temp\.minecraft")]
    [DataRow(@"c:\users\alice\appdata\local\temp\versions\1.21\")]
    [DataRow(@"C:/Users/Alice/AppData/Local/Temp/installer.jar")]
    [DataRow(@"C:\Windows\Temp")]
    [DataRow(@"C:\Windows\Temp\modpack.zip")]
    [DataRow(@"C:\Users\OtherUser\AppData\Local\Temp\pack")]
    [DataRow(@"C:\Users\Alice\AppData\Local\Other\..\Temp\mc")]
    public void IsSystemTempPath_MatchesTempDirectoryAndDescendants(string path)
    {
        Assert.IsTrue(Directories.IsSystemTempPath(path, DefaultRoots, static p => p));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow(@"D:\Games\Minecraft\.minecraft")]
    [DataRow(@"C:\Users\Alice\AppData\Roaming\.minecraft")]
    [DataRow(@"C:\Users\Alice\AppData\Local\Temp2\.minecraft")]
    [DataRow(@"C:\Users\Alice\AppData\Local\TempGames\pack.zip")]
    [DataRow(@"C:\Users\Alice\AppData\Local\Temporary\mc")]
    [DataRow(@"C:\Windows\TempBackup\mc")]
    [DataRow(@"C:\Users\Alice\AppData\Local\Temp\..\MyMinecraft")]
    [DataRow(@"D:\MyData\Temp\mc")]
    public void IsSystemTempPath_AllowsNonTempAndSiblingPrefixPaths(string? path)
    {
        Assert.IsFalse(Directories.IsSystemTempPath(path, DefaultRoots, static p => p));
    }

    [TestMethod]
    public void IsSystemTempPath_HandlesCustomTempRootAndRejectsDriveRootTemp()
    {
        var roots = new[] { @"C:\", @"E:\CustomTemp\" };
        Assert.IsTrue(Directories.IsSystemTempPath(@"E:\CustomTemp", roots, static p => p));
        Assert.IsTrue(Directories.IsSystemTempPath(@"E:\CustomTemp\versions\1.20.1", roots, static p => p));
        Assert.IsFalse(Directories.IsSystemTempPath(@"E:\CustomTempExtra\versions", roots, static p => p));
        Assert.IsFalse(Directories.IsSystemTempPath(@"C:\Games\.minecraft", roots, static p => p));
    }

    [TestMethod]
    public void IsSystemTempPath_MatchesAcrossShortAndLongPathForms()
    {
        static string FakeLongPath(string p) =>
            p.Replace(@"D:\MYLONG~1\Temp", @"D:\MyLongTempRoot\Temp", StringComparison.OrdinalIgnoreCase);

        var roots = new[] { @"D:\MYLONG~1\Temp\" };
        Assert.IsTrue(Directories.IsSystemTempPath(@"D:\MyLongTempRoot\Temp\new-folder\pack.zip", roots, FakeLongPath));
        Assert.IsTrue(Directories.IsSystemTempPath(@"D:\MYLONG~1\Temp\new-folder\pack.zip", [@"D:\MyLongTempRoot\Temp"], FakeLongPath));
        Assert.IsFalse(Directories.IsSystemTempPath(@"D:\MyLongTempRoot\TempOther\pack.zip", roots, FakeLongPath));
    }

    [TestMethod]
    public void IsSystemTempPath_MatchesActualSystemTempPath()
    {
        var realTemp = Path.GetTempPath();
        Assert.IsTrue(Directories.IsSystemTempPath(realTemp));
        Assert.IsTrue(Directories.IsSystemTempPath(Path.Combine(realTemp, "pcl-test-version", "1.21")));
    }

    [TestMethod]
    public void IsSystemTempPath_ReturnsFalseForInvalidPathCharacters()
    {
        Assert.IsFalse(Directories.IsSystemTempPath("C:\\bad\0path", DefaultRoots, static p => p));
    }
}
