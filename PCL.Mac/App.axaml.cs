using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using PCL.Core.App.IoC;
using PCL.Core.App.Localization;
using PCL.Mac.Localization;
using PCL.Mac.Utils;
using PCL.Mac.ViewModels;
using PCL.Mac.Views;

namespace PCL.Mac;

public sealed partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }
    public static string? SmokeScreenshotOutputDir { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        LocalizationService.Apply("zh-CN", save: false);
        Loc.Instance.Refresh();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainWindowViewModel();
            var mainWindow = new MainWindow { DataContext = viewModel };
            MainWindowInstance = mainWindow;
            desktop.MainWindow = mainWindow;

            Lifecycle.OnLoading();

            mainWindow.Opened += async (_, _) =>
            {
                Lifecycle.OnWindowCreated();
                try
                {
                    await viewModel.InitializeAsync();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[PCL.Mac] InitializeAsync error: {ex}");
                }

                if (!string.IsNullOrWhiteSpace(SmokeScreenshotOutputDir))
                {
                    await SmokeScreenshotRunner.RunAndExitAsync(
                        mainWindow, viewModel, desktop, SmokeScreenshotOutputDir);
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
