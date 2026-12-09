using Avalonia;
using Avalonia.Controls;
using PCL.Mac.ViewModels;

namespace PCL.Mac.Views;

public partial class LaunchView : UserControl
{
    public LaunchView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is LaunchPageViewModel vm && vm.CopyToClipboardAsync is null)
        {
            vm.CopyToClipboardAsync = async text =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                    await clipboard.SetTextAsync(text);
            };
        }
    }
}
