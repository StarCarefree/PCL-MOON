using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Core.App;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed partial class DownloadPageViewModel : ViewModelBase
{
    private readonly ILauncherBackend _backend;
    private readonly Func<string> _getMinecraftDir;
    private readonly Func<Task>? _onVersionDownloaded;
    private readonly Action<string>? _onJdkInstalled;
    private List<McVersionItem> _allVersions = [];

    public ObservableCollection<McVersionItem> FilteredVersions { get; } = [];
    public ObservableCollection<JdkPackageItem> JdkPackages { get; } = [];

    public IReadOnlyList<int> JdkMajorOptions { get; } = [21, 17, 8];
    public IReadOnlyList<string> JdkArchOptions { get; } = ["ARM64 (Apple Silicon)", "x64 (Intel/Rosetta)"];
    public IReadOnlyList<string> JdkVendorOptions { get; } = ["Azul Zulu", "Adoptium"];

    [ObservableProperty]
    private int _mirrorIndex = 1;

    [ObservableProperty]
    private bool _includeReleases = true;

    [ObservableProperty]
    private bool _includeSnapshots;

    [ObservableProperty]
    private string _versionFilterText = string.Empty;

    [ObservableProperty]
    private McVersionItem? _selectedMcVersion;

    [ObservableProperty]
    private bool _isFetchingManifest;

    [ObservableProperty]
    private bool _isDownloadingVersion;

    [ObservableProperty]
    private double _downloadProgress;

    [ObservableProperty]
    private string _downloadStatusText = "点击「刷新版本清单」获取最新 Minecraft 版本";

    [ObservableProperty]
    private int _selectedJdkMajorIndex;

    [ObservableProperty]
    private int _selectedJdkArchIndex;

    [ObservableProperty]
    private int _selectedJdkVendorIndex;

    [ObservableProperty]
    private JdkPackageItem? _selectedJdkPackage;

    [ObservableProperty]
    private bool _isFetchingJdk;

    [ObservableProperty]
    private bool _isInstallingJdk;

    [ObservableProperty]
    private double _jdkProgress;

    [ObservableProperty]
    private string _jdkStatusText = "支持拉取 Azul Zulu / Eclipse Adoptium macOS 归档包";

    public DownloadMirrorKind CurrentMirror => MirrorIndex == 0 ? DownloadMirrorKind.Official : DownloadMirrorKind.BmclApi;

    public DownloadPageViewModel(
        ILauncherBackend backend,
        Func<string> getMinecraftDir,
        Func<Task>? onVersionDownloaded = null,
        Action<string>? onJdkInstalled = null)
    {
        _backend = backend;
        _getMinecraftDir = getMinecraftDir;
        _onVersionDownloaded = onVersionDownloaded;
        _onJdkInstalled = onJdkInstalled;
    }

    partial void OnIncludeReleasesChanged(bool value) => ApplyVersionFilter();
    partial void OnIncludeSnapshotsChanged(bool value) => ApplyVersionFilter();
    partial void OnVersionFilterTextChanged(string value) => ApplyVersionFilter();

    public void SetAllVersions(IEnumerable<McVersionItem> versions)
    {
        _allVersions = versions.ToList();
        ApplyVersionFilter();
    }

    private void ApplyVersionFilter()
    {
        var query = VersionFilterText?.Trim() ?? string.Empty;
        var filtered = _allVersions.Where(v =>
        {
            var isRelease = string.Equals(v.Type, "release", StringComparison.OrdinalIgnoreCase);
            var isSnapshot = string.Equals(v.Type, "snapshot", StringComparison.OrdinalIgnoreCase);
            if (isRelease && !IncludeReleases) return false;
            if (isSnapshot && !IncludeSnapshots) return false;
            if (!isRelease && !isSnapshot && !IncludeSnapshots) return false;
            if (!string.IsNullOrEmpty(query) && !v.Id.Contains(query, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }).Take(120).ToList();

        FilteredVersions.Clear();
        foreach (var item in filtered) FilteredVersions.Add(item);
        if (FilteredVersions.Count > 0 && SelectedMcVersion is null)
            SelectedMcVersion = FilteredVersions[0];
    }

    [RelayCommand]
    private async Task FetchManifestAsync()
    {
        IsFetchingManifest = true;
        DownloadStatusText = CurrentMirror == DownloadMirrorKind.BmclApi
            ? "正在从 BMCLAPI 拉取版本清单..."
            : "正在从 Mojang 官方源拉取版本清单...";
        try
        {
            var versions = await _backend.FetchMinecraftManifestAsync(CurrentMirror);
            SetAllVersions(versions);
            DownloadStatusText = $"已获取 {versions.Count} 个版本（当前显示 {FilteredVersions.Count} 项）";
        }
        catch (Exception ex)
        {
            DownloadStatusText = $"拉取清单失败: {ex.Message}";
        }
        finally
        {
            IsFetchingManifest = false;
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedVersionAsync()
    {
        if (SelectedMcVersion is null || IsDownloadingVersion) return;

        IsDownloadingVersion = true;
        DownloadProgress = 0;
        DownloadStatusText = $"正在下载 {SelectedMcVersion.Id}...";
        try
        {
            var progress = new Progress<(double Progress, string Status)>(p =>
            {
                DownloadProgress = Math.Clamp(p.Progress * 100d, 0d, 100d);
                DownloadStatusText = p.Status;
            });

            await _backend.DownloadMinecraftVersionAsync(
                SelectedMcVersion,
                _getMinecraftDir(),
                CurrentMirror,
                progress);

            DownloadProgress = 100;
            DownloadStatusText = $"已完成下载: {SelectedMcVersion.Id}";
            if (_onVersionDownloaded is not null)
                await _onVersionDownloaded();
        }
        catch (Exception ex)
        {
            DownloadStatusText = $"下载失败: {ex.Message}";
        }
        finally
        {
            IsDownloadingVersion = false;
        }
    }

    [RelayCommand]
    private async Task FetchJdkPackagesAsync()
    {
        IsFetchingJdk = true;
        var major = JdkMajorOptions[Math.Clamp(SelectedJdkMajorIndex, 0, JdkMajorOptions.Count - 1)];
        var arch = SelectedJdkArchIndex == 1 ? McArchType.X64 : McArchType.Arm64;
        var vendor = SelectedJdkVendorIndex == 1 ? MacOsJdkVendor.EclipseAdoptium : MacOsJdkVendor.AzulZulu;

        JdkStatusText = $"正在查询 Java {major} ({arch}) 安装包...";
        try
        {
            var items = await _backend.FetchMacOsJdkCandidatesAsync(major, arch, vendor);
            JdkPackages.Clear();
            foreach (var item in items) JdkPackages.Add(item);
            if (JdkPackages.Count > 0) SelectedJdkPackage = JdkPackages[0];
            JdkStatusText = $"已找到 {JdkPackages.Count} 个可解压安装归档";
        }
        catch (Exception ex)
        {
            JdkStatusText = $"获取 JDK 列表失败: {ex.Message}";
        }
        finally
        {
            IsFetchingJdk = false;
        }
    }

    [RelayCommand]
    private async Task InstallSelectedJdkAsync()
    {
        if (SelectedJdkPackage is null || IsInstallingJdk) return;

        IsInstallingJdk = true;
        JdkProgress = 0;
        JdkStatusText = $"正在下载并安装 {SelectedJdkPackage.Name}...";
        try
        {
            var installRoot = Path.Combine(Paths.Data, "java-runtimes");
            var progress = new Progress<(double Progress, string Status)>(p =>
            {
                JdkProgress = Math.Clamp(p.Progress * 100d, 0d, 100d);
                JdkStatusText = p.Status;
            });

            var binaryPath = await _backend.InstallJdkAsync(SelectedJdkPackage, installRoot, progress);
            JdkProgress = 100;
            JdkStatusText = $"安装完成: {binaryPath}";
            _onJdkInstalled?.Invoke(binaryPath);
        }
        catch (Exception ex)
        {
            JdkStatusText = $"JDK 安装失败: {ex.Message}";
        }
        finally
        {
            IsInstallingJdk = false;
        }
    }
}
