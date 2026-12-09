using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PCL.Mac.ViewModels;

namespace PCL.Mac.Views;

public partial class InstancesView : UserControl
{
    public InstancesView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is InstancesPageViewModel vm && vm.BrowseFolderAsync is null)
        {
            vm.BrowseFolderAsync = async () =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel is null) return null;
                var picked = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    AllowMultiple = false
                });
                return picked.FirstOrDefault()?.Path.LocalPath;
            };
        }
    }
}
