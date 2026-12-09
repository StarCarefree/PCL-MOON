using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App;
using PCL.Core.Minecraft;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Core.Minecraft.Java;
using PCL.Core.Minecraft.Java.Parser;
using PCL.Core.Minecraft.Profile;
using PCL.Core.Minecraft.Profile.Authentication;
using PCL.Core.Minecraft.Profile.Models;
using PCL.Core.Utils;
using PCL.Core.Utils.OS;
using PCL.Mac.Models;

namespace PCL.Mac.Services;

public sealed class LocalLauncherBackend : ILauncherBackend
{
    private readonly McAccountStore _accountStore;
    private readonly McVersionDownloadService _versionDownloadService;
    private readonly McJdkInstallService _jdkInstallService;
    private readonly McLaunchOrchestrator _orchestrator = new();
    private readonly ConcurrentDictionary<string, McManifestVersionEntry> _manifestCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MacOsJdkDownloadCandidate> _jdkCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _processLock = new();
    private McLaunchSession? _activeSession;

    public event Action<GameLogLine>? LogReceived;
    public event Action<bool, string>? RunningStateChanged;

    public bool IsGameRunning
    {
        get
        {
            lock (_processLock)
                return _activeSession is { Stage: McLaunchStage.Starting or McLaunchStage.Running };
        }
    }

    public LocalLauncherBackend(HttpClient? httpClient = null)
    {
        _accountStore = new McAccountStore();
        _accountStore.Load();
        _versionDownloadService = new McVersionDownloadService(httpClient);
        _jdkInstallService = new McJdkInstallService(httpClient);
    }

    public LauncherPreferencesState LoadPreferences()
    {
        var prefs = McLauncherPreferences.Load();
        var defaultMc = string.IsNullOrWhiteSpace(prefs.MinecraftDirectory)
            ? McLaunchCommandBuilder.GetDefaultMinecraftDirectory(McPlatformTarget.Current())
            : prefs.MinecraftDirectory;

        return new LauncherPreferencesState(
            MinecraftDirectory: defaultMc,
            SelectedMemoryMb: prefs.MemoryMb > 0 ? prefs.MemoryMb : 4096,
            AutoMemory: prefs.AutoMemory,
            DownloadMirror: prefs.DownloadMirror == McDownloadMirror.BmclApi
                ? DownloadMirrorKind.BmclApi
                : DownloadMirrorKind.Official,
            LanguageCode: string.IsNullOrWhiteSpace(prefs.LanguageCode) ? "zh-CN" : prefs.LanguageCode,
            SelectedInstanceId: prefs.SelectedInstanceId,
            SelectedAccountId: _accountStore.SelectedAccountId,
            ManualJavaPaths: prefs.CustomJavaPaths.ToArray());
    }

    public void SavePreferences(LauncherPreferencesState preferences)
    {
        var corePrefs = McLauncherPreferences.Load();
        corePrefs.MinecraftDirectory = preferences.MinecraftDirectory;
        corePrefs.MemoryMb = preferences.SelectedMemoryMb ?? 4096;
        corePrefs.AutoMemory = preferences.AutoMemory;
        corePrefs.DownloadMirror = preferences.DownloadMirror == DownloadMirrorKind.BmclApi
            ? McDownloadMirror.BmclApi
            : McDownloadMirror.Official;
        corePrefs.LanguageCode = preferences.LanguageCode;
        corePrefs.SelectedInstanceId = preferences.SelectedInstanceId;
        corePrefs.CustomJavaPaths = preferences.ManualJavaPaths?.ToList() ?? corePrefs.CustomJavaPaths;
        McLauncherPreferences.Save(corePrefs);
    }

    public IReadOnlyList<AccountItem> LoadAccounts()
    {
        _accountStore.Load();
        return _accountStore.Accounts.Select(MapAccount).ToList();
    }

    public string? GetSelectedAccountId() => _accountStore.SelectedAccountId;

    public void SelectAccount(string accountId)
    {
        if (_accountStore.SelectAccount(accountId))
            _accountStore.Save();
    }

    public AccountItem AddOfflineAccount(string playerName)
    {
        var added = _accountStore.AddOfflineAccount(playerName, select: true);
        _accountStore.Save();
        return MapAccount(added);
    }

    public void DeleteAccount(string accountId)
    {
        if (_accountStore.RemoveAccount(accountId))
            _accountStore.Save();
    }

    public async Task<AccountItem?> StartMicrosoftLoginAsync(
        Action<string> statusCallback,
        CancellationToken cancellationToken = default)
    {
        try
        {
            statusCallback("正在请求微软设备码...");
            var request = new AuthenticationRequest
            {
                DeviceCodeHandler = async (ctx, ct) =>
                {
                    statusCallback($"请在浏览器打开 {ctx.Data.VerificationUri} 并输入代码: {ctx.Data.UserCode}");
                    while (!ct.IsCancellationRequested)
                    {
                        var token = await ctx.PollAsync(ct).ConfigureAwait(false);
                        if (token is not null) return token;
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(ctx.Data.Interval ?? 5, 3)), ct).ConfigureAwait(false);
                    }
                    return null;
                }
            };

            var profile = await ProfileService.AuthenticateAsync(
                ProfileType.Microsoft, request, existing: null, select: true, cancellationToken).ConfigureAwait(false);

            var account = _accountStore.UpsertMicrosoftAccount(
                profile.UserName,
                profile.Uuid,
                profile.AccessToken,
                profile.RefreshToken,
                profile.ExpiresAt,
                select: true);
            _accountStore.Save();
            statusCallback($"已登录微软账号: {account.PlayerName}");
            return MapAccount(account);
        }
        catch (OperationCanceledException)
        {
            statusCallback("微软登录已取消");
            return null;
        }
        catch (Exception ex)
        {
            statusCallback($"微软登录未完成: {ex.Message}");
            return null;
        }
    }

    public Task<IReadOnlyList<InstanceSummary>> ScanInstancesAsync(
        string minecraftDirectory,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<InstanceSummary>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instances = McInstanceCatalog.ScanInstances(minecraftDirectory, McPlatformTarget.Current());
            return instances.Select(MapInstance).ToList();
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<JavaRuntimeItem>> ScanJavaRuntimesAsync(
        IReadOnlyList<string>? extraPaths = null,
        CancellationToken cancellationToken = default)
    {
        var manager = JavaService.CreateDefaultManager();
        await manager.ScanJavaAsync(force: true).ConfigureAwait(false);

        var items = new Dictionary<string, JavaRuntimeItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manager.GetSortedJavaList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exePath = Path.Combine(
                entry.Installation.JavaFolder,
                OperatingSystem.IsWindows() ? "java.exe" : "java");
            var mapped = MapJavaInstallation(entry.Installation, exePath, entry.IsEnabled);
            items[mapped.ExecutablePath] = mapped;
        }

        if (extraPaths is not null)
        {
            foreach (var extra in extraPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                var probed = ProbeJavaExecutable(extra);
                if (probed is not null)
                    items[probed.ExecutablePath] = probed;
            }
        }

        return items.Values
            .OrderByDescending(j => j.MajorVersion)
            .ThenBy(j => j.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public JavaRuntimeItem? ProbeJavaExecutable(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return null;

        if (!OperatingSystem.IsWindows())
        {
            var machParser = new MachOHeaderParser();
            var parsed = machParser.Parse(executablePath);
            if (parsed is not null)
            {
                var header = MachOHeaderParser.ParseFile(executablePath);
                var badge = header.IsValid
                    ? header.SupportsArm64 && header.SupportsX86_64 ? "Universal"
                      : header.SupportsArm64 ? "ARM64"
                      : header.SupportsX86_64 ? "x64"
                      : "x86"
                    : FormatMachineType(parsed.Architecture);
                return new JavaRuntimeItem(executablePath, parsed.Version.ToString(), parsed.MajorVersion, parsed.Brand.ToString(), badge);
            }
        }

        var peParser = new PeHeaderParser();
        var winParsed = peParser.Parse(executablePath);
        if (winParsed is not null)
        {
            return new JavaRuntimeItem(
                executablePath,
                winParsed.Version.ToString(),
                winParsed.MajorVersion,
                winParsed.Brand.ToString(),
                FormatMachineType(winParsed.Architecture));
        }

        var binDir = Path.GetDirectoryName(executablePath);
        var homeDir = string.IsNullOrEmpty(binDir) ? null : Directory.GetParent(binDir)?.FullName;
        var (ver, major, brand) = ReadReleaseFile(homeDir);
        return new JavaRuntimeItem(executablePath, ver, major, brand, Environment.Is64BitOperatingSystem ? "x64" : "x86");
    }

    public async Task<IReadOnlyList<McVersionItem>> FetchMinecraftManifestAsync(
        DownloadMirrorKind mirror,
        CancellationToken cancellationToken = default)
    {
        var coreMirror = mirror == DownloadMirrorKind.BmclApi ? McDownloadMirror.BmclApi : McDownloadMirror.Official;
        var entries = await _versionDownloadService.GetVersionManifestAsync(coreMirror, cancellationToken).ConfigureAwait(false);
        _manifestCache.Clear();
        var list = new List<McVersionItem>(entries.Count);
        foreach (var entry in entries)
        {
            _manifestCache[entry.Id] = entry;
            list.Add(new McVersionItem(
                entry.Id,
                entry.Type,
                entry.ReleaseTime == DateTimeOffset.MinValue ? "-" : entry.ReleaseTime.ToString("yyyy-MM-dd"),
                entry.Url));
        }
        return list;
    }

    public async Task DownloadMinecraftVersionAsync(
        McVersionItem version,
        string minecraftDirectory,
        DownloadMirrorKind mirror,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var coreMirror = mirror == DownloadMirrorKind.BmclApi ? McDownloadMirror.BmclApi : McDownloadMirror.Official;
        var coreProgress = progress is null
            ? null
            : new Progress<McDownloadProgress>(p => progress.Report((p.Ratio, $"{p.Stage}: {p.CurrentItem} ({p.CompletedCount}/{p.TotalCount})")));

        if (_manifestCache.TryGetValue(version.Id, out var entry))
        {
            await _versionDownloadService.DownloadVersionAsync(
                entry, minecraftDirectory, McPlatformTarget.Current(), coreMirror, progress: coreProgress, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _versionDownloadService.DownloadVersionAsync(
                version.Id, minecraftDirectory, McPlatformTarget.Current(), coreMirror, progress: coreProgress, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<JdkPackageItem>> FetchMacOsJdkCandidatesAsync(
        int majorVersion,
        McArchType arch,
        MacOsJdkVendor vendor,
        CancellationToken cancellationToken = default)
    {
        var candidates = await _jdkInstallService.FetchAvailablePackagesAsync(majorVersion, arch, vendor, cancellationToken).ConfigureAwait(false);
        foreach (var c in candidates)
            _jdkCache[c.DownloadUrl] = c;

        return candidates.Select(c => new JdkPackageItem(
            Name: c.Name,
            Vendor: c.Vendor == MacOsJdkVendor.AzulZulu ? "Azul Zulu" : "Eclipse Adoptium",
            Version: c.Version?.ToString() ?? majorVersion.ToString(),
            Arch: c.Architecture.ToString().ToUpperInvariant(),
            ArchiveType: c.ArchiveType,
            DownloadUrl: c.DownloadUrl,
            Sha256: c.Sha256,
            SizeBytes: c.Size)).ToList();
    }

    public async Task<string> InstallJdkAsync(
        JdkPackageItem candidate,
        string installRootDirectory,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!_jdkCache.TryGetValue(candidate.DownloadUrl, out var coreCandidate))
        {
            var vendor = candidate.Vendor.Contains("Zulu", StringComparison.OrdinalIgnoreCase)
                ? MacOsJdkVendor.AzulZulu
                : MacOsJdkVendor.EclipseAdoptium;
            var arch = candidate.Arch.Equals("X64", StringComparison.OrdinalIgnoreCase)
                ? McArchType.X64
                : McArchType.Arm64;
            Version.TryParse(candidate.Version, out var parsedVer);
            coreCandidate = new MacOsJdkDownloadCandidate(
                vendor, candidate.Name, parsedVer, arch, candidate.ArchiveType, candidate.DownloadUrl, candidate.Sha256, candidate.SizeBytes);
        }

        var coreProgress = progress is null
            ? null
            : new Progress<McJdkInstallProgress>(p => progress.Report((p.Ratio, p.Stage)));

        var result = await _jdkInstallService.InstallAsync(coreCandidate, installRootDirectory, coreProgress, cancellationToken).ConfigureAwait(false);
        return result.JavaBinaryPath;
    }

    public async Task LaunchAsync(
        InstanceSummary instance,
        AccountItem account,
        JavaRuntimeItem? javaRuntime,
        LauncherPreferencesState preferences,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var coreInstance = McInstanceCatalog.LoadInstance(instance.VersionDirectory, preferences.MinecraftDirectory, McPlatformTarget.Current())
                           ?? throw new FileNotFoundException($"无法加载实例: {instance.VersionDirectory}");

        var request = BuildLaunchRequest(coreInstance, account, javaRuntime, preferences);
        var stageProgress = progress is null
            ? null
            : new Progress<McLaunchStage>(s => progress.Report((StageToProgress(s), StageToText(s))));

        var session = await _orchestrator.LaunchAsync(
            request,
            onLog: line => LogReceived?.Invoke(new GameLogLine(
                line.Timestamp,
                line.IsError ? GameLogLevel.Stderr : GameLogLevel.Stdout,
                line.Line)),
            stageProgress: stageProgress,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        lock (_processLock) _activeSession = session;
        RunningStateChanged?.Invoke(true, $"正在运行 {instance.DisplayName} (PID {session.ProcessId})");
        LogReceived?.Invoke(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Info, $"已启动 {session.Command.FileName} (PID {session.ProcessId})"));

        _ = session.CompletionTask.ContinueWith(t =>
        {
            lock (_processLock)
            {
                if (ReferenceEquals(_activeSession, session))
                    _activeSession = null;
            }
            var status = t.IsCanceled ? "游戏启动已取消"
                : t.IsFaulted ? $"游戏异常退出: {t.Exception?.GetBaseException().Message}"
                : $"游戏已退出 (ExitCode={t.Result})";
            LogReceived?.Invoke(new GameLogLine(DateTimeOffset.Now, t.IsFaulted ? GameLogLevel.Error : GameLogLevel.Info, status));
            RunningStateChanged?.Invoke(false, status);
            session.Dispose();
        }, TaskScheduler.Default);
    }

    public string ExportLaunchShellScript(
        InstanceSummary instance,
        AccountItem account,
        JavaRuntimeItem? javaRuntime,
        LauncherPreferencesState preferences,
        string? outputFilePath = null)
    {
        var exportTarget = OperatingSystem.IsWindows() ? McPlatformTarget.MacOsArm64() : McPlatformTarget.Current();
        var coreInstance = McInstanceCatalog.LoadInstance(instance.VersionDirectory, preferences.MinecraftDirectory, exportTarget);

        McLaunchCommand command;
        if (coreInstance is not null)
        {
            var plan = _orchestrator.PrepareLaunchPlan(BuildLaunchRequest(coreInstance, account, javaRuntime, preferences, exportTarget));
            command = plan.Command;
        }
        else
        {
            command = McLaunchCommandBuilder.Build(new McLaunchCommandOptions
            {
                Target = exportTarget,
                JavaExecutablePath = javaRuntime?.ExecutablePath ?? "/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java",
                MinecraftDirectory = preferences.MinecraftDirectory,
                GameDirectory = instance.GameDirectory,
                VersionName = instance.Id,
                MainClass = instance.MainClass,
                PlayerName = account.PlayerName,
                Uuid = account.Uuid,
                AccessToken = account.AccessToken,
                UserType = account.Kind == AccountKind.Microsoft ? "msa" : "mojang",
                MaxMemoryMb = preferences.AutoMemory ? 4096 : (preferences.SelectedMemoryMb ?? 4096),
                MinMemoryMb = 512
            });
        }

        var destination = outputFilePath ?? Path.Combine(Paths.Data, $"launch-{instance.Id}.sh");
        return McLaunchOrchestrator.ExportLaunchScript(command, destination);
    }

    public void ForceKillGame()
    {
        lock (_processLock)
        {
            _activeSession?.Kill(entireProcessTree: true);
        }
    }

    public void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{path}\"") { UseShellExecute = false });
            else if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = false });
        }
        catch
        {
        }
    }

    public long GetTotalPhysicalMemoryMb()
    {
        try
        {
            var bytes = HardwareInfo.GetPhysicalMemoryBytes();
            return bytes.Total > 0 ? (long)(bytes.Total / (1024 * 1024)) : 16384;
        }
        catch
        {
            return 16384;
        }
    }

    private static McLaunchRequest BuildLaunchRequest(
        McInstanceInfo instance,
        AccountItem account,
        JavaRuntimeItem? javaRuntime,
        LauncherPreferencesState preferences,
        McPlatformTarget? targetOverride = null)
    {
        var maxMem = preferences.AutoMemory ? 4096 : (preferences.SelectedMemoryMb ?? 4096);
        return new McLaunchRequest(
            Instance: instance,
            Target: targetOverride ?? McPlatformTarget.Current(),
            Account: new McLauncherAccount(
                account.Id,
                account.Kind == AccountKind.Microsoft ? McAccountType.Microsoft : McAccountType.Offline,
                account.PlayerName,
                account.Uuid,
                account.AccessToken),
            ExplicitJavaPath: javaRuntime?.ExecutablePath,
            MaxMemoryMb: maxMem,
            MinMemoryMb: Math.Min(512, maxMem),
            ExtractNativesBeforeLaunch: true,
            FailOnMissingFiles: false);
    }

    private static AccountItem MapAccount(McLauncherAccount account) => new(
        account.Id,
        account.PlayerName,
        account.Uuid,
        account.Type == McAccountType.Microsoft ? AccountKind.Microsoft : AccountKind.Offline,
        account.AccessToken,
        account.ExpiresAt);

    private static InstanceSummary MapInstance(McInstanceInfo info) => new(
        Id: info.Id,
        DisplayName: info.Id,
        MinecraftVersion: info.MinecraftVersion,
        LoaderName: info.LoaderType.ToString(),
        MainClass: info.MainClass,
        RequiredJavaMajor: info.RequiredJavaMajorVersion,
        VersionDirectory: info.VersionDirectory,
        GameDirectory: info.GameDirectory,
        EffectiveArch: info.NativeSummary.EffectiveTarget.ArchName.ToUpperInvariant(),
        RequiresRosetta: info.NativeSummary.RequiresRosetta,
        ClasspathLibraryCount: info.NativeSummary.ClasspathLibrariesCount,
        NativeLibraryCount: info.NativeSummary.NativeLibrariesCount,
        NativeSummary: info.NativeSummary.Describe());

    private static JavaRuntimeItem MapJavaInstallation(JavaInstallation inst, string exePath, bool isEnabled) => new(
        exePath,
        inst.Version.ToString(),
        inst.MajorVersion,
        inst.Brand.ToString(),
        FormatMachineType(inst.Architecture),
        isEnabled);

    private static string FormatMachineType(MachineType arch) => arch switch
    {
        MachineType.ARM64 => "ARM64",
        MachineType.AMD64 => "x64",
        MachineType.I386 => "x86",
        _ => "Unknown"
    };

    private static (string Version, int Major, string Brand) ReadReleaseFile(string? javaHome)
    {
        if (string.IsNullOrWhiteSpace(javaHome)) return ("Unknown", 0, "Java");
        var releaseFile = Path.Combine(javaHome, "release");
        if (!File.Exists(releaseFile)) return ("Unknown", 0, "Java");

        string version = "Unknown";
        string brand = "OpenJDK";
        foreach (var line in File.ReadLines(releaseFile))
        {
            if (line.StartsWith("JAVA_VERSION=", StringComparison.Ordinal))
                version = line["JAVA_VERSION=".Length..].Trim().Trim('"');
            else if (line.StartsWith("IMPLEMENTOR=", StringComparison.Ordinal))
                brand = line["IMPLEMENTOR=".Length..].Trim().Trim('"');
        }

        var major = 0;
        var parts = version.Split('.', '_');
        if (parts.Length > 0 && int.TryParse(parts[0], out var first))
            major = first == 1 && parts.Length > 1 && int.TryParse(parts[1], out var second) ? second : first;
        return (version, major, brand);
    }

    private static double StageToProgress(McLaunchStage stage) => stage switch
    {
        McLaunchStage.Preparing => 0.15,
        McLaunchStage.CheckingFiles => 0.35,
        McLaunchStage.ExtractingNatives => 0.55,
        McLaunchStage.BuildingCommand => 0.75,
        McLaunchStage.Starting => 0.9,
        McLaunchStage.Running => 1.0,
        _ => 0.0
    };

    private static string StageToText(McLaunchStage stage) => stage switch
    {
        McLaunchStage.Preparing => "正在准备实例与 Java...",
        McLaunchStage.CheckingFiles => "正在检查依赖文件...",
        McLaunchStage.ExtractingNatives => "正在解压原生库...",
        McLaunchStage.BuildingCommand => "正在生成启动命令...",
        McLaunchStage.Starting => "正在拉起游戏进程...",
        McLaunchStage.Running => "游戏正在运行",
        McLaunchStage.Exited => "游戏已退出",
        McLaunchStage.Cancelled => "已取消启动",
        McLaunchStage.Failed => "启动失败",
        _ => stage.ToString()
    };
}
