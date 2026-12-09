using PCL.Core.Minecraft.Java.Parser;
using PCL.Core.Minecraft.Java.Scanner;
using System;
using System.Threading.Tasks;
using PCL.Core.App.IoC;

namespace PCL.Core.Minecraft;

[LifecycleService(LifecycleState.Loaded)]
[LifecycleScope("java", "Java 管理")]
public sealed partial class JavaService
{

    private static JavaManager? _javaManager;
    public static JavaManager JavaManager => _javaManager!;

    public static JavaManager CreateDefaultManager() =>
        CreatePlatformManager(OperatingSystem.IsWindows());

    internal static JavaManager CreatePlatformManager(bool isWindows) =>
        isWindows
            ? new JavaManager(
                new PeHeaderParser(),
                [
                    new RegistryJavaScanner(),
                    new DefaultPathsScanner(),
                    new PathEnvironmentScanner(),
                    new MicrosoftStoreJavaScanner(),
                    new WhereCommandScanner()
                ])
            : new JavaManager(
                new MachOHeaderParser(),
                [
                    new MacOsJavaScanner(),
                    new UnixPathJavaScanner()
                ]);

    [LifecycleStart]
    private static Task _StartAsync()
    {
        if (_javaManager is not null) return Task.CompletedTask;

        Context.Info("Initializing Java Manager...");
        var manager = CreateDefaultManager();
        _javaManager = manager;
        manager.ReadConfig();
        // 扫描磁盘会挡住窗口出现。先返回，启动按钮自己的 ScanJavaAsync 会等同一把锁。
        _ = ScanInBackground(manager);
        return Task.CompletedTask;

        async Task ScanInBackground(JavaManager target)
        {
            try
            {
                await target.ScanJavaAsync().ConfigureAwait(false);
                var logInfo = string.Join("\n\t", target.GetSortedJavaList());
                Context.Info($"Finished to scan java: \n\t{logInfo}");
            }
            catch (Exception ex)
            {
                Context.Warn("后台扫描 Java 失败", ex);
            }
        }
    }

    [LifecycleStop]
    private static void _Stop()
    {
        if (_javaManager is null) return;

        _javaManager.SaveConfig();
        _javaManager = null;
    }
}