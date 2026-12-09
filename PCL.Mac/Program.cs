using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using PCL.Core.App.Essentials;
using PCL.Core.App.IoC;
using PCL.Core.Logging;
using PCL.Core.Utils.Secret;

namespace PCL.Mac;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        App.SmokeScreenshotOutputDir = ParseSmokeScreenshotDir(args);
        LogWrapper.Info("Security", $"Platform secret protector: {EncryptHelper.PlatformProtector.GetType().Name}");

        var appBuilder = BuildAvaloniaApp();
        Lifecycle.ApplicationRunner = () => appBuilder.StartWithClassicDesktopLifetime(args);
        Lifecycle.OnWindowShowRequested = () => Dispatcher.UIThread.Post(() =>
        {
            var window = App.MainWindowInstance;
            if (window is null) return;
            if (!window.IsVisible) window.Show();
        });
        RpcService.OnActivateRequested = () => Dispatcher.UIThread.Post(() =>
        {
            var window = App.MainWindowInstance;
            if (window is null) return;
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            if (!window.IsVisible) window.Show();
            window.Activate();
        });

        Lifecycle.OnInitialize();
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static string? ParseSmokeScreenshotDir(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--smoke-screenshot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];

            const string prefix = "--smoke-screenshot=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return arg[prefix.Length..];
        }
        return null;
    }
}
