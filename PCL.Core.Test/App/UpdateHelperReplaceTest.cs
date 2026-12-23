using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Essentials;

namespace PCL.Core.Test.App;

[TestClass]
public class UpdateHelperReplaceTest
{
    private string _root = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "pcl-moon-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, true); }
            catch { }
        }
    }

    [TestMethod]
    public void Replace_ShouldOverwriteTargetAndCleanupTempFiles()
    {
        var source = Path.Combine(_root, "source.exe");
        var target = Path.Combine(_root, "target.exe");
        File.WriteAllText(target, "old-version-bytes");
        File.WriteAllText(source, "new-version-bytes-12345");

        var ex = UpdateHelper.Replace(source, target, maxAttempts: 5, initialDelayMs: 10);

        Assert.IsNull(ex);
        Assert.AreEqual("new-version-bytes-12345", File.ReadAllText(target));
        Assert.AreEqual(2, Directory.GetFiles(_root).Length);
    }

    [TestMethod]
    public void Replace_ShouldRetryAndSucceedAfterTransientLock()
    {
        var source = Path.Combine(_root, "source.exe");
        var target = Path.Combine(_root, "target.exe");
        File.WriteAllText(target, "old-version");
        File.WriteAllText(source, "new-version-after-retry");

        using var lockAcquired = new ManualResetEventSlim(false);
        var holder = Task.Run(() =>
        {
            using var fs = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            lockAcquired.Set();
            Thread.Sleep(250);
        });

        Assert.IsTrue(lockAcquired.Wait(TimeSpan.FromSeconds(5)));
        var ex = UpdateHelper.Replace(source, target, maxAttempts: 15, initialDelayMs: 40);
        holder.Wait();

        Assert.IsNull(ex);
        Assert.AreEqual("new-version-after-retry", File.ReadAllText(target));
        Assert.AreEqual(2, Directory.GetFiles(_root).Length);
    }

    [TestMethod]
    public void Replace_ShouldPreserveOriginalTargetWhenLockedThroughout()
    {
        var source = Path.Combine(_root, "source.exe");
        var target = Path.Combine(_root, "target.exe");
        File.WriteAllText(target, "original-content");
        File.WriteAllText(source, "replacement-content");

        Exception? ex;
        using (var fs = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ex = UpdateHelper.Replace(source, target, maxAttempts: 3, initialDelayMs: 20);
        }

        Assert.IsNotNull(ex);
        Assert.AreEqual("original-content", File.ReadAllText(target));
        Assert.AreEqual(2, Directory.GetFiles(_root).Length);
    }

    [TestMethod]
    public void Replace_ShouldReturnFileNotFoundWhenSourceMissing()
    {
        var source = Path.Combine(_root, "missing.exe");
        var target = Path.Combine(_root, "target.exe");
        File.WriteAllText(target, "keep-me");

        var ex = UpdateHelper.Replace(source, target, maxAttempts: 2, initialDelayMs: 10);

        Assert.IsInstanceOfType<FileNotFoundException>(ex);
        Assert.AreEqual("keep-me", File.ReadAllText(target));
    }

    [TestMethod]
    public void Replace_ShouldCreateTargetWhenTargetDoesNotExist()
    {
        var source = Path.Combine(_root, "source.exe");
        var target = Path.Combine(_root, "new-target.exe");
        File.WriteAllText(source, "brand-new-binary");

        var ex = UpdateHelper.Replace(source, target, maxAttempts: 3, initialDelayMs: 10);

        Assert.IsNull(ex);
        Assert.AreEqual("brand-new-binary", File.ReadAllText(target));
        Assert.AreEqual(2, Directory.GetFiles(_root).Length);
    }

    [TestMethod]
    public void FailureReasonEncoding_ShouldRoundTripAndKeepLegacyPlainText()
    {
        var message = "拒绝访问 \"D:\\Minecraft\\PCL-MOON.exe\"\r\n第二行原因";
        var encoded = UpdateHelper.EncodeFailureReason(message);
        Assert.IsFalse(encoded.Contains(' '));
        Assert.IsFalse(encoded.Contains('"'));
        Assert.IsFalse(encoded.Contains('\n'));
        Assert.AreEqual(message, UpdateHelper.DecodeFailureReason(encoded));

        var longMessage = new string('错', 600);
        var decodedLong = UpdateHelper.DecodeFailureReason(UpdateHelper.EncodeFailureReason(longMessage));
        Assert.IsTrue(decodedLong.Length <= 513);
        Assert.IsTrue(decodedLong.EndsWith("…"));

        Assert.AreEqual("fail", UpdateHelper.DecodeFailureReason("fail"));
        Assert.AreEqual("Access denied", UpdateHelper.DecodeFailureReason("Access denied"));
        Assert.AreEqual("b64:!!!invalid!!!", UpdateHelper.DecodeFailureReason("b64:!!!invalid!!!"));
        Assert.AreEqual(string.Empty, UpdateHelper.DecodeFailureReason(""));
    }
}
