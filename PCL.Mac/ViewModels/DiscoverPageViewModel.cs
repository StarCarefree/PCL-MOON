using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed partial class DiscoverPageViewModel : ViewModelBase
{
    private readonly ILauncherBackend _backend;

    public ObservableCollection<DiscoverResourceItem> Resources { get; } = [];

    public IReadOnlyList<string> SourceOptions { get; } =
    [
        "All",
        "CurseForge",
        "Modrinth",
        "MCL",
        "MCMOD"
    ];

    [ObservableProperty]
    private int _selectedSourceIndex;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedResource))]
    private DiscoverResourceItem? _selectedResource;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _bridgeStatusText = "WebUi 协议桥接就绪 (bootstrap / platform / mcmod / native)";

    [ObservableProperty]
    private string? _webUiRootDirectory;

    public bool IsNativeWebViewMode => OperatingSystem.IsMacOS();
    public bool IsFallbackPanelVisible => !IsNativeWebViewMode;
    public bool HasSelectedResource => SelectedResource is not null;

    public Action<string>? PostMessageToWebView { get; set; }
    public event Action<NavPage>? NativeNavigationRequested;

    public DiscoverPageViewModel(ILauncherBackend backend)
    {
        _backend = backend;
        if (OperatingSystem.IsMacOS())
        {
            try { WebUiRootDirectory = WebUiAssetExtractor.ExtractToCache(); }
            catch { }
        }
    }

    partial void OnSelectedSourceIndexChanged(int value)
    {
        _ = SearchResourcesAsync();
    }

    public async Task HandleWebMessageAsync(string uplinkJson)
    {
        try
        {
            var replies = await _backend.HandleWebUiMessagesAsync(uplinkJson);
            foreach (var msg in replies)
            {
                if (!string.IsNullOrWhiteSpace(msg))
                    PostMessageToWebView?.Invoke(msg);
            }
        }
        catch (Exception ex)
        {
            BridgeStatusText = $"WebUi 桥接消息异常: {ex.Message}";
        }
    }

    public void RequestNativeNavigation(NavPage page) => NativeNavigationRequested?.Invoke(page);

    [RelayCommand]
    public async Task SearchResourcesAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        var source = SourceOptions[Math.Clamp(SelectedSourceIndex, 0, SourceOptions.Count - 1)];
        BridgeStatusText = $"正在查询 {source} 资源目录...";
        try
        {
            var items = await _backend.SearchDiscoverResourcesAsync(source, SearchQuery);
            Resources.Clear();
            foreach (var item in items) Resources.Add(item);
            if (Resources.Count > 0) SelectedResource = Resources[0];
            BridgeStatusText = $"WebUi 桥接已同步 · 共 {Resources.Count} 条 {source} 结果";
        }
        catch (Exception ex)
        {
            BridgeStatusText = $"查询失败: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void OpenSelectedUrl()
    {
        if (!string.IsNullOrWhiteSpace(SelectedResource?.ProjectUrl))
            _backend.OpenUrl(SelectedResource.ProjectUrl);
    }
}
