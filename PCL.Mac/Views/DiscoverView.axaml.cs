using Avalonia;
using Avalonia.Controls;
using PCL.Mac.ViewModels;

namespace PCL.Mac.Views;

public partial class DiscoverView : UserControl
{
    public DiscoverView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not DiscoverPageViewModel vm) return;

        if (WebViewHost.IsNativeWebViewSupported)
        {
            vm.PostMessageToWebView = json => WebViewHost.PostMessageJson(json);
            WebViewHost.WebMessageReceived -= OnWebMessage;
            WebViewHost.WebMessageReceived += OnWebMessage;
        }
    }

    private void OnWebMessage(string payload)
    {
        if (DataContext is DiscoverPageViewModel vm)
            _ = vm.HandleWebMessageAsync(payload);
    }
}
