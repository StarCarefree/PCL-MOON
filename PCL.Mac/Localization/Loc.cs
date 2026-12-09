using System;
using CommunityToolkit.Mvvm.ComponentModel;
using PCL.Core.App.Localization;

namespace PCL.Mac.Localization;

public sealed class Loc : ObservableObject
{
    public static Loc Instance { get; } = new();

    private Loc()
    {
        LocalizationService.LanguageChanged += OnCoreLanguageChanged;
    }

    private void OnCoreLanguageChanged() => OnPropertyChanged(string.Empty);

    public bool IsEnglish =>
        LocalizationService.CurrentLanguage.Code.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public void Refresh() => OnPropertyChanged(string.Empty);

    private string T(string zh, string en) => IsEnglish ? en : zh;

    public string AppSubtitle => T("星遥跨平台桌面版 · macOS / Avalonia", "Starlight Cross-Platform · macOS / Avalonia");

    public string NavLaunch => T("启动", "Launch");
    public string NavInstances => T("实例管理", "Instances");
    public string NavDiscover => T("资源探索", "Discover");
    public string NavDownload => T("下载中心", "Download");
    public string NavLogs => T("游戏日志", "Logs");
    public string NavSettings => T("设置", "Settings");

    public string DiscoverTitle => T("资源探索", "Discover Resources");
    public string DiscoverSubtitle => T("CurseForge / Modrinth / MCL 整合包与 MC百科跨平台浏览（WebUi 协议桥接）", "Browse CurseForge, Modrinth, MCL packs & MCMOD via WebUi bridge");
    public string DiscoverSearchWatermark => T("搜索整合包、模组、光影或关键字...", "Search modpacks, mods, shaders or keywords...");
    public string DiscoverSearchButton => T("搜索", "Search");
    public string DiscoverRefreshButton => T("刷新目录", "Refresh");
    public string DiscoverOpenLink => T("浏览器打开", "Open Link");
    public string CopyDeviceCode => T("复制代码", "Copy Code");
    public string OpenVerificationUrl => T("打开浏览器登录", "Open Browser");
    public string CancelMicrosoftLogin => T("取消登录", "Cancel");
    public string SecurityProtectorLabel => T("凭据密钥保护器", "Secret Protector");

    public string LaunchTitle => T("启动游戏", "Launch Minecraft");
    public string LaunchSubtitle => T("选择账号与游戏实例，配置并启动客户端", "Select account and instance to launch");
    public string AccountCardTitle => T("玩家账号", "Player Account");
    public string OfflineUsernameWatermark => T("输入离线玩家名...", "Enter offline player name...");
    public string AddOfflineAccount => T("添加离线账号", "Add Offline");
    public string MicrosoftLogin => T("微软 OAuth 登录", "Microsoft OAuth");
    public string DeleteAccount => T("删除", "Delete");
    public string InstanceCardTitle => T("当前选中实例", "Selected Instance");
    public string NoInstanceSelected => T("尚未选择实例，请前往实例管理扫描或下载版本", "No instance selected. Scan or download in Instances / Download.");
    public string LaunchButton => T("启动 Minecraft", "Launch Minecraft");
    public string CancelLaunch => T("取消启动", "Cancel");
    public string ExportShellScript => T("导出 .sh 脚本", "Export .sh");
    public string RosettaHint => T("Apple Silicon 将通过 Rosetta 2 (x64) 运行此旧版本原生库", "Apple Silicon will run legacy natives via Rosetta 2 (x64)");
    public string NativeArm64Hint => T("原生 ARM64 架构就绪", "Native ARM64 ready");
    public string LaunchStatusIdle => T("就绪，等待启动指令", "Ready to launch");

    public string InstancesTitle => T("实例管理", "Instance Management");
    public string InstancesSubtitle => T("切换 .minecraft 目录，扫描实例并查看依赖与原生库摘要", "Switch .minecraft directory, scan instances and inspect dependencies");
    public string MinecraftDirLabel => T(".minecraft 目录", ".minecraft Directory");
    public string BrowseDir => T("浏览...", "Browse...");
    public string ScanInstances => T("重新扫描", "Rescan");
    public string SetLaunchTarget => T("设为启动目标", "Set as Target");
    public string OpenInstanceDir => T("打开实例目录", "Open Folder");
    public string DependencySummaryTitle => T("依赖与原生库解析摘要", "Dependency & Native Library Summary");

    public string DownloadTitle => T("下载中心", "Download Center");
    public string DownloadSubtitle => T("获取 Minecraft 客户端与 macOS 推荐 JDK 运行时", "Download Minecraft clients and recommended macOS JDKs");
    public string MirrorLabel => T("下载源", "Mirror");
    public string MirrorOfficial => T("官方源 (Mojang)", "Official (Mojang)");
    public string MirrorBmclApi => T("BMCLAPI 镜像", "BMCLAPI Mirror");
    public string FetchManifest => T("刷新版本清单", "Fetch Versions");
    public string ShowReleases => T("正式版", "Releases");
    public string ShowSnapshots => T("快照版", "Snapshots");
    public string SearchVersionWatermark => T("筛选版本号...", "Filter version...");
    public string DownloadVersion => T("下载选定版本", "Download Selected");
    public string JdkSectionTitle => T("macOS JDK 运行时下载", "macOS JDK Runtime");
    public string FetchJdk => T("获取 JDK 列表", "Fetch JDKs");
    public string InstallJdk => T("下载并安装 JDK", "Download & Install");

    public string LogsTitle => T("实时游戏日志", "Live Game Logs");
    public string LogsSubtitle => T("查看客户端 stdout/stderr 输出、筛选关键字或强制结束进程", "Inspect stdout/stderr output, filter keywords, or terminate process");
    public string LogFilterWatermark => T("按关键字过滤日志...", "Filter logs by keyword...");
    public string CopyLogs => T("复制日志", "Copy All");
    public string ClearLogs => T("清空日志", "Clear");
    public string KillProcess => T("强制结束进程", "Force Kill");

    public string SettingsTitle => T("启动器设置", "Launcher Settings");
    public string SettingsSubtitle => T("配置默认目录、Java 运行时、内存分配、镜像与语言", "Configure directories, Java runtimes, memory, mirrors and language");
    public string DefaultMcDirLabel => T("默认 .minecraft 目录", "Default .minecraft Directory");
    public string JavaRuntimesTitle => T("Java 运行时", "Java Runtimes");
    public string ScanJava => T("一键扫描 Java", "Scan Java");
    public string AddJavaManual => T("手动添加 Java...", "Add Java...");
    public string MemorySettingsTitle => T("内存分配", "Memory Allocation");
    public string AutoMemoryLabel => T("自动分配内存", "Auto Memory");
    public string MaxMemoryLabel => T("最大内存 (MB)", "Max Memory (MB)");
    public string LanguageLabel => T("界面语言", "Interface Language");
    public string DownloadSourcePrefLabel => T("默认下载源偏好", "Preferred Download Mirror");
    public string MacPolicyTitle => T("macOS 启动策略（只读）", "macOS Launch Policy (Read-Only)");
    public string MacPolicyBody => T(
        "• 自动注入 -XstartOnFirstThread（macOS GLFW/LWJGL 主线程必需，自动去重）\n• 自动禁用不兼容组件：-Dpclmoon.framegen.disabled=true 与 -Dpclmoon.startup.mmcss.disabled=true\n• Classpath 使用 ':' 分隔符，优先解析 arm64 原生库并在缺失时自动回退 x64 Rosetta 2",
        "• Automatically injects -XstartOnFirstThread (required by GLFW/LWJGL on macOS, deduplicated)\n• Disables Windows-only hooks: -Dpclmoon.framegen.disabled=true and -Dpclmoon.startup.mmcss.disabled=true\n• Uses ':' classpath separator and resolves arm64 natives with automatic Rosetta 2 x64 fallback");
}
