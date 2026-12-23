using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Utils;
using PCL.Core.Utils.OS;

namespace PCL;

public static class UpdateManager
{
    public static bool isUpdateWaitingRestart;
    private static int _isUpdateRestarting;

    public static bool IsUpdateRestarting => Volatile.Read(ref _isUpdateRestarting) != 0;

    private static readonly UpdatesGitHubReleaseModel _githubSource = new();

    public static UpdatesWrapperModel remoteServer = new(new List<IUpdateSource>
    {
        _githubSource
    });

    /// <summary>
    /// 按指定版本号获取对应的更新日志；拉取失败或未找到时返回 null。
    /// </summary>
    public static string? TryFetchVersionChangelog(string versionName)
    {
        try
        {
            return _githubSource.TryGetChangelogForVersion(versionName);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[Update] 获取版本 {versionName} 的更新日志失败", ModBase.LogLevel.Debug);
            return null;
        }
    }

    public static bool IsCurrentVersionBeta
    {
        get
        {
            if (ModBase.versionBaseName.Contains("beta"))
                return true;
            return (int)Config.Update.UpdateChannel == 1;
        }
    }
    
    public static UpdateEnums.VersionStatus GetVersionStatus()
    {
        try
        {
            if (IsCurrentVersionBeta && (int)Config.Update.UpdateChannel != 1)
            {
                var isNewerThanStable = remoteServer.IsLatest(UpdateChannel.stable,
                    SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64, SemVer.Parse(ModBase.versionBaseName),
                    ModBase.versionCode);
                var isBetaLatest = remoteServer.IsLatest(UpdateChannel.beta,
                    SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64, SemVer.Parse(ModBase.versionBaseName),
                    ModBase.versionCode);
                return isNewerThanStable && isBetaLatest
                    ? UpdateEnums.VersionStatus.Latest
                    : UpdateEnums.VersionStatus.NotLatest;
            }

            return remoteServer.IsLatest(
                IsCurrentVersionBeta ? UpdateChannel.beta : UpdateChannel.stable,
                SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64, SemVer.Parse(ModBase.versionBaseName),
                ModBase.versionCode)
                ? UpdateEnums.VersionStatus.Latest
                : UpdateEnums.VersionStatus.NotLatest;
        }
        catch (Exception ex)
        {
            ModBase.Log(
                ex,
                Lang.Text("Update.Check.Failed"),
                ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Update.Check.Failed"));
            return UpdateEnums.VersionStatus.Unknown;
        }
    }
    
    public static ModLoader.LoaderCombo<JsonObject> updateLoader;

    public static void UpdateStart(UpdateEnums.UpdateType type, string receivedKey = null, bool forceValidated = false)
    {
        if (IsUpdateRestarting) return;
        var dlTargetPath = ModBase.exePath + @"PCL\PCL-MOON.exe";
        ModBase.RunInNewThread(() =>
        {
            try
            {
                var version = remoteServer.GetLatestVersion(
                    IsCurrentVersionBeta ? UpdateChannel.beta : UpdateChannel.stable,
                    SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64
                );

                ModBase.Log($"[Update] 远程最新版本: {version.VersionName}, 当前版本: {ModBase.versionBaseName}");
                if (!(SemVer.Parse(version.VersionName) > SemVer.Parse(ModBase.versionBaseName)))
                    return;
                ModBase.WriteFile($"{ModBase.pathTemp}CEUpdateLog.md", version.Changelog);
                if (type == UpdateEnums.UpdateType.PromptOnly)
                {
                    ModBase.RunInUi(() =>
                    {
                        if (ModMain.MyMsgBox(
                                Lang.Text("Update.Available", ModBase.versionBaseName, version.VersionName),
                                Lang.Text("Update.Title"),
                                Lang.Text("Update.Action"),
                                Lang.Text("Common.Action.Cancel")
                            ) == 1)
                            ModMain.frmMain.PageChange(FormMain.PageType.Setup, FormMain.PageSubType.SetupUpdate);
                    });
                    return;
                    // 构造步骤加载器
                }

                var loaders = new List<ModLoader.LoaderBase>();
                // 下载
                loaders.AddRange(remoteServer.GetDownloadLoader(
                    IsCurrentVersionBeta ? UpdateChannel.beta : UpdateChannel.stable,
                    SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64, dlTargetPath));
                loaders.Add(new ModLoader.LoaderTask<int, int>(Lang.Text("Update.Task.Check"), _ =>
                {
                    var curHash = ModBase.GetFileSHA256(dlTargetPath);
                    if ((curHash ?? "") != (version.Sha256 ?? ""))
                        throw new Exception(Lang.Text("Update.Error.Sha256Mismatch", version.Sha256, curHash));
                }));
                if (type == UpdateEnums.UpdateType.UpdateNow)
                {
                    loaders.Add(new ModLoader.LoaderTask<int, int>(Lang.Text("Update.Task.Prepare"), _ =>
                        PreExtractUpdatePackage(dlTargetPath, waitTimeoutMs: 30_000)));
                    loaders.Add(new ModLoader.LoaderTask<int, int>(Lang.Text("Update.Task.Install"), _ => UpdateRestart(true)));
                }
                else if (type == UpdateEnums.UpdateType.Silent)
                {
                    loaders.Add(new ModLoader.LoaderTask<int, int>(Lang.Text("Update.Task.Prepare"), _ =>
                    {
                        isUpdateWaitingRestart = true;
                        PreExtractUpdatePackage(dlTargetPath);
                    }));
                }
                else if (type == UpdateEnums.UpdateType.DownloadAndPrompt)
                {
                    loaders.Add(new ModLoader.LoaderTask<int, int>(Lang.Text("Update.Task.ShowButton"), _ =>
                    {
                        isUpdateWaitingRestart = true;
                        PreExtractUpdatePackage(dlTargetPath);
                        ModBase.RunInUi(() =>
                        {
                            ModMain.frmMain.BtnExtraUpdateRestart.ToolTip =
                                Lang.Text("Main.Extra.UpdateRestart.ToolTipWithVersion", ModBase.versionBaseName, version.VersionName);
                            ModMain.frmMain.BtnExtraUpdateRestart.ShowRefresh();
                            ModMain.frmMain.BtnExtraUpdateRestart.Ribble();
                        });
                    })
                    {
                        show = false
                    });
                }
                loaders.Add(new ModLoader.LoaderTask<int, int>(Lang.Text("Update.Task.RefreshSettings"), _ =>
                {
                    if (IsUpdateRestarting || !isUpdateWaitingRestart) return;
                    ModBase.RunInUi(() =>
                    {
                        if (IsUpdateRestarting || !isUpdateWaitingRestart) return;
                        if (ModMain.frmSetupUpdate is { } page)
                        {
                            page.BtnUpdate.Text = Lang.Text("Setup.Update.RestartInstall");
                            page.BtnUpdate.IsEnabled = true;
                        }
                    });
                })
                {
                    show = false
                });
                // 启动
                updateLoader = new ModLoader.LoaderCombo<JsonObject>(Lang.Text("Update.Title"), loaders);
                updateLoader.Start();
                if (type == UpdateEnums.UpdateType.UpdateNow)
                {
                    ModLoader.LoaderTaskbarAdd(updateLoader);
                    ModBase.RunInUi(() =>
                    {
                        ModMain.frmMain.BtnExtraDownload.ShowRefresh();
                        ModMain.frmMain.BtnExtraDownload.Ribble();
                    });
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[Update] 获取启动器更新失败");
                if (type != UpdateEnums.UpdateType.Silent)
                    HintService.Hint(Lang.Text("Update.Error.FetchFailed"), HintType.Error);
            }
        });
    }

    private static void PreExtractUpdatePackage(string packagePath, int waitTimeoutMs = 0)
    {
        if (!File.Exists(packagePath)) return;

        void Run()
        {
            try
            {
                var psi = new ProcessStartInfo(packagePath)
                {
                    Arguments = "--extract-only",
                    WorkingDirectory = ModBase.exePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var proc = Process.Start(psi);
                if (proc is not null && waitTimeoutMs > 0)
                {
                    if (!proc.WaitForExit(waitTimeoutMs))
                        ModBase.Log("[Update] 预解压更新包超时，将在重启时继续解压", ModBase.LogLevel.Debug);
                    else
                        ModBase.Log($"[Update] 预解压更新包完成，退出码: {proc.ExitCode}", ModBase.LogLevel.Debug);
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[Update] 预解压更新包失败（不影响正常更新）", ModBase.LogLevel.Debug);
            }
        }

        if (waitTimeoutMs > 0) Run();
        else ModBase.RunInNewThread(Run, "Update PreExtract");
    }

    private static void ResetUpdateButtons(bool waitingRestart)
    {
        ModBase.RunInUi(() =>
        {
            ModMain.frmMain?.BtnExtraUpdateRestart?.ShowRefresh();
            if (ModMain.frmSetupUpdate is { } page)
            {
                page.BtnUpdate.Text = Lang.Text(waitingRestart
                    ? "Setup.Update.RestartInstall"
                    : "Setup.Update.Install");
                page.BtnUpdate.IsEnabled = true;
            }
        });
    }

    public static void UpdateRestart(bool triggerRestartAndByEnd, bool triggerRestart = true)
    {
        var fileName = ModBase.exePath + @"PCL\PCL-MOON.exe";
        if (!File.Exists(fileName))
        {
            isUpdateWaitingRestart = false;
            ModBase.Log("[System] 更新失败：未找到更新文件");
            if (triggerRestartAndByEnd)
            {
                HintService.Hint(Lang.Text("Update.Error.FileNotFound"), HintType.Error);
                ResetUpdateButtons(waitingRestart: false);
            }
            return;
        }

        // 防重入并立即清零等待标记，避免关闭流程或连点拉起第二个更新进程互相覆盖。
        if (Interlocked.Exchange(ref _isUpdateRestarting, 1) != 0)
            return;
        isUpdateWaitingRestart = false;

        var text =
            $"update {Process.GetCurrentProcess().Id} \"{Basics.ExecutablePath}\" \"{fileName}\" {(triggerRestart ? "true" : "false")}";
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = ModBase.exePath,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            Arguments = text
        };

        if (!triggerRestartAndByEnd)
        {
            try
            {
                ModBase.Log("[System] 更新程序启动，参数：" + text);
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "退出时启动更新程序失败");
            }
            return;
        }

        var canExit = true;
        ModBase.RunInUiWait(() => canExit = ServerUi.CanExit());
        if (!canExit)
        {
            Interlocked.Exchange(ref _isUpdateRestarting, 0);
            isUpdateWaitingRestart = true;
            ResetUpdateButtons(waitingRestart: true);
            return;
        }

        ModBase.RunInUi(() =>
        {
            HintService.Hint("正在准备更新并重启，请稍候…");
            ModMain.frmMain?.BtnExtraUpdateRestart?.ShowRefresh();
            if (ModMain.frmSetupUpdate is { } page)
                page.BtnUpdate.IsEnabled = false;
        });

        ModBase.RunInNewThread(() =>
        {
            try
            {
                ModBase.Log("[System] 更新程序启动，参数：" + text);
                Process.Start(psi);
                ModBase.RunInUiWait(() => ModMain.frmMain.EndProgram(false, true));
                ModBase.Log("[System] 已由于更新强制结束程序");
            }
            catch (Win32Exception ex)
            {
                Interlocked.Exchange(ref _isUpdateRestarting, 0);
                isUpdateWaitingRestart = true;
                ResetUpdateButtons(waitingRestart: true);
                ModBase.Log(ex, "自动更新时触发 Win32 错误，疑似被拦截");
                ModMain.MyMsgBox(
                    Lang.Text("Update.Error.UpdateBlockedMessage", ModBase.exePath),
                    Lang.Text("Update.Error.UpdateBlocked"),
                    Lang.Text("Common.Action.Confirm"),
                    "",
                    "",
                    true);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _isUpdateRestarting, 0);
                isUpdateWaitingRestart = true;
                ResetUpdateButtons(waitingRestart: true);
                ModBase.Log(ex, "自动更新启动失败");
                HintService.Hint(Lang.Text("Update.Error.OperationFailed"), HintType.Error);
            }
        }, "Update Restart");
    }

    /// <summary>
    ///     确保 PathTemp 下的 Latest.exe 是最新正式版的 PCL，它会被用于整合包打包。
    ///     如果不是，则下载一个。
    /// </summary>
    internal static void DownloadLatestPCL(ModLoader.LoaderBase loaderToSyncProgress = null)
    {
        // 注意：如果要自行实现这个功能，请换用另一个文件路径，以免与官方版本冲突
        var latestPCLPath = Path.Combine(ModBase.pathTemp, "CE-Latest.exe");
        var target = remoteServer.GetLatestVersion(UpdateChannel.stable,
            SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64);
        if (target is null)
            throw new Exception(Lang.Text("Update.Error.UnableToGetUpdate"));
        if (File.Exists(latestPCLPath) && (ModBase.GetFileSHA256(latestPCLPath) ?? "") == (target.Sha256 ?? ""))
        {
            ModBase.Log("[System] 最新版 PCL 已存在，跳过下载");
            return;
        }

        if ((ModBase.GetFileSHA256(Basics.ExecutablePath) ?? "") == (target.Sha256 ?? "")) // 正在使用的版本符合要求，直接拿来用
        {
            ModBase.CopyFile(Basics.ExecutablePath, latestPCLPath);
            return;
        }

        var loaders = remoteServer.GetDownloadLoader(UpdateChannel.stable,
            SystemInfo.IsArm64System ? UpdateArch.arm64 : UpdateArch.x64, latestPCLPath);
        var loader = new ModLoader.LoaderCombo<int>(Lang.Text("Update.Task.DownloadLatestStable"), loaders);
        loader.Start();
        loader.WaitForExit();
    }

    public static ModLoader.LoaderTask<int, int> serverLoader =
        new(Lang.Text("Update.Service.PclCe"),
            _ => LoadOnlineInfo(),
            priority: ThreadPriority.BelowNormal);

    private static void LoadOnlineInfo()
    {
        ScheduleBasedOnConfig();
        AnnouncementService.Load();
    }

    private static void ScheduleBasedOnConfig()
    {
        switch (Config.Update.UpdateMode)
        {
            case LauncherAutoUpdateBehavior.DownloadAndInstall:
                ModBase.Log("[Update] 更新设置: 自动下载并安装更新");
                if (GetVersionStatus() != UpdateEnums.VersionStatus.Latest)
                    UpdateStart(UpdateEnums.UpdateType.Silent);
                break;
            case LauncherAutoUpdateBehavior.DownloadAndAnnounce:
                ModBase.Log("[Update] 更新设置: 自动下载并提示更新");
                UpdateStart(UpdateEnums.UpdateType.DownloadAndPrompt);
                break;
            case LauncherAutoUpdateBehavior.AnnounceOnly:
                ModBase.Log("[Update] 更新设置: 提示更新");
                UpdateStart(UpdateEnums.UpdateType.PromptOnly);
                break;
            default:
                ModBase.Log("[Update] 更新设置: 不自动检查更新");
                return;
        }
    }

    /// <summary>
    ///     展示社区版提示
    /// </summary>
    /// <param name="IsUpdate">是否为更新时启动</param>
    public static void ShowCEAnnounce()
    {
        ModMain.MyMsgBox(Lang.Text("Update.CommunityNotice.Body"),
            Lang.Text("Update.CommunityNotice.Title"),
            Lang.Text("Update.CommunityNotice.Confirm"));
    }
}
