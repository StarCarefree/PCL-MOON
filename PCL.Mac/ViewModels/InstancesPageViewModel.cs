using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed partial class InstancesPageViewModel : ViewModelBase
{
    private readonly ILauncherBackend _backend;
    private readonly Action<InstanceSummary> _onSetLaunchTarget;
    private readonly Action<string> _onMinecraftDirChanged;

    public Func<Task<string?>>? BrowseFolderAsync { get; set; }

    public ObservableCollection<InstanceSummary> Instances { get; } = [];

    [ObservableProperty]
    private string _minecraftDirectory = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedInstance))]
    private InstanceSummary? _selectedInstance;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string _statusText = "等待扫描实例";

    public bool HasSelectedInstance => SelectedInstance is not null;

    public InstancesPageViewModel(
        ILauncherBackend backend,
        Action<InstanceSummary> onSetLaunchTarget,
        Action<string> onMinecraftDirChanged)
    {
        _backend = backend;
        _onSetLaunchTarget = onSetLaunchTarget;
        _onMinecraftDirChanged = onMinecraftDirChanged;
    }

    [RelayCommand]
    public async Task ScanInstancesAsync()
    {
        if (string.IsNullOrWhiteSpace(MinecraftDirectory)) return;

        IsScanning = true;
        StatusText = "正在扫描实例目录...";
        try
        {
            var scanned = await _backend.ScanInstancesAsync(MinecraftDirectory);
            Instances.Clear();
            foreach (var item in scanned) Instances.Add(item);

            if (Instances.Count > 0 && SelectedInstance is null)
                SelectedInstance = Instances[0];

            StatusText = $"共发现 {Instances.Count} 个实例";
        }
        catch (Exception ex)
        {
            StatusText = $"扫描实例失败: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private async Task BrowseMinecraftDirectoryAsync()
    {
        if (BrowseFolderAsync is null) return;
        var chosen = await BrowseFolderAsync();
        if (string.IsNullOrWhiteSpace(chosen)) return;
        MinecraftDirectory = chosen;
        _onMinecraftDirChanged(chosen);
        await ScanInstancesAsync();
    }

    [RelayCommand]
    private void SetAsLaunchTarget()
    {
        if (SelectedInstance is null) return;
        _onSetLaunchTarget(SelectedInstance);
        StatusText = $"已设为启动目标: {SelectedInstance.DisplayName}";
    }

    [RelayCommand]
    private void OpenInstanceDirectory()
    {
        var target = SelectedInstance?.GameDirectory ?? SelectedInstance?.VersionDirectory ?? MinecraftDirectory;
        _backend.OpenFolder(target);
    }
}
