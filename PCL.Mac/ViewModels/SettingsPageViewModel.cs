using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Core.App.Localization;
using PCL.Mac.Localization;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed partial class SettingsPageViewModel : ViewModelBase
{
    private readonly ILauncherBackend _backend;
    private readonly Action<LauncherPreferencesState> _onPreferencesChanged;
    private readonly Action<JavaRuntimeItem?> _onPrimaryJavaChanged;
    private bool _suppressSave;

    public Func<Task<string?>>? BrowseMcDirAsync { get; set; }
    public Func<Task<string?>>? BrowseJavaExecutableAsync { get; set; }

    public ObservableCollection<JavaRuntimeItem> JavaRuntimes { get; } = [];
    public IReadOnlyList<string> MirrorOptions { get; } = ["Official (Mojang)", "BMCLAPI Mirror"];
    public IReadOnlyList<string> LanguageOptions { get; } = ["简体中文 (zh-CN)", "English (en-US)"];

    [ObservableProperty]
    private string _defaultMinecraftDirectory = string.Empty;

    [ObservableProperty]
    private JavaRuntimeItem? _selectedJavaRuntime;

    [ObservableProperty]
    private string _manualJavaPath = string.Empty;

    [ObservableProperty]
    private bool _isScanningJava;

    [ObservableProperty]
    private string _javaStatusText = "点击「一键扫描 Java」发现本机 JDK/JRE";

    [ObservableProperty]
    private bool _autoMemory = true;

    [ObservableProperty]
    private int _maxMemoryMb = 4096;

    [ObservableProperty]
    private long _totalPhysicalMemoryMb = 16384;

    [ObservableProperty]
    private int _mirrorIndex = 1;

    [ObservableProperty]
    private int _languageIndex;

    [ObservableProperty]
    private string _secretProtectorStatus = string.Empty;

    public SettingsPageViewModel(
        ILauncherBackend backend,
        Action<LauncherPreferencesState> onPreferencesChanged,
        Action<JavaRuntimeItem?> onPrimaryJavaChanged)
    {
        _backend = backend;
        _onPreferencesChanged = onPreferencesChanged;
        _onPrimaryJavaChanged = onPrimaryJavaChanged;
        TotalPhysicalMemoryMb = Math.Max(4096, _backend.GetTotalPhysicalMemoryMb());
        SecretProtectorStatus = _backend.GetSecretProtectorStatus();
    }

    public void LoadFromPreferences(LauncherPreferencesState prefs)
    {
        _suppressSave = true;
        try
        {
            DefaultMinecraftDirectory = prefs.MinecraftDirectory;
            AutoMemory = prefs.AutoMemory;
            MaxMemoryMb = prefs.SelectedMemoryMb ?? 4096;
            MirrorIndex = prefs.DownloadMirror == DownloadMirrorKind.Official ? 0 : 1;
            LanguageIndex = prefs.LanguageCode.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }
        finally
        {
            _suppressSave = false;
        }
    }

    partial void OnDefaultMinecraftDirectoryChanged(string value) => NotifyPreferencesChanged();
    partial void OnAutoMemoryChanged(bool value) => NotifyPreferencesChanged();
    partial void OnMaxMemoryMbChanged(int value) => NotifyPreferencesChanged();
    partial void OnMirrorIndexChanged(int value) => NotifyPreferencesChanged();

    partial void OnSelectedJavaRuntimeChanged(JavaRuntimeItem? value) => _onPrimaryJavaChanged(value);

    partial void OnLanguageIndexChanged(int value)
    {
        if (_suppressSave) return;
        var code = value == 1 ? "en-US" : "zh-CN";
        LocalizationService.Apply(code, save: false);
        Loc.Instance.Refresh();
        NotifyPreferencesChanged();
    }

    private void NotifyPreferencesChanged()
    {
        if (_suppressSave) return;
        var mirror = MirrorIndex == 0 ? DownloadMirrorKind.Official : DownloadMirrorKind.BmclApi;
        var lang = LanguageIndex == 1 ? "en-US" : "zh-CN";
        var manualPaths = JavaRuntimes.Select(j => j.ExecutablePath).ToList();
        var current = _backend.LoadPreferences() with
        {
            MinecraftDirectory = DefaultMinecraftDirectory,
            AutoMemory = AutoMemory,
            SelectedMemoryMb = MaxMemoryMb,
            DownloadMirror = mirror,
            LanguageCode = lang,
            ManualJavaPaths = manualPaths
        };
        _onPreferencesChanged(current);
    }

    [RelayCommand]
    public async Task ScanJavaAsync()
    {
        IsScanningJava = true;
        JavaStatusText = "正在扫描 Java 运行时...";
        try
        {
            var extra = JavaRuntimes.Select(j => j.ExecutablePath).ToList();
            var list = await _backend.ScanJavaRuntimesAsync(extra);
            JavaRuntimes.Clear();
            foreach (var item in list) JavaRuntimes.Add(item);
            if (JavaRuntimes.Count > 0 && SelectedJavaRuntime is null)
                SelectedJavaRuntime = JavaRuntimes[0];
            JavaStatusText = $"共检测到 {JavaRuntimes.Count} 个 Java 运行时";
        }
        catch (Exception ex)
        {
            JavaStatusText = $"扫描失败: {ex.Message}";
        }
        finally
        {
            IsScanningJava = false;
        }
    }

    [RelayCommand]
    private async Task BrowseMinecraftDirectoryAsync()
    {
        if (BrowseMcDirAsync is null) return;
        var path = await BrowseMcDirAsync();
        if (!string.IsNullOrWhiteSpace(path))
            DefaultMinecraftDirectory = path;
    }

    [RelayCommand]
    private async Task BrowseAndAddJavaAsync()
    {
        if (BrowseJavaExecutableAsync is not null)
        {
            var chosen = await BrowseJavaExecutableAsync();
            if (!string.IsNullOrWhiteSpace(chosen))
                ManualJavaPath = chosen;
        }
        AddManualJava();
    }

    [RelayCommand]
    private void AddManualJava()
    {
        if (string.IsNullOrWhiteSpace(ManualJavaPath)) return;
        var probed = _backend.ProbeJavaExecutable(ManualJavaPath.Trim());
        if (probed is null)
        {
            JavaStatusText = $"无效的 Java 可执行路径: {ManualJavaPath}";
            return;
        }
        if (!JavaRuntimes.Any(j => string.Equals(j.ExecutablePath, probed.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
            JavaRuntimes.Insert(0, probed);
        SelectedJavaRuntime = probed;
        ManualJavaPath = string.Empty;
        JavaStatusText = $"已添加 Java {probed.MajorVersion} ({probed.ArchBadge})";
        NotifyPreferencesChanged();
    }
}
