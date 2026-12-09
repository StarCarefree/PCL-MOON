using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PCL.Mac.Models;
using PCL.Mac.ViewModels;

namespace PCL.Mac.Utils;

public static class SmokeScreenshotRunner
{
    private static readonly (NavPage Page, string FileName)[] Pages =
    [
        (NavPage.Launch, "launch.png"),
        (NavPage.Instances, "instances.png"),
        (NavPage.Discover, "discover.png"),
        (NavPage.Download, "download.png"),
        (NavPage.Logs, "logs.png"),
        (NavPage.Settings, "settings.png")
    ];

    public static async Task RunAndExitAsync(
        Window window,
        MainWindowViewModel viewModel,
        IClassicDesktopStyleApplicationLifetime desktop,
        string outputDirectory)
    {
        try
        {
            Directory.CreateDirectory(outputDirectory);
            window.Width = 1120;
            window.Height = 700;
            viewModel.PopulateSmokeDemoState();

            await Task.Delay(200);

            foreach (var (page, fileName) in Pages)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    viewModel.NavigateTo(page);
                    window.Measure(new Size(1120, 700));
                    window.Arrange(new Rect(0, 0, 1120, 700));
                    window.UpdateLayout();
                }, DispatcherPriority.Render);

                await Task.Delay(120);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    using var bitmap = new RenderTargetBitmap(new PixelSize(1120, 700), new Vector(96, 96));
                    bitmap.Render(window);
                    bitmap.Save(Path.Combine(outputDirectory, fileName));
                }, DispatcherPriority.Render);
            }

            desktop.Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SmokeScreenshot] Failed: {ex}");
            desktop.Shutdown(1);
        }
    }
}
