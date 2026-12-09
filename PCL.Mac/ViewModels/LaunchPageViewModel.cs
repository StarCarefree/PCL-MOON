using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Mac.Localization;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed partial class LaunchPageViewModel : ViewModelBase
{
    private readonly ILauncherBackend _backend;
    private readonly Func<LauncherPreferencesState> _getPreferences;
    private readonly Action<string?> _onAccountSelected;
    private CancellationTokenSource? _launchCts;
    private CancellationTokenSource? _oauthCts;

    public Func<string, Task>? CopyToClipboardAsync { get; set; }

    public ObservableCollection<AccountItem> Accounts { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedAccount))]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    private AccountItem? _selectedAccount;

    [ObservableProperty]
    private string _newOfflineUsername = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedInstance))]
    [NotifyPropertyChangedFor(nameof(ShowRosettaHint))]
    [NotifyPropertyChangedFor(nameof(ShowNativeArm64Hint))]
    [NotifyPropertyChangedFor(nameof(InstanceTitle))]
    [NotifyPropertyChangedFor(nameof(InstanceMetaText))]
    [NotifyPropertyChangedFor(nameof(InstanceNativeSummaryText))]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    private InstanceSummary? _selectedInstance;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JavaSummaryText))]
    private JavaRuntimeItem? _selectedJava;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    private bool _isLaunching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    private bool _isGameRunning;

    [ObservableProperty]
    private double _launchProgress;

    [ObservableProperty]
    private string _launchStageText = string.Empty;

    [ObservableProperty]
    private string _statusBarText = Loc.Instance.LaunchStatusIdle;

    [ObservableProperty]
    private string _exportedScriptHint = string.Empty;

    [ObservableProperty]
    private bool _isDeviceCodePending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeviceCode))]
    private string _deviceUserCode = string.Empty;

    [ObservableProperty]
    private string _deviceVerificationUri = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeviceAuthMessage))]
    private string _deviceAuthStatusText = string.Empty;

    public bool HasSelectedAccount => SelectedAccount is not null;
    public bool HasSelectedInstance => SelectedInstance is not null;
    public bool ShowRosettaHint => SelectedInstance?.RequiresRosetta == true;
    public bool ShowNativeArm64Hint => SelectedInstance is { RequiresRosetta: false };
    public bool CanLaunch => !IsLaunching && !IsGameRunning && SelectedInstance is not null && SelectedAccount is not null;
    public bool HasDeviceCode => !string.IsNullOrWhiteSpace(DeviceUserCode);
    public bool HasDeviceAuthMessage => !string.IsNullOrWhiteSpace(DeviceAuthStatusText) || IsDeviceCodePending;

    public string InstanceTitle => SelectedInstance?.DisplayName ?? Loc.Instance.NoInstanceSelected;

    public string InstanceMetaText => SelectedInstance is null
        ? "-"
        : $"MC {SelectedInstance.MinecraftVersion} · {SelectedInstance.LoaderName} · Java {SelectedInstance.RequiredJavaMajor}+ · {SelectedInstance.EffectiveArch}";

    public string InstanceNativeSummaryText => SelectedInstance?.NativeSummary ?? string.Empty;

    public string JavaSummaryText => SelectedJava is null
        ? "Auto (System / Scanned)"
        : $"Java {SelectedJava.MajorVersion} ({SelectedJava.BrandName} · {SelectedJava.ArchBadge})";

    public LaunchPageViewModel(
        ILauncherBackend backend,
        Func<LauncherPreferencesState> getPreferences,
        Action<string?> onAccountSelected)
    {
        _backend = backend;
        _getPreferences = getPreferences;
        _onAccountSelected = onAccountSelected;

        _backend.RunningStateChanged += (running, message) =>
        {
            void Update()
            {
                IsGameRunning = running;
                StatusBarText = message;
            }

            if (Dispatcher.UIThread.CheckAccess()) Update();
            else Dispatcher.UIThread.Post(Update);
        };
    }

    partial void OnSelectedAccountChanged(AccountItem? value)
    {
        if (value is not null)
        {
            _backend.SelectAccount(value.Id);
            _onAccountSelected(value.Id);
        }
    }

    public void LoadAccounts(string? preferredAccountId = null)
    {
        Accounts.Clear();
        var loaded = _backend.LoadAccounts();
        foreach (var item in loaded) Accounts.Add(item);

        var targetId = preferredAccountId ?? _backend.GetSelectedAccountId();
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            foreach (var acc in Accounts)
            {
                if (string.Equals(acc.Id, targetId, StringComparison.Ordinal))
                {
                    SelectedAccount = acc;
                    return;
                }
            }
        }
        if (Accounts.Count > 0) SelectedAccount = Accounts[0];
    }

    [RelayCommand]
    private void AddOfflineAccount()
    {
        var name = string.IsNullOrWhiteSpace(NewOfflineUsername) ? "Steve" : NewOfflineUsername.Trim();
        var created = _backend.AddOfflineAccount(name);
        LoadAccounts(created.Id);
        NewOfflineUsername = string.Empty;
        StatusBarText = $"已添加离线账号: {created.PlayerName}";
    }

    [RelayCommand]
    private void DeleteSelectedAccount()
    {
        if (SelectedAccount is null) return;
        var name = SelectedAccount.PlayerName;
        _backend.DeleteAccount(SelectedAccount.Id);
        SelectedAccount = null;
        LoadAccounts();
        StatusBarText = $"已删除账号: {name}";
    }

    [RelayCommand]
    private async Task StartMicrosoftLoginAsync()
    {
        if (IsDeviceCodePending) return;

        _oauthCts?.Dispose();
        _oauthCts = new CancellationTokenSource();
        IsDeviceCodePending = true;
        DeviceUserCode = string.Empty;
        DeviceVerificationUri = string.Empty;
        DeviceAuthStatusText = "正在向 Microsoft 请求设备登录码...";
        StatusBarText = "正在启动微软 OAuth 设备码登录...";

        try
        {
            var account = await _backend.StartMicrosoftLoginAsync(
                prompt =>
                {
                    void ApplyPrompt()
                    {
                        DeviceUserCode = prompt.UserCode;
                        DeviceVerificationUri = prompt.VerificationUri;
                        DeviceAuthStatusText = $"请在浏览器打开 {prompt.VerificationUri} 并输入代码 {prompt.UserCode}（{prompt.ExpiresInSeconds}s 内有效）";
                    }

                    if (Dispatcher.UIThread.CheckAccess()) ApplyPrompt();
                    else Dispatcher.UIThread.Post(ApplyPrompt);
                },
                msg =>
                {
                    void UpdateStatus()
                    {
                        DeviceAuthStatusText = msg;
                        StatusBarText = msg;
                    }

                    if (Dispatcher.UIThread.CheckAccess()) UpdateStatus();
                    else Dispatcher.UIThread.Post(UpdateStatus);
                },
                _oauthCts.Token);

            if (account is not null)
            {
                LoadAccounts(account.Id);
                DeviceUserCode = string.Empty;
                DeviceVerificationUri = string.Empty;
            }
        }
        finally
        {
            IsDeviceCodePending = false;
        }
    }

    [RelayCommand]
    private async Task CopyDeviceCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(DeviceUserCode) || CopyToClipboardAsync is null) return;
        await CopyToClipboardAsync(DeviceUserCode);
        StatusBarText = $"已复制设备码 {DeviceUserCode} 到剪贴板";
    }

    [RelayCommand]
    private void OpenDeviceVerificationUrl()
    {
        if (!string.IsNullOrWhiteSpace(DeviceVerificationUri))
            _backend.OpenUrl(DeviceVerificationUri);
    }

    [RelayCommand]
    private void CancelMicrosoftLogin()
    {
        _oauthCts?.Cancel();
        IsDeviceCodePending = false;
        DeviceAuthStatusText = "已取消微软 OAuth 登录";
        StatusBarText = DeviceAuthStatusText;
    }

    [RelayCommand]
    private async Task LaunchAsync()
    {
        if (SelectedInstance is null || SelectedAccount is null || IsLaunching) return;

        _launchCts?.Dispose();
        _launchCts = new CancellationTokenSource();
        IsLaunching = true;
        LaunchProgress = 5;
        LaunchStageText = "正在检查账号令牌与启动环境...";
        StatusBarText = $"正在启动 {SelectedInstance.DisplayName}...";

        try
        {
            var activeAccount = SelectedAccount;
            if (activeAccount.Kind == AccountKind.Microsoft)
            {
                LaunchStageText = "正在校验并刷新微软登录令牌...";
                activeAccount = await _backend.EnsureAccountFreshAsync(activeAccount, _launchCts.Token);
                SelectedAccount = activeAccount;
            }

            var progress = new Progress<(double Progress, string Status)>(p =>
            {
                LaunchProgress = Math.Clamp(p.Progress * 100d, 0d, 100d);
                LaunchStageText = p.Status;
            });

            await _backend.LaunchAsync(
                SelectedInstance,
                activeAccount,
                SelectedJava,
                _getPreferences(),
                progress,
                _launchCts.Token);
        }
        catch (OperationCanceledException)
        {
            LaunchStageText = "已取消启动";
            StatusBarText = "启动已取消";
        }
        catch (Exception ex)
        {
            LaunchStageText = "启动失败";
            StatusBarText = $"启动失败: {ex.Message}";
        }
        finally
        {
            IsLaunching = false;
        }
    }

    [RelayCommand]
    private void CancelLaunch()
    {
        _launchCts?.Cancel();
        if (IsGameRunning)
            _backend.ForceKillGame();
        LaunchStageText = "正在中止...";
    }

    [RelayCommand]
    private void ExportShellScript()
    {
        if (SelectedInstance is null || SelectedAccount is null)
        {
            StatusBarText = "请先选择一个实例和账号再导出启动脚本";
            return;
        }

        try
        {
            var path = _backend.ExportLaunchShellScript(
                SelectedInstance,
                SelectedAccount,
                SelectedJava,
                _getPreferences());
            ExportedScriptHint = path;
            StatusBarText = $"已导出启动脚本: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusBarText = $"导出 .sh 失败: {ex.Message}";
        }
    }
}
