using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class PackUpdateWorkflowTest
{
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        var baseDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "test", "pack-update-simplify", "unit"));
        _root = Path.Combine(baseDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (!Directory.Exists(_root)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(_root, true);
        }
        catch { }
    }

    [TestMethod]
    public void PlatformAndNetdiskPathsAreDeterministicAndSanitized()
    {
        var p1 = PackUpdateDownloadPaths.BuildPlatformTarget(_root, "modrinth", "AbCd1234", "v1", "deadbeef", "bad:name*?.mrpack");
        var p2 = PackUpdateDownloadPaths.BuildPlatformTarget(_root, "modrinth", "AbCd1234", "v1", "deadbeef", "bad:name*?.mrpack");
        Assert.AreEqual(p1.FilePath, p2.FilePath);
        Assert.IsTrue(p1.FilePath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(p1.FilePath.StartsWith(p1.ManagedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        var n1 = PackUpdateDownloadPaths.BuildNetdiskTarget(_root, NetdiskProviderKind.Quark, "fid-1", "client pack.zip", 1024);
        var n2 = PackUpdateDownloadPaths.BuildNetdiskTarget(_root, NetdiskProviderKind.Quark, "fid-1", "client pack.zip", 1024);
        var n3 = PackUpdateDownloadPaths.BuildNetdiskTarget(_root, NetdiskProviderKind.Quark, "fid-1", "client pack.zip", 2048);
        Assert.AreEqual(n1.FilePath, n2.FilePath);
        Assert.AreNotEqual(n1.SubDir, n3.SubDir);

        Assert.ThrowsExactly<InvalidDataException>(() =>
            PackUpdateDownloadPaths.BuildPlatformTarget(_root, "modrinth", "AbCd1234", "v1", "deadbeef", "pack.exe"));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            PackUpdateDownloadPaths.BuildNetdiskTarget(_root, NetdiskProviderKind.Baidu, "fid-2", "pack.txt", 100));
    }

    [TestMethod]
    public void CacheReuseChecksIntegrityAndPartFiles()
    {
        var target = PackUpdateDownloadPaths.BuildPlatformTarget(_root, "modrinth", "AbCd1234", "v1", "h1", "pack.mrpack");
        Directory.CreateDirectory(target.SubDir);
        var payload = Encoding.UTF8.GetBytes("hello-pack");
        File.WriteAllBytes(target.FilePath, payload);
        var sha256 = Convert.ToHexString(SHA256.HashData(payload));
        var md5 = Convert.ToHexString(MD5.HashData(payload));

        Assert.IsTrue(PackUpdateDownloadPaths.CanReusePlatformFile(target.FilePath, sha256, HashAlgorithmName.SHA256));
        Assert.IsFalse(PackUpdateDownloadPaths.CanReusePlatformFile(target.FilePath, new string('0', 64), HashAlgorithmName.SHA256));

        Assert.IsTrue(PackUpdateDownloadPaths.CanReuseNetdiskFile(target.FilePath, payload.Length, md5));
        Assert.IsFalse(PackUpdateDownloadPaths.CanReuseNetdiskFile(target.FilePath, 0));
        Assert.IsFalse(PackUpdateDownloadPaths.CanReuseNetdiskFile(target.FilePath, payload.Length + 1));

        File.WriteAllText(target.FilePath + ".part", "partial");
        Assert.IsFalse(PackUpdateDownloadPaths.CanReuseNetdiskFile(target.FilePath, payload.Length, md5));
        File.Delete(target.FilePath + ".part");
        File.WriteAllText(target.FilePath + ".chunks", "chunks");
        Assert.IsFalse(PackUpdateDownloadPaths.CanReuseNetdiskFile(target.FilePath, payload.Length, md5));
    }

    [TestMethod]
    public void CleanupNeverDeletesManualOrUnsafePaths()
    {
        var managedRoot = PackUpdateDownloadPaths.ManagedRoot(_root);
        var manualFile = Path.Combine(_root, "manual.zip");
        File.WriteAllText(manualFile, "user");
        Assert.AreEqual(ArchiveCleanupStatus.NotApplicable,
            PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(manualFile, false, managedRoot).Status);
        Assert.IsTrue(File.Exists(manualFile));

        var traversal = Path.Combine(managedRoot, "..", "manual.zip");
        Assert.AreEqual(ArchiveCleanupStatus.RefusedUnsafePath,
            PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(traversal, true, managedRoot).Status);
        Assert.IsTrue(File.Exists(manualFile));

        var target = PackUpdateDownloadPaths.BuildPlatformTarget(_root, "modrinth", "AbCd1234", "v1", "h1", "pack.zip");
        Directory.CreateDirectory(target.SubDir);
        File.WriteAllText(target.FilePath + ".txt", "not-archive");
        Assert.AreEqual(ArchiveCleanupStatus.RefusedUnsafePath,
            PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(target.FilePath + ".txt", true, managedRoot).Status);
        Assert.IsTrue(File.Exists(target.FilePath + ".txt"));
    }

    [TestMethod]
    public void CleanupDeletesManagedReadOnlyFileSidecarsAndEmptyDirsButKeepsManagedRoot()
    {
        var target = PackUpdateDownloadPaths.BuildNetdiskTarget(_root, NetdiskProviderKind.Pan123, "k1", "pack.zip", 10);
        Directory.CreateDirectory(target.SubDir);
        File.WriteAllText(target.FilePath, "0123456789");
        File.SetAttributes(target.FilePath, FileAttributes.ReadOnly);
        File.WriteAllText(target.FilePath + ".part", "p");
        File.WriteAllText(target.FilePath + ".chunks", "c");
        File.WriteAllText(target.FilePath + ".partial", "t");

        var result = PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(target.FilePath, true, target.ManagedRoot);
        Assert.AreEqual(ArchiveCleanupStatus.Deleted, result.Status);
        Assert.IsFalse(File.Exists(target.FilePath));
        Assert.IsFalse(File.Exists(target.FilePath + ".part"));
        Assert.IsFalse(File.Exists(target.FilePath + ".chunks"));
        Assert.IsFalse(File.Exists(target.FilePath + ".partial"));
        Assert.IsFalse(Directory.Exists(target.SubDir));
        Assert.IsTrue(Directory.Exists(target.ManagedRoot));

        Assert.AreEqual(ArchiveCleanupStatus.AlreadyMissing,
            PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(target.FilePath, true, target.ManagedRoot).Status);
    }

    [TestMethod]
    public void CleanupRefusesLockedFileWithoutThrowing()
    {
        var target = PackUpdateDownloadPaths.BuildPlatformTarget(_root, "curseforge", "123", "1", "h1", "locked.zip");
        Directory.CreateDirectory(target.SubDir);
        File.WriteAllText(target.FilePath, "locked");
        using var lockStream = new FileStream(target.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(target.FilePath, true, target.ManagedRoot, maxAttempts: 2, retryDelayMs: 10);
        Assert.AreEqual(ArchiveCleanupStatus.Failed, result.Status);
        Assert.IsTrue(File.Exists(target.FilePath));
    }

    [TestMethod]
    public void CoordinatorEnforcesStrictOrderOnSuccessAndDeleteOld()
    {
        var (req, target) = PrepareScenario(isDownloaded: true, keepOldSelected: true);
        var events = new List<string>();
        var result = PackUpdateCompletionCoordinator.Execute(
            req,
            isOldRunning: _ => false,
            promptDeleteOld: msg =>
            {
                Assert.IsFalse(File.Exists(target.FilePath), "安装包应在询问删除旧版本前已清理。");
                StringAssert.Contains(msg, "已自动删除");
                events.Add("PromptDeleteOld");
                return true;
            },
            onVerifiedReady: () => events.Add("VerifiedReady"),
            isReady: (folder, name) => { events.Add("IsReady"); return InstancePlayerData.IsReady(folder, name); },
            copyData: (oldIndie, newFolder) => { events.Add("Copy"); return InstancePlayerData.Copy(oldIndie, newFolder); },
            writeReceipt: (newFolder, receipt) => { events.Add("WriteReceipt"); InstancePlayerData.WriteReceipt(newFolder, receipt); },
            deleteOld: (oldFolder, newFolder, newName, requested, shared) =>
            {
                events.Add("DeleteOld");
                InstancePlayerData.DeleteOldIfSafe(oldFolder, newFolder, newName, requested, shared);
            });

        CollectionAssert.AreEqual(new[] { "IsReady", "Copy", "WriteReceipt", "VerifiedReady", "PromptDeleteOld", "DeleteOld" }, events);
        Assert.IsTrue(result.UpdateSucceeded);
        Assert.AreEqual(ArchiveCleanupStatus.Deleted, result.ArchiveCleanup.Status);
        Assert.AreEqual(OldVersionDeleteOutcome.Deleted, result.OldDeleteOutcome);
        Assert.AreEqual(req.NewName, result.SelectedInstanceName);
        Assert.IsFalse(Directory.Exists(req.OldFolder));
        Assert.IsTrue(Directory.Exists(req.NewFolder));
        Assert.IsFalse(result.IsErrorHint);
        Assert.IsFalse(result.IsWarningHint);
    }

    [TestMethod]
    public void CoordinatorRespectsKeepOldAndRunningChecksAndDeleteFailure()
    {
        var (reqKeep, targetKeep) = PrepareScenario(isDownloaded: true, keepOldSelected: true);
        var kept = PackUpdateCompletionCoordinator.Execute(reqKeep, _ => false, _ => false);
        Assert.IsTrue(kept.UpdateSucceeded);
        Assert.IsFalse(File.Exists(targetKeep.FilePath));
        Assert.IsTrue(Directory.Exists(reqKeep.OldFolder));
        Assert.AreEqual(OldVersionDeleteOutcome.KeptByUser, kept.OldDeleteOutcome);
        Assert.AreEqual(reqKeep.OldName, kept.SelectedInstanceName);

        var (reqRun1, _) = PrepareScenario(isDownloaded: true, keepOldSelected: false);
        var prompted = false;
        var blockedBefore = PackUpdateCompletionCoordinator.Execute(reqRun1, _ => true, _ => { prompted = true; return true; });
        Assert.IsFalse(prompted);
        Assert.AreEqual(OldVersionDeleteOutcome.BlockedRunning, blockedBefore.OldDeleteOutcome);
        Assert.IsTrue(blockedBefore.IsWarningHint);
        Assert.IsTrue(Directory.Exists(reqRun1.OldFolder));

        var (reqRun2, _) = PrepareScenario(isDownloaded: true, keepOldSelected: false);
        var checks = 0;
        var blockedToctou = PackUpdateCompletionCoordinator.Execute(reqRun2, _ => ++checks >= 2, _ => true);
        Assert.AreEqual(OldVersionDeleteOutcome.BlockedRunning, blockedToctou.OldDeleteOutcome);
        Assert.IsTrue(Directory.Exists(reqRun2.OldFolder));

        var (reqFail, _) = PrepareScenario(isDownloaded: true, keepOldSelected: false);
        var deleteFailed = PackUpdateCompletionCoordinator.Execute(
            reqFail, _ => false, _ => true,
            deleteOld: (_, _, _, _, _) => throw new IOException("disk locked"));
        Assert.IsTrue(deleteFailed.UpdateSucceeded);
        Assert.AreEqual(OldVersionDeleteOutcome.DeleteFailed, deleteFailed.OldDeleteOutcome);
        Assert.IsTrue(deleteFailed.IsWarningHint);
        Assert.IsTrue(Directory.Exists(reqFail.OldFolder));
    }

    [TestMethod]
    public void CoordinatorKeepsArchiveAndOldWhenVerificationFails()
    {
        var (req, target) = PrepareScenario(isDownloaded: true, keepOldSelected: false);
        var prompted = false;
        var notReady = PackUpdateCompletionCoordinator.Execute(
            req, _ => false, _ => { prompted = true; return true; },
            isReady: (_, _) => false);
        Assert.IsFalse(notReady.UpdateSucceeded);
        Assert.IsFalse(prompted);
        Assert.IsTrue(File.Exists(target.FilePath));
        Assert.IsTrue(Directory.Exists(req.OldFolder));
        Assert.AreEqual(req.OldName, notReady.SelectedInstanceName);
        Assert.IsTrue(notReady.IsErrorHint);

        var badReceipt = PackUpdateCompletionCoordinator.Execute(
            req, _ => false, _ => { prompted = true; return true; },
            copyData: (src, dst) => new MigrationReceipt(false, src, dst, []));
        Assert.IsFalse(badReceipt.UpdateSucceeded);
        Assert.IsFalse(prompted);
        Assert.IsTrue(File.Exists(target.FilePath));
        Assert.IsTrue(Directory.Exists(req.OldFolder));
    }

    [TestMethod]
    public void ManualArchiveIsPreservedAndPreConfirmCopyHasNoLegacyText()
    {
        var (req, target) = PrepareScenario(isDownloaded: false, keepOldSelected: false);
        var result = PackUpdateCompletionCoordinator.Execute(req, _ => false, _ => false);
        Assert.IsTrue(result.UpdateSucceeded);
        Assert.AreEqual(ArchiveCleanupStatus.NotApplicable, result.ArchiveCleanup.Status);
        Assert.IsTrue(File.Exists(target.FilePath));

        var msg = PackUpdateCompletionCoordinator.BuildPreUpdateConfirmMessage(
            new PackIdentity { Name = "Pack", Version = "1.0" },
            new PackIdentity { Name = "Pack", Version = "2.0" },
            target.FilePath, "Pack 2.0", PackProjectMatch.SameProject, true, false);
        Assert.IsFalse(msg.Contains("你选择了完成后删除旧版本", StringComparison.Ordinal));
        StringAssert.Contains(msg, "自动删除本次下载的安装包");
    }

    private (PackUpdateCompletionRequest Request, PackUpdateDownloadTarget Target) PrepareScenario(bool isDownloaded, bool keepOldSelected)
    {
        var mcDir = Path.Combine(_root, "mc-" + Guid.NewGuid().ToString("N")[..6]);
        var oldName = "OldPack";
        var newName = "NewPack";
        var oldFolder = Path.Combine(mcDir, "versions", oldName);
        var newFolder = Path.Combine(mcDir, "versions", newName);
        Directory.CreateDirectory(oldFolder);
        Directory.CreateDirectory(newFolder);
        File.WriteAllText(Path.Combine(oldFolder, "options.txt"), "lang:zh_cn");
        File.WriteAllText(Path.Combine(newFolder, newName + ".json"), "{\"id\":\"NewPack\"}");

        var target = PackUpdateDownloadPaths.BuildPlatformTarget(_root, "modrinth", "AbCd1234", Guid.NewGuid().ToString("N")[..8], "h", "pack.mrpack");
        Directory.CreateDirectory(target.SubDir);
        File.WriteAllText(target.FilePath, "archive");
        var req = new PackUpdateCompletionRequest(
            oldFolder, oldFolder, oldName, newFolder, newName, mcDir, keepOldSelected,
            target.FilePath, isDownloaded, isDownloaded ? target.ManagedRoot : null);
        return (req, target);
    }
}
