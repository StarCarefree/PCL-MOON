using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PCL.Core.Minecraft.Launcher;

public sealed record PackUpdateDownloadTarget(string ManagedRoot, string SubDir, string FilePath);

public enum ArchiveCleanupStatus
{
    NotApplicable,
    Deleted,
    AlreadyMissing,
    RefusedUnsafePath,
    Failed
}

public sealed record ArchiveCleanupResult(ArchiveCleanupStatus Status, string? ErrorMessage = null);

public enum OldVersionDeleteOutcome
{
    Deleted,
    KeptByUser,
    BlockedRunning,
    DeleteFailed
}

public sealed record PackUpdateCompletionRequest(
    string OldFolder,
    string OldIndie,
    string OldName,
    string NewFolder,
    string NewName,
    string SharedFolder,
    bool KeepOldSelected,
    string? ArchivePath,
    bool IsDownloadedArchive,
    string? ManagedArchiveRoot);

public sealed record PackUpdateCompletionResult(
    bool UpdateSucceeded,
    ArchiveCleanupResult ArchiveCleanup,
    OldVersionDeleteOutcome OldDeleteOutcome,
    string SelectedInstanceName,
    string HintMessage,
    bool IsErrorHint,
    bool IsWarningHint,
    string? FailureReason = null);

public static class PackUpdateDownloadPaths
{
    public static string ManagedRoot(string cacheRoot)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot))
            throw new ArgumentException("下载缓存目录不能为空。", nameof(cacheRoot));
        return Path.GetFullPath(Path.Combine(cacheRoot, "pack-update"));
    }

    public static PackUpdateDownloadTarget BuildPlatformTarget(
        string cacheRoot,
        string source,
        string projectId,
        string versionId,
        string hash,
        string fileName)
    {
        var managedRoot = ManagedRoot(cacheRoot);
        var safeFileName = SanitizeArchiveFileName(fileName);
        var hashKey = ShortSha256($"{source}|{projectId}|{versionId}|{hash}", 16);
        var relativeSubDir = $"platform/{hashKey}";
        var filePath = PackCatalog.SafePath(managedRoot, $"{relativeSubDir}/{safeFileName}");
        var subDir = Path.GetDirectoryName(filePath)!;
        return new PackUpdateDownloadTarget(managedRoot, subDir, filePath);
    }

    public static PackUpdateDownloadTarget BuildNetdiskTarget(
        string cacheRoot,
        NetdiskProviderKind kind,
        string shareKey,
        string fileName,
        long expectedSize)
    {
        var managedRoot = ManagedRoot(cacheRoot);
        var safeFileName = SanitizeArchiveFileName(fileName);
        var providerKey = kind switch
        {
            NetdiskProviderKind.Pan123 => "pan123",
            NetdiskProviderKind.Baidu => "baidu",
            _ => "quark"
        };
        var hashKey = ShortSha256($"{shareKey}|{fileName}|{expectedSize}", 24);
        var relativeSubDir = $"netdisk/{providerKey}/{hashKey}";
        var filePath = PackCatalog.SafePath(managedRoot, $"{relativeSubDir}/{safeFileName}");
        var subDir = Path.GetDirectoryName(filePath)!;
        return new PackUpdateDownloadTarget(managedRoot, subDir, filePath);
    }

    public static bool CanReusePlatformFile(string path, string expectedHash, HashAlgorithmName algorithm)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(expectedHash) || !File.Exists(path))
            return false;
        try
        {
            if (IsReparsePoint(path)) return false;
            var actual = ComputeHash(path, algorithm);
            return actual.Equals(expectedHash.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool CanReuseNetdiskFile(string path, long expectedSize, string? expectedMd5 = null)
    {
        if (expectedSize <= 0 || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        if (File.Exists(path + ".part") || File.Exists(path + ".chunks"))
            return false;
        try
        {
            if (IsReparsePoint(path)) return false;
            var info = new FileInfo(path);
            if (info.Length != expectedSize) return false;
            if (!string.IsNullOrWhiteSpace(expectedMd5))
            {
                var actual = ComputeHash(path, HashAlgorithmName.MD5);
                return actual.Equals(expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsArchiveExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mrpack", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeArchiveFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidDataException("下载文件名不能为空。");
        var rawName = fileName.Replace('\\', '/');
        rawName = rawName[(rawName.LastIndexOf('/') + 1)..];
        if (!IsArchiveExtension(rawName))
            throw new InvalidDataException("下载文件名必须为 .zip 或 .mrpack 整合包。");

        var ext = Path.GetExtension(rawName);
        var stem = Path.GetFileNameWithoutExtension(rawName);
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(stem.Select(ch => ch < ' ' || invalid.Contains(ch) ? '_' : ch).ToArray())
            .Trim()
            .TrimEnd('.', ' ');
        if (cleaned.Length == 0) cleaned = "pack";
        var maxStem = Math.Max(1, 160 - ext.Length);
        if (cleaned.Length > maxStem) cleaned = cleaned[..maxStem].TrimEnd('.', ' ');
        if (cleaned.Length == 0) cleaned = "pack";
        return cleaned + ext;
    }

    private static string ShortSha256(string raw, int length)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return hex[..length];
    }

    private static string ComputeHash(string path, HashAlgorithmName algorithm)
    {
        using var input = File.OpenRead(path);
        using var hasher = IncrementalHash.CreateHash(algorithm);
        var buffer = new byte[131072];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            hasher.AppendData(buffer, 0, read);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}

public static class PackUpdateArchiveCleanup
{
    private static readonly string[] SidecarSuffixes = [".partial", ".part", ".chunks"];

    public static bool CanDeleteDownloadedArchive(
        string? archivePath,
        bool isDownloadedArchive,
        string? managedRootDirectory)
    {
        if (!isDownloadedArchive || string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(managedRootDirectory))
            return false;

        string fullArchive;
        string fullRoot;
        try
        {
            fullArchive = Path.GetFullPath(archivePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullRoot = Path.GetFullPath(managedRootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        if (fullArchive.Length == 0 || fullRoot.Length == 0) return false;
        if (string.Equals(fullArchive, fullRoot, StringComparison.OrdinalIgnoreCase)) return false;

        var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        if (!fullArchive.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!PackUpdateDownloadPaths.IsArchiveExtension(fullArchive)) return false;

        // 防止受管目录下的文件或任一父目录被替换为符号链接/联接点而误删外部文件。
        try
        {
            for (var cursor = fullArchive;
                 cursor.Length >= fullRoot.Length;
                 cursor = Path.GetDirectoryName(cursor) ?? "")
            {
                if ((File.Exists(cursor) || Directory.Exists(cursor))
                    && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (string.Equals(cursor, fullRoot, StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    public static ArchiveCleanupResult TryDeleteDownloadedArchive(
        string? archivePath,
        bool isDownloadedArchive,
        string? managedRootDirectory,
        int maxAttempts = 3,
        int retryDelayMs = 150)
    {
        if (!isDownloadedArchive)
            return new ArchiveCleanupResult(ArchiveCleanupStatus.NotApplicable);

        if (!CanDeleteDownloadedArchive(archivePath, isDownloadedArchive, managedRootDirectory))
            return new ArchiveCleanupResult(ArchiveCleanupStatus.RefusedUnsafePath);

        var fullArchive = Path.GetFullPath(archivePath!);
        var fullRoot = Path.GetFullPath(managedRootDirectory!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var attempts = Math.Max(1, maxAttempts);
        var delay = Math.Max(0, retryDelayMs);

        if (!File.Exists(fullArchive))
        {
            CleanupSidecarsAndEmptyDirsBestEffort(fullArchive, fullRoot);
            return new ArchiveCleanupResult(ArchiveCleanupStatus.AlreadyMissing);
        }

        Exception? lastError = null;
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                ClearReadOnlyBestEffort(fullArchive);
                File.Delete(fullArchive);
                CleanupSidecarsAndEmptyDirsBestEffort(fullArchive, fullRoot);
                return new ArchiveCleanupResult(ArchiveCleanupStatus.Deleted);
            }
            catch (FileNotFoundException)
            {
                CleanupSidecarsAndEmptyDirsBestEffort(fullArchive, fullRoot);
                return new ArchiveCleanupResult(ArchiveCleanupStatus.AlreadyMissing);
            }
            catch (DirectoryNotFoundException)
            {
                return new ArchiveCleanupResult(ArchiveCleanupStatus.AlreadyMissing);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (i + 1 < attempts && delay > 0) Thread.Sleep(delay);
            }
            catch (Exception ex)
            {
                return new ArchiveCleanupResult(ArchiveCleanupStatus.Failed, ex.Message);
            }
        }

        return new ArchiveCleanupResult(ArchiveCleanupStatus.Failed, lastError?.Message);
    }

    private static void ClearReadOnlyBestEffort(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void CleanupSidecarsAndEmptyDirsBestEffort(string fullArchive, string fullRoot)
    {
        foreach (var suffix in SidecarSuffixes)
        {
            var sidecar = fullArchive + suffix;
            try
            {
                if (!File.Exists(sidecar)) continue;
                if ((File.GetAttributes(sidecar) & FileAttributes.ReparsePoint) != 0) continue;
                ClearReadOnlyBestEffort(sidecar);
                File.Delete(sidecar);
            }
            catch { }
        }

        var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        var dir = Path.GetDirectoryName(fullArchive);
        while (!string.IsNullOrEmpty(dir))
        {
            var normalizedDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedDir, fullRoot, StringComparison.OrdinalIgnoreCase)) break;
            if (!normalizedDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) break;
            try
            {
                if (!Directory.Exists(normalizedDir)) break;
                if ((File.GetAttributes(normalizedDir) & FileAttributes.ReparsePoint) != 0) break;
                if (Directory.EnumerateFileSystemEntries(normalizedDir).Any()) break;
                Directory.Delete(normalizedDir, false);
            }
            catch
            {
                break;
            }
            dir = Path.GetDirectoryName(normalizedDir);
        }
    }
}

public static class PackUpdateCompletionCoordinator
{
    public static PackUpdateCompletionResult Execute(
        PackUpdateCompletionRequest request,
        Func<string, bool> isOldRunning,
        Func<string, bool> promptDeleteOld,
        Action? onVerifiedReady = null,
        Func<string, string, bool>? isReady = null,
        Func<string, string, MigrationReceipt>? copyData = null,
        Action<string, MigrationReceipt>? writeReceipt = null,
        Action<string, string, string, bool, string?>? deleteOld = null,
        Func<string, bool>? tryBeginOldDelete = null,
        Action<string>? endOldDelete = null)
    {
        isReady ??= InstancePlayerData.IsReady;
        copyData ??= InstancePlayerData.Copy;
        writeReceipt ??= InstancePlayerData.WriteReceipt;
        deleteOld ??= (oldFolder, newFolder, newName, requested, shared) =>
            InstancePlayerData.DeleteOldIfSafe(oldFolder, newFolder, newName, requested, shared);

        try
        {
            if (!isReady(request.NewFolder, request.NewName))
            {
                return new PackUpdateCompletionResult(
                    UpdateSucceeded: false,
                    ArchiveCleanup: new ArchiveCleanupResult(ArchiveCleanupStatus.NotApplicable),
                    OldDeleteOutcome: OldVersionDeleteOutcome.KeptByUser,
                    SelectedInstanceName: request.OldName,
                    HintMessage: "新版本还没准备好，旧版本已保留。",
                    IsErrorHint: true,
                    IsWarningHint: false,
                    FailureReason: "新版本未就绪");
            }

            var receipt = copyData(request.OldIndie, request.NewFolder);
            writeReceipt(request.NewFolder, receipt);
            if (!receipt.Verified)
                throw new IOException("玩家数据核对未通过。");
        }
        catch (Exception ex)
        {
            return new PackUpdateCompletionResult(
                UpdateSucceeded: false,
                ArchiveCleanup: new ArchiveCleanupResult(ArchiveCleanupStatus.NotApplicable),
                OldDeleteOutcome: OldVersionDeleteOutcome.KeptByUser,
                SelectedInstanceName: request.OldName,
                HintMessage: "新版本没有核对完成，旧版本已保留。",
                IsErrorHint: true,
                IsWarningHint: false,
                FailureReason: ex.Message);
        }

        onVerifiedReady?.Invoke();

        // 确认更新并核对成功后先清理本次下载的安装包，再询问是否删除旧版本。
        var cleanup = PackUpdateArchiveCleanup.TryDeleteDownloadedArchive(
            request.ArchivePath,
            request.IsDownloadedArchive,
            request.ManagedArchiveRoot);

        OldVersionDeleteOutcome oldOutcome;
        if (isOldRunning(request.OldFolder))
        {
            oldOutcome = OldVersionDeleteOutcome.BlockedRunning;
        }
        else if (!promptDeleteOld(BuildDeleteOldPromptMessage(request.OldName, request.NewName, cleanup)))
        {
            oldOutcome = OldVersionDeleteOutcome.KeptByUser;
        }
        else if (isOldRunning(request.OldFolder))
        {
            // 二次检查防止弹窗期间旧版本被启动。
            oldOutcome = OldVersionDeleteOutcome.BlockedRunning;
        }
        else
        {
            var acquired = tryBeginOldDelete is null || tryBeginOldDelete(request.OldFolder);
            if (!acquired)
            {
                oldOutcome = OldVersionDeleteOutcome.DeleteFailed;
            }
            else
            {
                try
                {
                    deleteOld(request.OldFolder, request.NewFolder, request.NewName, true, request.SharedFolder);
                    oldOutcome = OldVersionDeleteOutcome.Deleted;
                }
                catch
                {
                    oldOutcome = OldVersionDeleteOutcome.DeleteFailed;
                }
                finally
                {
                    endOldDelete?.Invoke(request.OldFolder);
                }
            }
        }

        var selected = oldOutcome == OldVersionDeleteOutcome.Deleted || !request.KeepOldSelected
            ? request.NewName
            : request.OldName;
        var hint = BuildCompletionHint(request.NewName, oldOutcome, request.KeepOldSelected, cleanup);
        var isWarning = oldOutcome is OldVersionDeleteOutcome.BlockedRunning or OldVersionDeleteOutcome.DeleteFailed
            || cleanup.Status == ArchiveCleanupStatus.Failed;
        return new PackUpdateCompletionResult(
            UpdateSucceeded: true,
            ArchiveCleanup: cleanup,
            OldDeleteOutcome: oldOutcome,
            SelectedInstanceName: selected,
            HintMessage: hint,
            IsErrorHint: false,
            IsWarningHint: isWarning);
    }

    public static string BuildPreUpdateConfirmMessage(
        PackIdentity installed,
        PackIdentity downloaded,
        string archivePath,
        string newName,
        PackProjectMatch match,
        bool isDownloadedArchive,
        bool keepOldSelected)
    {
        var projectCheck = match switch
        {
            PackProjectMatch.SameProject => "项目 ID 核对一致。",
            PackProjectMatch.NameMatch => "仅名称匹配，未能通过共同项目 ID 核实。请确认文件来自同一项目。",
            _ => "无法确认文件属于当前项目（可能离线或缺少元数据）。继续前请自行核实，选错包可能导致存档无法使用。"
        };
        var archiveNote = isDownloadedArchive
            ? "\n确认更新完成后，将自动删除本次下载的安装包，再询问你是否删除旧版本。"
            : "\n更新完成后将保留你选择的本地安装包，再询问你是否删除旧版本。";
        var selectionNote = keepOldSelected ? "\n若选择保留旧版本，完成后仍选中旧版本。" : "";
        return $"当前项目：{installed.Name} {installed.Version}\n"
             + $"文件项目：{downloaded.Name} {downloaded.Version}\n"
             + $"文件：{Path.GetFileName(archivePath)}\n"
             + $"{projectCheck}\n\n"
             + $"将安装新版本“{newName}”，成功后移植旧版本的设置、存档、Xaero 地图和 FTB 任务进度。\n"
             + "新版本会使用自己的游戏目录，这样移植的内容才会被读到。\n"
             + "新版本安装并核对完成前，不会删除旧版本。"
             + archiveNote
             + selectionNote;
    }

    public static string BuildDeleteOldPromptMessage(string oldName, string newName, ArchiveCleanupResult cleanup)
    {
        var archiveLine = cleanup.Status switch
        {
            ArchiveCleanupStatus.Deleted => "\n本次下载的安装包已自动删除。",
            ArchiveCleanupStatus.Failed => "\n本次下载的安装包自动清理失败，可稍后手动删除。",
            _ => ""
        };
        return $"新版本“{newName}”已安装，玩家数据（设置、存档、Xaero 地图和 FTB 任务进度）也已移植并核对成功。"
             + archiveLine
             + $"\n\n是否现在删除旧版本“{oldName}”的文件？\n"
             + "删除操作不可恢复，如果不确定可以先保留旧版本。";
    }

    public static string BuildCompletionHint(
        string newName,
        OldVersionDeleteOutcome oldOutcome,
        bool keepOldSelected,
        ArchiveCleanupResult cleanup)
    {
        var baseText = oldOutcome switch
        {
            OldVersionDeleteOutcome.Deleted => $"已更新到 {newName}，并在核对后删除旧版本。",
            OldVersionDeleteOutcome.BlockedRunning => $"已更新到 {newName}，旧版本正在运行，所以没有删除。",
            OldVersionDeleteOutcome.DeleteFailed => $"已更新到 {newName}，旧版本删除失败，已保留。",
            _ => keepOldSelected
                ? $"已更新到 {newName}，旧版本已保留，当前仍选中旧版本。"
                : $"已更新到 {newName}，旧版本已保留。"
        };
        if (cleanup.Status == ArchiveCleanupStatus.Failed)
            baseText += "安装包自动清理失败，可稍后手动删除。";
        return baseText;
    }
}
