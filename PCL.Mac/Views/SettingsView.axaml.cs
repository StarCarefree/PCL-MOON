using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PCL.Mac.ViewModels;

namespace PCL.Mac.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel vm) return;

        vm.BrowseMcDirAsync ??= async () =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return null;
            var picked = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false
            });
            return picked.FirstOrDefault()?.Path.LocalPath;
        };

        vm.BrowseJavaExecutableAsync ??= async () =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return null;
            var picked = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false
            });
            return picked.FirstOrDefault()?.Path.LocalPath;
        };
    }
}
