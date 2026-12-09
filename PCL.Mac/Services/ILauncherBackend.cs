using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Mac.Models;

namespace PCL.Mac.Services;

public interface ILauncherBackend
{
    event Action<GameLogLine>? LogReceived;
    event Action<bool, string>? RunningStateChanged;

    bool IsGameRunning { get; }

    LauncherPreferencesState LoadPreferences();
    void SavePreferences(LauncherPreferencesState preferences);

    IReadOnlyList<AccountItem> LoadAccounts();
    string? GetSelectedAccountId();
    void SelectAccount(string accountId);
    AccountItem AddOfflineAccount(string playerName);
    void DeleteAccount(string accountId);
    Task<AccountItem?> StartMicrosoftLoginAsync(
        Action<McDeviceCodePromptInfo>? onDeviceCode,
        Action<string> statusCallback,
        CancellationToken cancellationToken = default);

    Task<AccountItem> EnsureAccountFreshAsync(
        AccountItem account,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiscoverResourceItem>> SearchDiscoverResourcesAsync(
        string source,
        string query,
        CancellationToken cancellationToken = default);

    Task<string> HandleWebUiMessageAsync(
        string uplinkJson,
        CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<string>> HandleWebUiMessagesAsync(
        string uplinkJson,
        CancellationToken cancellationToken = default)
    {
        var single = await HandleWebUiMessageAsync(uplinkJson, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    string GetSecretProtectorStatus();

    void OpenUrl(string url);

    Task<IReadOnlyList<InstanceSummary>> ScanInstancesAsync(
        string minecraftDirectory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JavaRuntimeItem>> ScanJavaRuntimesAsync(
        IReadOnlyList<string>? extraPaths = null,
        CancellationToken cancellationToken = default);

    JavaRuntimeItem? ProbeJavaExecutable(string executablePath);

    Task<IReadOnlyList<McVersionItem>> FetchMinecraftManifestAsync(
        DownloadMirrorKind mirror,
        CancellationToken cancellationToken = default);

    Task DownloadMinecraftVersionAsync(
        McVersionItem version,
        string minecraftDirectory,
        DownloadMirrorKind mirror,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JdkPackageItem>> FetchMacOsJdkCandidatesAsync(
        int majorVersion,
        McArchType arch,
        MacOsJdkVendor vendor,
        CancellationToken cancellationToken = default);

    Task<string> InstallJdkAsync(
        JdkPackageItem candidate,
        string installRootDirectory,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken cancellationToken = default);

    Task LaunchAsync(
        InstanceSummary instance,
        AccountItem account,
        JavaRuntimeItem? javaRuntime,
        LauncherPreferencesState preferences,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken cancellationToken = default);

    string ExportLaunchShellScript(
        InstanceSummary instance,
        AccountItem account,
        JavaRuntimeItem? javaRuntime,
        LauncherPreferencesState preferences,
        string? outputFilePath = null);

    void ForceKillGame();
    void OpenFolder(string path);
    long GetTotalPhysicalMemoryMb();
}
