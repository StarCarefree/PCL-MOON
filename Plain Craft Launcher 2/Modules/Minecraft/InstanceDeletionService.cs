using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using Microsoft.VisualBasic.FileIO;
using PCL.Core.App.Configuration;
using PCL.Core.App.Configuration.Storage;
using PCL.Core.App.Localization;
using PCL.Core.Minecraft;
using PCL.Core.UI;
using FileSystem = Microsoft.VisualBasic.FileIO.FileSystem;

namespace PCL;

internal sealed record InstanceDeleteDialogOptions(
    string ConfirmMessage,
    string ConfirmTitle,
    bool IsWarn,
    string PermanentSuccessKey,
    string RecycleBinSuccessKey,
    string ErrorSummaryKey,
    bool FormatErrorSummaryWithName = false);

internal static class InstanceDeletionService
{
    public static bool RequestDelete(
        McInstance? mcInstance,
        bool isPermanent,
        InstanceDeleteDialogOptions options,
        Action? onAcceptedUi = null)
    {
        if (mcInstance is null || string.IsNullOrWhiteSpace(mcInstance.PathInstance))
            return false;

        var instancePath = mcInstance.PathInstance;
        var normalizedPath = InstanceDeletionTracker.NormalizePath(instancePath);
        var instanceName = mcInstance.Name;
        var pathIndie = mcInstance.PathIndie;
        var targetMcFolder = ModFolder.mcFolderSelected;

        if (InstanceDeletionTracker.Shared.IsDeleting(normalizedPath))
        {
            HintService.Hint(Lang.Text("Instance.Delete.AlreadyDeleting", instanceName), HintType.Warning);
            return false;
        }

        if (ModLaunch.IsInstanceLaunching(mcInstance) || InstanceActivity.Count(instancePath) > 0)
        {
            HintService.Hint(Lang.Text("Instance.Delete.RunningCannotDelete", instanceName), HintType.Error);
            return false;
        }

        if (ModMain.MyMsgBox(
                options.ConfirmMessage,
                options.ConfirmTitle,
                button2: Lang.Text("Common.Action.Cancel"),
                isWarn: options.IsWarn) != 1)
            return false;

        if (ModLaunch.IsInstanceLaunching(mcInstance) || InstanceActivity.Count(instancePath) > 0)
        {
            HintService.Hint(Lang.Text("Instance.Delete.RunningCannotDelete", instanceName), HintType.Error);
            return false;
        }

        if (!InstanceDeletionTracker.Shared.TryBegin(normalizedPath))
        {
            HintService.Hint(Lang.Text("Instance.Delete.AlreadyDeleting", instanceName), HintType.Warning);
            return false;
        }

        var started = false;
        try
        {
            ModBase.IniClearCache(Path.Combine(pathIndie, "options.txt"));
            ((DynamicCacheConfigStorage)ConfigService.GetProvider(ConfigSource.GameInstance)).InvalidateCache(instancePath);
            onAcceptedUi?.Invoke();

            ModInstanceList.mcInstanceListForceRefresh = true;
            ModLoader.LoaderFolderRun(ModInstanceList.mcInstanceListLoader, targetMcFolder,
                ModLoader.LoaderFolderRunType.ForceRun, 1, @"versions\");

            HintService.Hint(Lang.Text("Instance.Delete.Deleting", instanceName));

            var deleteTask = new ModLoader.LoaderTask<string, int>(
                Lang.Text(isPermanent ? "Instance.Delete.Task.Permanent" : "Instance.Delete.Task.RecycleBin"),
                task =>
                {
                    var sw = Stopwatch.StartNew();
                    task.Progress = 0.01d;
                    try
                    {
                        ModBase.Log($"[Instance] 开始后台{(isPermanent ? "永久" : "回收站")}删除实例：{instanceName}（{normalizedPath}）");
                        if (Directory.Exists(normalizedPath))
                        {
                            if (isPermanent)
                            {
                                InstanceDirectoryDeleter.DeletePermanently(
                                    normalizedPath,
                                    (done, total) =>
                                    {
                                        if (total > 0)
                                            task.Progress = 0.05d + 0.90d * ((double)done / total);
                                    },
                                    task.AbortedToken);
                            }
                            else
                            {
                                DeleteToRecycleBinOnStaThread(normalizedPath, instanceName);
                            }
                        }

                        task.Progress = 1d;
                        ModBase.Log($"[Instance] 实例 {instanceName} 已{(isPermanent ? "永久删除" : "删除到回收站")}，用时 {sw.ElapsedMilliseconds} ms");
                        HintService.Hint(
                            Lang.Text(isPermanent ? options.PermanentSuccessKey : options.RecycleBinSuccessKey, instanceName),
                            HintType.Success);
                    }
                    catch (OperationCanceledException ex)
                    {
                        ModBase.Log(ex, $"删除实例 {instanceName} 被主动取消（已用时 {sw.ElapsedMilliseconds} ms）");
                        HintService.Hint(Lang.Text("Instance.Delete.Cancelled", instanceName));
                    }
                    catch (Exception ex)
                    {
                        var summary = options.FormatErrorSummaryWithName
                            ? Lang.Text(options.ErrorSummaryKey, instanceName)
                            : Lang.Text(options.ErrorSummaryKey);
                        ModBase.Log(
                            ex,
                            Lang.Text("Select.Instance.Error.Delete", instanceName),
                            ModBase.LogLevel.Msgbox,
                            userSummary: summary);
                    }
                    finally
                    {
                        InstanceDeletionTracker.Shared.End(normalizedPath);
                        ModBase.RunInUi(() =>
                        {
                            if (string.Equals(
                                    InstanceDeletionTracker.NormalizePath(ModFolder.mcFolderSelected),
                                    InstanceDeletionTracker.NormalizePath(targetMcFolder),
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                ModInstanceList.mcInstanceListForceRefresh = true;
                                ModLoader.LoaderFolderRun(ModInstanceList.mcInstanceListLoader, targetMcFolder,
                                    ModLoader.LoaderFolderRunType.ForceRun, 1, @"versions\");
                            }
                            else if (!string.IsNullOrWhiteSpace(targetMcFolder))
                            {
                                ModBase.WriteIni(Path.Combine(targetMcFolder, "PCL.ini"), "InstanceCache", "");
                            }
                        });
                    }
                });

            var combo = new ModLoader.LoaderCombo<string>(
                Lang.Text("Instance.Delete.Task.Title", instanceName),
                [deleteTask]);
            combo.Start(normalizedPath);
            ModLoader.LoaderTaskbarAdd(combo);
            ModMain.frmMain.BtnExtraDownload.ShowRefresh();
            ModMain.frmMain.BtnExtraDownload.Ribble();
            started = true;
            return true;
        }
        finally
        {
            if (!started)
                InstanceDeletionTracker.Shared.End(normalizedPath);
        }
    }

    private static void DeleteToRecycleBinOnStaThread(string normalizedPath, string instanceName)
    {
        // SHFileOperation 要求在 STA 线程执行，独立后台 STA 线程可避免阻塞 WPF 主线程
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                FileSystem.DeleteDirectory(
                    normalizedPath,
                    UIOption.OnlyErrorDialogs,
                    RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            Name = $"Instance Recycle {instanceName}",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }
}
