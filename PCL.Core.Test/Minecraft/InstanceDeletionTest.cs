using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft;

namespace PCL.Core.Test.Minecraft;

[TestClass]
public sealed class InstanceDeletionTest
{
    private string _tempRoot = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pcl_instance_del_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (!Directory.Exists(_tempRoot))
            return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(_tempRoot, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(entry);
                if (attrs.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
            }
        }

        try
        {
            Directory.Delete(_tempRoot, true);
        }
        catch
        {
        }
    }

    [TestMethod]
    public void TrackerNormalizesPathsAndPreventsReentrantDeletion()
    {
        var tracker = new InstanceDeletionTracker();
        Assert.IsFalse(tracker.HasActiveDeletions);
        Assert.AreEqual(string.Empty, InstanceDeletionTracker.NormalizePath("   "));
        Assert.IsFalse(tracker.TryBegin("   "));

        var basePath = Path.Combine(_tempRoot, "versions", "MyPack");
        var trailingSlash = basePath + Path.DirectorySeparatorChar;
        var altUpper = basePath.ToUpperInvariant() + "/";
        var relative = Path.Combine(_tempRoot, "versions", "sub", "..", "MyPack");

        Assert.IsTrue(string.Equals(
            InstanceDeletionTracker.NormalizePath(trailingSlash),
            InstanceDeletionTracker.NormalizePath(altUpper),
            StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(
            InstanceDeletionTracker.NormalizePath(basePath),
            InstanceDeletionTracker.NormalizePath(relative));

        Assert.IsTrue(tracker.TryBegin(trailingSlash));
        Assert.IsTrue(tracker.HasActiveDeletions);
        Assert.IsTrue(tracker.IsDeleting(altUpper));
        Assert.IsTrue(tracker.IsDeleting(relative));
        Assert.IsFalse(tracker.TryBegin(altUpper));

        tracker.End(altUpper);
        Assert.IsFalse(tracker.HasActiveDeletions);
        Assert.IsFalse(tracker.IsDeleting(basePath));
        Assert.IsTrue(tracker.TryBegin(basePath));
        tracker.End(basePath);
    }

    [TestMethod]
    public void DeletePermanentlyRemovesTreeAndReportsMonotonicProgress()
    {
        var root = Path.Combine(_tempRoot, "pack");
        var nested = Path.Combine(root, "mods", "sub");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(root, "pack.json"), "{}");
        File.WriteAllText(Path.Combine(root, "readme.txt"), "hi");
        File.WriteAllText(Path.Combine(nested, "mod.jar"), "jar");

        var reports = new List<(int Done, int Total)>();
        InstanceDirectoryDeleter.DeletePermanently(root, (done, total) => reports.Add((done, total)));

        Assert.IsFalse(Directory.Exists(root));
        Assert.IsNotEmpty(reports);
        var expectedTotal = reports[0].Total;
        Assert.AreEqual(3, expectedTotal);
        for (var i = 0; i < reports.Count; i++)
        {
            Assert.AreEqual(expectedTotal, reports[i].Total);
            Assert.AreEqual(i + 1, reports[i].Done);
        }
    }

    [TestMethod]
    public void DeletePermanentlyHandlesReadOnlyFilesAndDirectories()
    {
        var root = Path.Combine(_tempRoot, "readonly-pack");
        var subDir = Path.Combine(root, "config");
        Directory.CreateDirectory(subDir);
        var readOnlyFile = Path.Combine(subDir, "locked.cfg");
        File.WriteAllText(readOnlyFile, "data");
        File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);
        File.SetAttributes(subDir, FileAttributes.ReadOnly);

        InstanceDirectoryDeleter.DeletePermanently(root);

        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public void DeletePermanentlyIsIdempotentWhenDirectoryMissing()
    {
        var missing = Path.Combine(_tempRoot, "does-not-exist");
        InstanceDirectoryDeleter.DeletePermanently(missing);
        InstanceDirectoryDeleter.DeletePermanently("   ");
    }

    [TestMethod]
    public void DeletePermanentlyHonorsCancellationToken()
    {
        var root = Path.Combine(_tempRoot, "cancel-pack");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(root, "b.txt"), "b");
        File.WriteAllText(Path.Combine(root, "c.txt"), "c");

        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                InstanceDirectoryDeleter.DeletePermanently(root, cancellationToken: preCancelled.Token));
        }

        Assert.IsTrue(Directory.Exists(root));

        using var midCts = new CancellationTokenSource();
        var callbackCount = 0;
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            InstanceDirectoryDeleter.DeletePermanently(
                root,
                (_, _) =>
                {
                    callbackCount++;
                    if (callbackCount == 1)
                        midCts.Cancel();
                },
                midCts.Token));

        Assert.AreEqual(1, callbackCount);
        Assert.IsTrue(Directory.Exists(root));
    }

    [TestMethod]
    public void DeletePermanentlyDoesNotTraverseIntoDirectoryJunctions()
    {
        var externalTarget = Path.Combine(_tempRoot, "external-saves");
        Directory.CreateDirectory(externalTarget);
        var sentinel = Path.Combine(externalTarget, "world.dat");
        File.WriteAllText(sentinel, "precious-save");

        var root = Path.Combine(_tempRoot, "junction-pack");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "instance.json"), "{}");
        var junctionPath = Path.Combine(root, "saves");

        CreateJunction(junctionPath, externalTarget);

        InstanceDirectoryDeleter.DeletePermanently(root);

        Assert.IsFalse(Directory.Exists(root));
        Assert.IsFalse(Directory.Exists(junctionPath));
        Assert.IsTrue(Directory.Exists(externalTarget));
        Assert.IsTrue(File.Exists(sentinel));
        Assert.AreEqual("precious-save", File.ReadAllText(sentinel));
    }

    [TestMethod]
    public void DeletePermanentlyDoesNotTraverseWhenRootIsJunction()
    {
        var externalTarget = Path.Combine(_tempRoot, "external-root-target");
        Directory.CreateDirectory(externalTarget);
        var sentinel = Path.Combine(externalTarget, "keep.txt");
        File.WriteAllText(sentinel, "keep");

        var junctionRoot = Path.Combine(_tempRoot, "root-junction");
        CreateJunction(junctionRoot, externalTarget);

        var reported = false;
        InstanceDirectoryDeleter.DeletePermanently(junctionRoot, (done, total) =>
        {
            reported = done == 1 && total == 1;
        });

        Assert.IsTrue(reported);
        Assert.IsFalse(Directory.Exists(junctionRoot));
        Assert.IsTrue(Directory.Exists(externalTarget));
        Assert.IsTrue(File.Exists(sentinel));
    }

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.IsNotNull(process);
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
    }
}
