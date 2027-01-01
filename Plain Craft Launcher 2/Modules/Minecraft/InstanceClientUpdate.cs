using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App;
using PCL.Core.Minecraft;
using PCL.Core.Minecraft.Launcher;
using PCL.Core.UI;

namespace PCL;

internal static class InstanceClientUpdate
{
    public static async Task StartAsync(McInstance old, bool keepOldSelected,
        string? archive = null, PackIdentity? downloadedProject = null, string? downloadedArchiveRoot = null)
    {
        if (ModLaunch.IsInstanceLaunching(old))
        {
            HintService.Hint("这个版本正在启动，请稍后再更新。", HintType.Error);
            return;
        }
        if (!ModFolder.ValidateSelectedFolderForVersion(out _))
            return;
        var shared = ModFolder.mcFolderSelected;
        var file = archive ?? SystemDialogs.SelectFile("整合包 (*.zip;*.mrpack)|*.zip;*.mrpack", "选择新的客户端整合包");
        if (string.IsNullOrEmpty(file)) return;
        if (!(file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)))
        {
            HintService.Hint("请选择 .zip 或 .mrpack。", HintType.Error);
            return;
        }
        var isDownloadedArchive = !string.IsNullOrWhiteSpace(downloadedArchiveRoot);
        string newName;
        PackIdentity installed;
        PackIdentity downloaded;
        try
        {
            HintService.Hint("正在读取整合包并核对对应项目……");
            var result = await Task.Run(() =>
            {
                var clues = PackCluesReader.Read(file);
                return (Clues: clues, Installed: PackIdentityLookup.ResolveInstalled(old), Downloaded: downloadedProject ?? PackIdentityLookup.Resolve(clues));
            });
            installed = result.Installed;
            downloaded = result.Downloaded;
            newName = InstanceNames.Next(old.Name, result.Clues.Name, result.Clues.Version, name =>
                Directory.Exists(Path.Combine(shared, "versions", name)));
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "读取更新包失败", ModBase.LogLevel.Debug);
            HintService.Hint("这个压缩包无法读取，旧版本没有改动。", HintType.Error);
            return;
        }
        if (!string.Equals(shared, ModFolder.mcFolderSelected, StringComparison.OrdinalIgnoreCase))
        {
            HintService.Hint("游戏目录已切换，请回到原目录重新选择更新包。", HintType.Error);
            return;
        }
        if (ModLaunch.IsInstanceLaunching(old))
        {
            HintService.Hint("这个版本正在启动，请稍后再更新。", HintType.Error);
            return;
        }
        var match = PackUpdateProject.Compare(installed, downloaded);
        if (match == PackProjectMatch.DifferentProject)
        {
            ModMain.MyMsgBox($"所选文件对应的项目与当前整合包不一致，已停止更新。\n当前项目：{installed.Name}\n文件项目：{downloaded.Name}\n文件：{Path.GetFileName(file)}\n旧版本没有改动。", "整合包项目不匹配");
            return;
        }
        var message = PackUpdateCompletionCoordinator.BuildPreUpdateConfirmMessage(
            installed, downloaded, file, newName, match, isDownloadedArchive, keepOldSelected);
        if (ModMain.MyMsgBox(message, "客户端更新", "开始更新", "取消") != 1) return;
        var oldFolder = old.PathInstance;
        var oldIndie = old.PathIndie;
        var oldName = old.Name;
        ModBase.RunInThread(() =>
        {
            try
            {
                if (!string.Equals(shared, ModFolder.mcFolderSelected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("游戏目录已切换。");
                var loader = ModModpack.ModpackInstall(file, newName, resolvedIdentity: downloaded);
                if (loader is null) throw new InvalidOperationException("没有开始安装。");
                var started = 0;
                loader.OnStateChanged = _ =>
                {
                    if (loader.State is ModBase.LoadState.Failed or ModBase.LoadState.Aborted)
                    {
                        Restore(oldName);
                        ShowHint("新版本没有安装完成，旧版本已保留。", HintType.Error);
                        return;
                    }
                    if (loader.State != ModBase.LoadState.Finished || Interlocked.Exchange(ref started, 1) == 1) return;
                    ModBase.RunInThread(() => Finish(oldFolder, oldIndie, oldName, newName, shared, keepOldSelected, file, isDownloadedArchive, downloadedArchiveRoot));
                };
            }
            catch (ModBase.CancelledException) { ShowHint("已取消，旧版本没有改动。", HintType.Info); }
            catch (Exception ex)
            {
                ModBase.Log(ex, "客户端更新没有开始", ModBase.LogLevel.Debug);
                ShowHint("更新没有开始，旧版本没有改动。", HintType.Error);
            }
        });
    }

    private static void Finish(
        string oldFolder,
        string oldIndie,
        string oldName,
        string newName,
        string shared,
        bool keepOldSelected,
        string archivePath,
        bool isDownloadedArchive,
        string? managedArchiveRoot)
    {
        var newFolder = Path.Combine(shared, "versions", newName);
        var request = new PackUpdateCompletionRequest(
            oldFolder,
            oldIndie,
            oldName,
            newFolder,
            newName,
            shared,
            keepOldSelected,
            archivePath,
            isDownloadedArchive,
            managedArchiveRoot);

        var result = PackUpdateCompletionCoordinator.Execute(
            request,
            OldStillRunning,
            // 后台线程推 Modal/DispatcherFrame 易死锁，弹窗必须切回 UI 线程同步等待。
            prompt => ModBase.RunInUiWait(() => ModMain.MyMsgBox(prompt, "更新完成", "删除旧版本", "保留旧版本") == 1),
            onVerifiedReady: () => Config.Instance.IndieV2[newFolder.TrimEnd('\\', '/') + "\\"] = true,
            tryBeginOldDelete: path => InstanceDeletionTracker.Shared.TryBegin(path),
            endOldDelete: path => InstanceDeletionTracker.Shared.End(path));

        if (!result.UpdateSucceeded && !string.IsNullOrEmpty(result.FailureReason))
            ModBase.Log($"客户端更新移植失败：{result.FailureReason}", ModBase.LogLevel.Debug);
        if (result.ArchiveCleanup.Status == ArchiveCleanupStatus.Failed)
            ModBase.Log($"更新安装包自动清理失败：{result.ArchiveCleanup.ErrorMessage}", ModBase.LogLevel.Debug);

        ModInstanceList.mcInstanceListForceRefresh = true;
        Restore(result.SelectedInstanceName);
        var hintType = result.IsErrorHint ? HintType.Error : result.IsWarningHint ? HintType.Warning : HintType.Success;
        ShowHint(result.HintMessage, hintType);
    }

    private static void Restore(string instanceName)
    {
        try
        {
            ModBase.WriteIni(Path.Combine(ModFolder.mcFolderSelected, "PCL.ini"), "Version", instanceName);
            ModLoader.LoaderFolderRun(ModInstanceList.mcInstanceListLoader, ModFolder.mcFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, 1, @"versions\");
        }
        catch (Exception ex) { ModBase.Log(ex, "刷新版本选择失败", ModBase.LogLevel.Debug); }
    }

    private static bool OldStillRunning(string oldFolder)
    {
        var folder = oldFolder.TrimEnd('\\', '/');
        return InstanceActivity.Count(oldFolder) > 0 || InstanceActivity.Count(folder) > 0 || InstanceActivity.Count(folder + "\\") > 0 ||
               ModLaunch.LaunchingPaths().Any(path => string.Equals(path.TrimEnd('\\', '/'), folder, StringComparison.OrdinalIgnoreCase));
    }

    private static void ShowHint(string text, HintType type) => ModBase.RunInUi(() => HintService.Hint(text, type));
}
