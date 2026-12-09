using System;
using System.Windows;
using PCL.Core.App.IoC;
using PCL.Core.UI;

namespace PCL.Core.App.Essentials;

[LifecycleService(LifecycleState.WindowCreating, Priority = int.MaxValue)]
public sealed class MainWindowService : GeneralService
{
    public static Func<Window>? Loading { private get; set; }

    private static LifecycleContext? _context;
    private static LifecycleContext Context => _context!;
    private MainWindowService() : base("window", "主窗体", false) { _context = ServiceContext; }
    
    public override void Start()
    {
        Context.Debug("正在初始化 WPF 窗体");
        WpfRenderGuard.ApplyConfiguredRenderMode(Config.System.DisableHardwareAcceleration);
        if (WpfRenderGuard.IsSoftwareRenderActive)
        {
            var reason = WpfRenderGuard.IsSoftwareRenderForcedByArgs ? "命令行回退参数" : "配置项";
            Context.Info($"WPF 渲染模式已切换为软件渲染（来源: {reason}）");
        }
        var window = Loading!.Invoke();
        window.Loaded += (_, _) => Lifecycle.OnWindowCreated();
        Lifecycle.CurrentApplication.MainWindow = window;
        Context.Trace("窗体创建完毕");
    }
}
