using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using PCL.Core.App.IoC;
using PCL.Core.Utils.Exts;

namespace PCL.Core.App.Essentials;

[LifecycleService(LifecycleState.BeforeLoading)]
public sealed class UpdateService : GeneralService
{
    private static LifecycleContext? _context;
    private static LifecycleContext Context => _context!;
    private static int _cleanupRegistered;

    public static bool IsRestartedAfterUpdate { get; private set; }
    public static string? PendingCleanupSourcePath => Volatile.Read(ref _pendingCleanupSourcePath);
    public static string? PendingUpdateFailureReason => Volatile.Read(ref _pendingUpdateFailureReason);

    public static string? ConsumePendingUpdateFailureReason()
        => Interlocked.Exchange(ref _pendingUpdateFailureReason, null);

    private static string? _pendingUpdateFailureReason;
    private static string? _pendingCleanupSourcePath;

    private UpdateService() : base("update", "更新", false) { _context = ServiceContext; }

    public override void Start()
    {
        var args = Basics.CommandLineArguments;
        
        if (args is not ["update", _, _, _, _])
        {
            switch (args)
            {
                case ["update_finished", _]:
                {
                    // 延后到单例接管并进入 Loaded 后再删包，避免被旧实例拦下退出时误删更新文件。
                    IsRestartedAfterUpdate = true;
                    Volatile.Write(ref _pendingCleanupSourcePath, args[1]);
                    if (Interlocked.Exchange(ref _cleanupRegistered, 1) == 0)
                        Lifecycle.When(LifecycleState.Loaded, () =>
                            Basics.RunInNewThread(CleanupPendingSourceFile, "Update Cleanup"));
                    Context.Debug($"已记录待清理的更新来源文件: {args[1]}");
                    break;
                }
                case ["update_failed", _]:
                {
                    var reason = UpdateHelper.DecodeFailureReason(args[1]);
                    Volatile.Write(ref _pendingUpdateFailureReason, reason);
                    Context.Error(
                        $"更新失败: {reason}\n你可以手动将 exe 文件替换为 PCL 目录中的新版本" +
                        $"或再次尝试更新，若再次尝试仍然失败，请尽快反馈这个问题");
                    break;
                }
                default: Context.Debug("无更新任务"); break;
            }
            Context.DeclareStopped();
            return;
        }

        try
        {
            Context.Info("开始更新");
            Lifecycle.PendingLogDirectory = Path.Combine(Basics.ExecutableDirectory, "Log");
            Lifecycle.PendingLogFileName = "LastPending_Update.log";

            var oldProcessId = args[1].Convert<int>();
            Context.Debug($"旧版本进程 ID: {oldProcessId}");
            try
            {
                using var oldProcess = Process.GetProcessById(oldProcessId);
                Context.Debug("正在等待旧版本进程退出");
                if (!oldProcess.WaitForExit(15_000))
                {
                    Context.Warn($"等待旧版本进程 {oldProcessId} 退出超时，尝试请求关闭主窗口");
                    try
                    {
                        if (!oldProcess.HasExited && oldProcess.CloseMainWindow())
                            oldProcess.WaitForExit(3_000);
                    }
                    catch
                    {
                        /* ignored */
                    }
                    if (!oldProcess.HasExited)
                        Context.Warn($"旧版本进程 {oldProcessId} 仍未退出，继续尝试替换");
                }
                else
                {
                    Context.Trace("旧版本进程已退出");
                }
            }
            catch
            {
                /* ignored */
            }

            Context.Debug("正在替换文件");
            var target = args[2];
            Context.Trace($"目标: {target}");
            var source = args[3];
            Context.Trace($"来源: {source}");
            var ex = UpdateHelper.Replace(source, target);
            if (ex is null) Context.Trace("替换完成");
            else Context.Error("替换文件出错", ex);

            var restart = args[4].Convert<bool>();
            if (restart)
            {
                var restartArgs = ex is null
                    ? $"update_finished \"{source}\""
                    : $"update_failed {UpdateHelper.EncodeFailureReason(ex.Message)}";
                Context.Debug($"重启中，使用参数: {restartArgs}");
                var psi = new ProcessStartInfo(target, restartArgs)
                {
                    WorkingDirectory = Basics.GetParentPathOrDefault(target),
                    UseShellExecute = false
                };
                // 清除来自更新包外壳的环境变量，防止重启后的目标外壳继承错误路径。
                psi.Environment.Remove("PCL_MOON_HOST_EXE");
                psi.Environment.Remove("PCL_MOON_HOST_PAYLOAD");
                Process.Start(psi);
            }
        }
        catch (Exception ex)
        {
            Context.Error("更新过程出错", ex);
        }
        
        Context.RequestExit();
    }

    public static void CleanupPendingSourceFile()
    {
        var toDelete = Interlocked.Exchange(ref _pendingCleanupSourcePath, null);
        if (string.IsNullOrWhiteSpace(toDelete) || !File.Exists(toDelete)) return;

        try
        {
            var fullPath = Path.GetFullPath(toDelete);
            var allowedDir = Path.GetFullPath(Path.Combine(Basics.ExecutableDirectory, "PCL"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(allowedDir, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullPath, Path.GetFullPath(Basics.ExecutablePath), StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullPath, Path.GetFullPath(Basics.ProcessExecutablePath), StringComparison.OrdinalIgnoreCase))
            {
                Context.Warn($"拒绝清理非 PCL 更新目录内的文件: {fullPath}");
                return;
            }
            toDelete = fullPath;
        }
        catch (Exception ex)
        {
            Context.Debug($"校验待清理更新文件路径失败: {ex.Message}");
            return;
        }

        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                File.Delete(toDelete);
                Context.Debug("更新来源文件已删除");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt + 1 >= 8)
                    Context.Debug($"清理更新来源文件失败，已跳过: {ex.Message}");
                else
                    Thread.Sleep(250);
            }
        }
    }
}
