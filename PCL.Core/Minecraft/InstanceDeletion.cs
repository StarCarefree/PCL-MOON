using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace PCL.Core.Minecraft;

public sealed class InstanceDeletionTracker
{
    private readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.OrdinalIgnoreCase);

    public static InstanceDeletionTracker Shared { get; } = new();

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var trimmed = path.Trim();
        try
        {
            trimmed = Path.GetFullPath(trimmed);
        }
        catch
        {
            // 非法路径格式时回退原始字符串，避免判定抛异常
        }

        return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public bool TryBegin(string? path)
    {
        var normalized = NormalizePath(path);
        return !string.IsNullOrEmpty(normalized) && _active.TryAdd(normalized, 0);
    }

    public void End(string? path)
    {
        var normalized = NormalizePath(path);
        if (!string.IsNullOrEmpty(normalized))
            _active.TryRemove(normalized, out _);
    }

    public bool IsDeleting(string? path)
    {
        var normalized = NormalizePath(path);
        return !string.IsNullOrEmpty(normalized) && _active.ContainsKey(normalized);
    }

    public bool HasActiveDeletions => !_active.IsEmpty;
}

public static class InstanceDirectoryDeleter
{
    public static void DeletePermanently(
        string rootPath,
        Action<int, int>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedRoot = InstanceDeletionTracker.NormalizePath(rootPath);
        if (string.IsNullOrEmpty(normalizedRoot) || !Directory.Exists(normalizedRoot))
            return;

        cancellationToken.ThrowIfCancellationRequested();

        if (IsReparsePoint(normalizedRoot))
        {
            DeleteDirectoryEntryWithRetry(normalizedRoot, cancellationToken);
            progressCallback?.Invoke(1, 1);
            return;
        }

        var topFiles = Directory.EnumerateFiles(normalizedRoot).ToList();
        var topDirs = Directory.EnumerateDirectories(normalizedRoot).ToList();
        var total = topFiles.Count + topDirs.Count;
        var completed = 0;

        foreach (var file in topFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteFileWithRetry(file, cancellationToken);
            completed++;
            progressCallback?.Invoke(completed, total);
        }

        foreach (var dir in topDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteDirectoryTreeIterative(dir, cancellationToken);
            completed++;
            progressCallback?.Invoke(completed, total);
        }

        DeleteDirectoryEntryWithRetry(normalizedRoot, cancellationToken);
    }

    private static void DeleteDirectoryTreeIterative(string dirPath, CancellationToken cancellationToken)
    {
        var stack = new Stack<(string Path, bool Visited)>();
        stack.Push((dirPath, false));

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentPath, visited) = stack.Pop();

            if (!visited)
            {
                if (IsReparsePoint(currentPath))
                {
                    // 联接点与符号链接只移除入口本身，避免递归删除外部目标目录
                    DeleteDirectoryEntryWithRetry(currentPath, cancellationToken);
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(currentPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DeleteFileWithRetry(file, cancellationToken);
                }

                stack.Push((currentPath, true));

                foreach (var subDir in Directory.EnumerateDirectories(currentPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stack.Push((subDir, false));
                }
            }
            else
            {
                DeleteDirectoryEntryWithRetry(currentPath, cancellationToken);
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // 属性清除失败时交由后续删除操作抛出真实异常
        }
    }

    private static void DeleteFileWithRetry(string filePath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                ClearReadOnlyAttribute(filePath);
                File.Delete(filePath);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (attempt == 0 && (ex is IOException or UnauthorizedAccessException))
            {
                if (cancellationToken.WaitHandle.WaitOne(300))
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static void DeleteDirectoryEntryWithRetry(string dirPath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                ClearReadOnlyAttribute(dirPath);
                Directory.Delete(dirPath, false);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (attempt == 0 && (ex is IOException or UnauthorizedAccessException))
            {
                if (cancellationToken.WaitHandle.WaitOne(300))
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }
}
