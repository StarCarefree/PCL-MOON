using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Mac.Localization;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase
{
    private readonly ILauncherBackend _backend;
    private LauncherPreferencesState _preferences;

    public LaunchPageViewModel LaunchPage { get; }
    public InstancesPageViewModel InstancesPage { get; }
    public DiscoverPageViewModel DiscoverPage { get; }
    public DownloadPageViewModel DownloadPage { get; }
    public LogsPageViewModel LogsPage { get; }
    public SettingsPageViewModel SettingsPage { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLaunchSelected))]
    [NotifyPropertyChangedFor(nameof(IsInstancesSelected))]
    [NotifyPropertyChangedFor(nameof(IsDiscoverSelected))]
    [NotifyPropertyChangedFor(nameof(IsDownloadSelected))]
    [NotifyPropertyChangedFor(nameof(IsLogsSelected))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSelected))]
    [NotifyPropertyChangedFor(nameof(CurrentPageViewModel))]
    private NavPage _currentPage = NavPage.Launch;

    public bool IsLaunchSelected => CurrentPage == NavPage.Launch;
    public bool IsInstancesSelected => CurrentPage == NavPage.Instances;
    public bool IsDiscoverSelected => CurrentPage == NavPage.Discover;
    public bool IsDownloadSelected => CurrentPage == NavPage.Download;
    public bool IsLogsSelected => CurrentPage == NavPage.Logs;
    public bool IsSettingsSelected => CurrentPage == NavPage.Settings;

    public object CurrentPageViewModel => CurrentPage switch
    {
        NavPage.Instances => InstancesPage,
        NavPage.Discover => DiscoverPage,
        NavPage.Download => DownloadPage,
        NavPage.Logs => LogsPage,
        NavPage.Settings => SettingsPage,
        _ => LaunchPage
    };

    public string AppTitle => Basics.Metadata.Name;
    public string AppVersionText => $"v{Basics.VersionName} · {Basics.VersionBranch}";
    public string PlatformBadge
    {
        get
        {
            var t = McPlatformTarget.Current();
            return $"{t.OsName}/{t.ArchName}";
        }
    }

    public MainWindowViewModel() : this(new LocalLauncherBackend())
    {
    }

    public MainWindowViewModel(ILauncherBackend backend)
    {
        _backend = backend;
        _preferences = _backend.LoadPreferences();

        LaunchPage = new LaunchPageViewModel(
            _backend,
            () => _preferences,
            accountId =>
            {
                _preferences = _preferences with { SelectedAccountId = accountId };
                _backend.SavePreferences(_preferences);
            });

        InstancesPage = new InstancesPageViewModel(
            _backend,
            instance =>
            {
                LaunchPage.SelectedInstance = instance;
                _preferences = _preferences with { SelectedInstanceId = instance.Id };
                _backend.SavePreferences(_preferences);
                NavigateTo(NavPage.Launch);
            },
            newMcDir =>
            {
                _preferences = _preferences with { MinecraftDirectory = newMcDir };
                _backend.SavePreferences(_preferences);
                SettingsPage?.LoadFromPreferences(_preferences);
            });

        DownloadPage = new DownloadPageViewModel(
            _backend,
            () => _preferences.MinecraftDirectory,
            onVersionDownloaded: () => InstancesPage!.ScanInstancesAsync(),
            onJdkInstalled: javaPath =>
            {
                var probed = _backend.ProbeJavaExecutable(javaPath);
                if (probed is not null && SettingsPage is not null)
                {
                    SettingsPage.JavaRuntimes.Insert(0, probed);
                    SettingsPage.SelectedJavaRuntime = probed;
                    LaunchPage.SelectedJava = probed;
                }
            });

        LogsPage = new LogsPageViewModel(_backend);

        DiscoverPage = new DiscoverPageViewModel(_backend);
        DiscoverPage.NativeNavigationRequested += NavigateTo;

        SettingsPage = new SettingsPageViewModel(
            _backend,
            updatedPrefs =>
            {
                _preferences = updatedPrefs;
                _backend.SavePreferences(_preferences);
                InstancesPage!.MinecraftDirectory = _preferences.MinecraftDirectory;
                DownloadPage!.MirrorIndex = _preferences.DownloadMirror == DownloadMirrorKind.Official ? 0 : 1;
            },
            primaryJava => LaunchPage.SelectedJava = primaryJava);

        InstancesPage.MinecraftDirectory = _preferences.MinecraftDirectory;
        DownloadPage.MirrorIndex = _preferences.DownloadMirror == DownloadMirrorKind.Official ? 0 : 1;
        SettingsPage.LoadFromPreferences(_preferences);
    }

    [RelayCommand]
    public void NavigateTo(NavPage page)
    {
        CurrentPage = page;
    }

    public async Task InitializeAsync()
    {
        var langCode = string.IsNullOrWhiteSpace(_preferences.LanguageCode) ? "zh-CN" : _preferences.LanguageCode;
        LocalizationService.Apply(langCode, save: false);
        Loc.Instance.Refresh();

        LaunchPage.LoadAccounts(_preferences.SelectedAccountId);
        await InstancesPage.ScanInstancesAsync();
        await SettingsPage.ScanJavaAsync();

        if (!string.IsNullOrWhiteSpace(_preferences.SelectedInstanceId))
        {
            var matched = InstancesPage.Instances.FirstOrDefault(
                i => string.Equals(i.Id, _preferences.SelectedInstanceId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                InstancesPage.SelectedInstance = matched;
                LaunchPage.SelectedInstance = matched;
            }
        }
        else if (InstancesPage.Instances.Count > 0)
        {
            LaunchPage.SelectedInstance = InstancesPage.Instances[0];
        }

        if (SettingsPage.JavaRuntimes.Count > 0)
            LaunchPage.SelectedJava = SettingsPage.JavaRuntimes[0];
    }

    public void PopulateSmokeDemoState()
    {
        if (LaunchPage.Accounts.Count == 0)
        {
            LaunchPage.Accounts.Add(new AccountItem("demo-msa", "StarlightPilot", "8e4d12a0f44149a09f6f8e8c12a01b31", AccountKind.Microsoft));
            LaunchPage.Accounts.Add(new AccountItem("demo-off", "Alex_Mac", "0a1b2c3d4e5f60718293a4b5c6d7e8f9", AccountKind.Offline));
            LaunchPage.SelectedAccount = LaunchPage.Accounts[0];
        }

        if (InstancesPage.Instances.Count == 0)
        {
            var homeMc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "minecraft");
            var fabric1214 = new InstanceSummary(
                Id: "1.21.4-Fabric-0.16.10",
                DisplayName: "1.21.4-Fabric-0.16.10",
                MinecraftVersion: "1.21.4",
                LoaderName: "Fabric",
                MainClass: "net.fabricmc.loader.impl.launch.knot.KnotClient",
                RequiredJavaMajor: 21,
                VersionDirectory: Path.Combine(homeMc, "versions", "1.21.4-Fabric-0.16.10"),
                GameDirectory: Path.Combine(homeMc, "versions", "1.21.4-Fabric-0.16.10"),
                EffectiveArch: "ARM64",
                RequiresRosetta: false,
                ClasspathLibraryCount: 48,
                NativeLibraryCount: 7,
                NativeSummary: "Classpath 48 / Native 7 (arm64 · natives-macos-arm64)");
            var forge1122 = new InstanceSummary(
                Id: "1.12.2-Forge-14.23.5",
                DisplayName: "1.12.2-Forge-14.23.5",
                MinecraftVersion: "1.12.2",
                LoaderName: "Forge",
                MainClass: "net.minecraft.launchwrapper.Launch",
                RequiredJavaMajor: 8,
                VersionDirectory: Path.Combine(homeMc, "versions", "1.12.2-Forge-14.23.5"),
                GameDirectory: Path.Combine(homeMc, "versions", "1.12.2-Forge-14.23.5"),
                EffectiveArch: "X64",
                RequiresRosetta: true,
                ClasspathLibraryCount: 62,
                NativeLibraryCount: 4,
                NativeSummary: "Classpath 62 / Native 4 (Rosetta x64 · natives-osx)");

            InstancesPage.Instances.Add(fabric1214);
            InstancesPage.Instances.Add(forge1122);
            InstancesPage.SelectedInstance = forge1122;
            InstancesPage.StatusText = "共发现 2 个实例（演示模式）";
            LaunchPage.SelectedInstance = forge1122;
        }

        LaunchPage.LaunchProgress = 65;
        LaunchPage.LaunchStageText = "已就绪 · -XstartOnFirstThread & Rosetta 2 检查完成";
        LaunchPage.StatusBarText = "就绪，可一键启动或导出 macOS .sh 启动脚本";

        if (SettingsPage.JavaRuntimes.Count == 0)
        {
            SettingsPage.JavaRuntimes.Add(new JavaRuntimeItem(
                "/Library/Java/JavaVirtualMachines/zulu-21.jdk/Contents/Home/bin/java",
                "21.0.6", 21, "Azul Zulu", "ARM64"));
            SettingsPage.JavaRuntimes.Add(new JavaRuntimeItem(
                "/Library/Java/JavaVirtualMachines/temurin-17.jdk/Contents/Home/bin/java",
                "17.0.14", 17, "Eclipse Adoptium", "Universal"));
            SettingsPage.JavaRuntimes.Add(new JavaRuntimeItem(
                "/Library/Java/JavaVirtualMachines/zulu-8.jdk/Contents/Home/bin/java",
                "1.8.0_442", 8, "Azul Zulu", "x64"));
            SettingsPage.SelectedJavaRuntime = SettingsPage.JavaRuntimes[0];
            SettingsPage.JavaStatusText = "共检测到 3 个 Java 运行时";
            LaunchPage.SelectedJava = SettingsPage.JavaRuntimes[0];
        }

        if (DownloadPage.FilteredVersions.Count == 0)
        {
            DownloadPage.SetAllVersions([
                new McVersionItem("1.21.4", "release", "2024-12-03", "https://bmclapi2.bangbang93.com/v1/packages/1.21.4.json"),
                new McVersionItem("1.21.1", "release", "2024-08-08", "https://bmclapi2.bangbang93.com/v1/packages/1.21.1.json"),
                new McVersionItem("1.20.4", "release", "2023-12-07", "https://bmclapi2.bangbang93.com/v1/packages/1.20.4.json"),
                new McVersionItem("1.20.1", "release", "2023-06-12", "https://bmclapi2.bangbang93.com/v1/packages/1.20.1.json"),
                new McVersionItem("1.12.2", "release", "2017-09-18", "https://bmclapi2.bangbang93.com/v1/packages/1.12.2.json")
            ]);
            DownloadPage.DownloadProgress = 42;
            DownloadPage.DownloadStatusText = "BMCLAPI 镜像就绪 · 已加载 5 个演示版本";
        }

        if (DownloadPage.JdkPackages.Count == 0)
        {
            DownloadPage.JdkPackages.Add(new JdkPackageItem(
                "zulu21.40.17-ca-jdk21.0.6-macosx_aarch64.tar.gz",
                "Azul Zulu", "21.0.6", "ARM64", "tar.gz",
                "https://cdn.azul.com/zulu/bin/zulu21.40.17-ca-jdk21.0.6-macosx_aarch64.tar.gz",
                "demo-sha256", 204_472_320));
            DownloadPage.JdkPackages.Add(new JdkPackageItem(
                "OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.6_7.tar.gz",
                "Eclipse Adoptium", "21.0.6", "ARM64", "tar.gz",
                "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.6%2B7/OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.6_7.tar.gz",
                "demo-sha256", 211_812_352));
            DownloadPage.SelectedJdkPackage = DownloadPage.JdkPackages[0];
            DownloadPage.JdkStatusText = "已就绪 2 个 macOS ARM64 推荐 JDK 归档";
        }

        if (LogsPage.FilteredLogs.Count == 0)
        {
            LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Info, "PCL-MOON macOS 引擎初始化完成，已自动注入 -XstartOnFirstThread"));
            LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Info, "已禁用 Windows 专属钩子: -Dpclmoon.framegen.disabled=true -Dpclmoon.startup.mmcss.disabled=true"));
            LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Stdout, "[Render thread/INFO]: Setting user: StarlightPilot"));
            LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Stdout, "[Render thread/INFO]: Backend library: LWJGL version 3.3.3+5 (macOS Cocoa/Metal)"));
            LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Warn, "[main/WARN]: OpenAL initialized on CoreAudio device: MacBook Pro Speakers"));
            LogsPage.AppendLog(new GameLogLine(DateTimeOffset.Now, GameLogLevel.Stderr, "[Demo/STDERR]: Shader fallback test warning (non-fatal)"));
            LogsPage.StatusText = "正在监听游戏进程输出 (演示日志 6 行)";
        }

        if (DiscoverPage.Resources.Count == 0)
        {
            DiscoverPage.Resources.Add(new DiscoverResourceItem(
                "starrail-harpy-express",
                "StarRailHarpyExpress",
                "PCL-MOON",
                "SRE 哈比列车 · 内置跨平台测试整合包，支持原生 Apple Silicon 与 MacWebUiBridge 协议同步。",
                "MCL", "整合包", "内置推荐", "1.21.4",
                "https://gitee.com/canyue_1_0/mcl-index"));
            DiscoverPage.Resources.Add(new DiscoverResourceItem(
                "modrinth-fabulously-optimized",
                "Fabulously Optimized",
                "robotkoer",
                "基于 Fabric 的高性能优化整合包，默认针对 macOS Metal/OpenGL 与 Sodium 渲染栈调优。",
                "Modrinth", "整合包", "12,480,000", "1.21.4, 1.21.1",
                "https://modrinth.com/modpack/fabulously-optimized"));
            DiscoverPage.Resources.Add(new DiscoverResourceItem(
                "curseforge-all-the-mods-10",
                "All the Mods 10 - ATM10",
                "ATMTeam",
                "NeoForge 1.21.1 大型科技魔法全集成整合包，支持跨平台服务端与自动库校验。",
                "CurseForge", "整合包", "4,920,000", "1.21.1",
                "https://www.curseforge.com/minecraft/modpacks/all-the-mods-10"));
            DiscoverPage.Resources.Add(new DiscoverResourceItem(
                "mcmod-12345",
                "暮色森林 (The Twilight Forest)",
                "Benimatic",
                "MC百科收录经典冒险维度模组，支持多加载器与跨平台客户端。",
                "MC百科", "模组", "850,000 浏览", "1.21.1, 1.20.1",
                "https://www.mcmod.cn/"));
            DiscoverPage.SelectedResource = DiscoverPage.Resources[0];
            DiscoverPage.BridgeStatusText = "MacWebUiBridge 协议就绪 · 已加载 4 个多源资源（WKWebView / 原生面板双模）";
        }
    }
}
