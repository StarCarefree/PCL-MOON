using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.Test;

internal sealed class FakeLauncherBackend : ILauncherBackend
{
    private readonly List<AccountItem> _accounts =
    [
        new("acc-msa-1", "PilotOne", "8e4d12a0f44149a09f6f8e8c12a01b31", AccountKind.Microsoft, "token-1")
    ];

    private string? _selectedAccountId = "acc-msa-1";

    public event Action<GameLogLine>? LogReceived;
    public event Action<bool, string>? RunningStateChanged;

    public bool IsGameRunning { get; private set; }
    public bool ForceKillCalled { get; private set; }
    public string? LastOpenedFolder { get; private set; }
    public string? LastOpenedUrl { get; private set; }
    public Func<CancellationToken, Task<AccountItem?>>? CustomMicrosoftLoginAsync { get; set; }
    public LauncherPreferencesState Preferences { get; set; } = new(
        MinecraftDirectory: "/Users/tester/Library/Application Support/minecraft",
        SelectedMemoryMb: 4096,
        AutoMemory: true,
        DownloadMirror: DownloadMirrorKind.BmclApi,
        LanguageCode: "zh-CN",
        SelectedInstanceId: "1.21.4-Fabric",
        SelectedAccountId: "acc-msa-1");

    public IReadOnlyList<InstanceSummary> StubInstances { get; set; } =
    [
        new("1.21.4-Fabric", "1.21.4-Fabric", "1.21.4", "Fabric", "net.fabricmc.loader.impl.launch.knot.KnotClient", 21,
            "/mc/versions/1.21.4-Fabric", "/mc/versions/1.21.4-Fabric", "ARM64", false, 40, 6, "Classpath 40 / Native 6 (arm64)"),
        new("1.12.2-Forge", "1.12.2-Forge", "1.12.2", "Forge", "net.minecraft.launchwrapper.Launch", 8,
            "/mc/versions/1.12.2-Forge", "/mc/versions/1.12.2-Forge", "X64", true, 30, 3, "Classpath 30 / Native 3 (Rosetta x64)")
    ];

    public IReadOnlyList<JavaRuntimeItem> StubJavas { get; set; } =
    [
        new("/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java", "21.0.5", 21, "Zulu", "ARM64", true),
        new("/Library/Java/JavaVirtualMachines/zulu-8.jdk/Contents/Home/bin/java", "1.8.0_432", 8, "Zulu", "x64", true)
    ];

    public LauncherPreferencesState LoadPreferences() => Preferences;

    public void SavePreferences(LauncherPreferencesState preferences) => Preferences = preferences;

    public IReadOnlyList<AccountItem> LoadAccounts() => _accounts.ToArray();

    public string? GetSelectedAccountId() => _selectedAccountId;

    public void SelectAccount(string accountId) => _selectedAccountId = accountId;

    public AccountItem AddOfflineAccount(string playerName)
    {
        var item = new AccountItem($"offline-{_accounts.Count + 1}", playerName, McAccountStore.ComputeOfflineUuid(playerName), AccountKind.Offline);
        _accounts.Add(item);
        _selectedAccountId = item.Id;
        return item;
    }

    public void DeleteAccount(string accountId)
    {
        _accounts.RemoveAll(a => a.Id == accountId);
        if (_selectedAccountId == accountId)
            _selectedAccountId = _accounts.FirstOrDefault()?.Id;
    }

    public async Task<AccountItem?> StartMicrosoftLoginAsync(
        Action<McDeviceCodePromptInfo>? onDeviceCode,
        Action<string> statusCallback,
        CancellationToken cancellationToken = default)
    {
        onDeviceCode?.Invoke(new McDeviceCodePromptInfo(
            "TEST-8899",
            "https://www.microsoft.com/link",
            "Enter code TEST-8899",
            900));
        statusCallback("Fake MSA login waiting");

        if (CustomMicrosoftLoginAsync is not null)
            return await CustomMicrosoftLoginAsync(cancellationToken);

        var acc = new AccountItem("acc-msa-new", "NewPilot", "11112222333344445555666677778888", AccountKind.Microsoft, "token-new");
        _accounts.Add(acc);
        _selectedAccountId = acc.Id;
        return acc;
    }

    public Task<AccountItem> EnsureAccountFreshAsync(AccountItem account, CancellationToken cancellationToken = default) =>
        Task.FromResult(account);

    public Task<IReadOnlyList<DiscoverResourceItem>> SearchDiscoverResourcesAsync(
        string source,
        string query,
        CancellationToken cancellationToken = default)
    {
        var items = new List<DiscoverResourceItem>
        {
            new("sodium", "Sodium", "jellysquid3", "Rendering optimization", source == "All" ? "Modrinth" : source, "Optimization", "50M", "1.21.4", "https://modrinth.com/mod/sodium"),
            new("starrail", "星穹铁道整合包", "PCL-MOON", "Built-in preset", "MCL", "Modpack", "100k", "1.20.1", "https://gitee.com")
        };

        var filtered = string.IsNullOrWhiteSpace(query)
            ? items
            : items.Where(i => i.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        return Task.FromResult<IReadOnlyList<DiscoverResourceItem>>(filtered);
    }

    public Task<string> HandleWebUiMessageAsync(string uplinkJson, CancellationToken cancellationToken = default) =>
        Task.FromResult("{\"type\":\"status\",\"presented\":true}");

    public string GetSecretProtectorStatus() => "Test Keychain / Fallback Ready";

    public void OpenUrl(string url) => LastOpenedUrl = url;

    public Task<IReadOnlyList<InstanceSummary>> ScanInstancesAsync(string minecraftDirectory, CancellationToken cancellationToken = default) =>
        Task.FromResult(StubInstances);

    public Task<IReadOnlyList<JavaRuntimeItem>> ScanJavaRuntimesAsync(IReadOnlyList<string>? extraPaths = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(StubJavas);

    public JavaRuntimeItem? ProbeJavaExecutable(string executablePath) =>
        string.IsNullOrWhiteSpace(executablePath)
            ? null
            : new JavaRuntimeItem(executablePath, "21.0.5", 21, "Temurin", "ARM64", true);

    public Task<IReadOnlyList<McVersionItem>> FetchMinecraftManifestAsync(DownloadMirrorKind mirror, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<McVersionItem>>(
        [
            new("1.21.4", "release", "2024-12-03", "https://example.com/1.21.4.json"),
            new("25w02a", "snapshot", "2025-01-08", "https://example.com/25w02a.json")
        ]);

    public Task DownloadMinecraftVersionAsync(McVersionItem version, string minecraftDirectory, DownloadMirrorKind mirror, IProgress<(double Progress, string Status)>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report((1.0, $"Downloaded {version.Id}"));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<JdkPackageItem>> FetchMacOsJdkCandidatesAsync(int majorVersion, McArchType arch, MacOsJdkVendor vendor, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<JdkPackageItem>>(
        [
            new($"zulu-{majorVersion}-{arch}.tar.gz", vendor.ToString(), $"{majorVersion}.0.5", arch.ToString(), "tar.gz", "https://cdn.azul.com/zulu.tar.gz", new string('a', 64), 190_000_000)
        ]);

    public Task<string> InstallJdkAsync(JdkPackageItem candidate, string installRootDirectory, IProgress<(double Progress, string Status)>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report((1.0, "Installed"));
        return Task.FromResult($"{installRootDirectory}/{candidate.Name}/Contents/Home/bin/java");
    }

    public Task LaunchAsync(InstanceSummary instance, AccountItem account, JavaRuntimeItem? javaRuntime, LauncherPreferencesState preferences, IProgress<(double Progress, string Status)>? progress = null, CancellationToken cancellationToken = default)
    {
        IsGameRunning = true;
        progress?.Report((0.5, "Starting"));
        RunningStateChanged?.Invoke(true, $"Running {instance.DisplayName}");
        LogReceived?.Invoke(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Info, $"Launching {instance.Id} as {account.PlayerName}"));
        progress?.Report((1.0, "Running"));
        return Task.CompletedTask;
    }

    public string ExportLaunchShellScript(InstanceSummary instance, AccountItem account, JavaRuntimeItem? javaRuntime, LauncherPreferencesState preferences, string? outputFilePath = null) =>
        outputFilePath ?? $"/tmp/launch-{instance.Id}.sh";

    public void ForceKillGame()
    {
        ForceKillCalled = true;
        IsGameRunning = false;
        RunningStateChanged?.Invoke(false, "Killed");
    }

    public void OpenFolder(string path) => LastOpenedFolder = path;

    public long GetTotalPhysicalMemoryMb() => 16384;
}
