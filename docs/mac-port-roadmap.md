# PCL-MOON macOS 移植路线图（阶段 1–2 交接与阶段 3 计划）

## 1. 阶段 1 完成状态（`mac_dev` 分支，已提交 `65efe685`）

阶段 1 目标已达成：在不破坏现有 `net10.0-windows` WPF 构建与行为的前提下，将 `PCL.Core` 改造为 `net10.0-windows;net10.0` 双目标核心库，并落地纯 `net10.0` 的 macOS Java 生态解析/扫描、Minecraft 跨平台规则与原生库解析、启动命令构建、macOS JDK 下载规划及纯跨平台单元测试工程。

### 1.1 `PCL.Core` 跨平台基础层改造

| 模块 | 文件 | 关键能力 |
| --- | --- | --- |
| 多目标工程配置 | [PCL.Core.csproj](PCL.Core/PCL.Core.csproj)、[AssemblyInfo.cs](PCL.Core/AssemblyInfo.cs) | `<TargetFrameworks>net10.0-windows;net10.0</TargetFrameworks>`，开启 `AppendTargetFrameworkToOutputPath=true` 隔离双目标输出；仅 `net10.0-windows` 启用 `UseWPF`、`WINDOWS` 预编译常量与 WPF/DPAPI/WMI 包；`net10.0` 排除 `UI/**`（保留 `UI/WebHost/**`）及 Win32/WinRT 专属文件，并将 `App/Localization/Languages/*.xaml` 嵌入程序集；对 `PCL.Core.CrossPlatform.Test` 开放 `InternalsVisibleTo`。 |
| 跨平台路径策略 | [Paths.cs](PCL.Core/App/Paths.cs) | 提取 `ResolveDefaultPaths`：macOS 下 `Data` / `SharedData` 指向 `~/Library/Application Support/PCL-MOON`（Debug 为 `PCL-MOON_Debug`），`SharedLocalData` 指向 `~/Library/Caches/PCL-MOON`，严禁写入 `.app` 可执行目录；Linux 遵循 `XDG_DATA_HOME` / `XDG_CACHE_HOME`；Windows 保持原布局。 |
| 元数据与资源流 | [Basics.cs](PCL.Core/App/Basics.cs) | `Metadata` 读取 `PCL.metadata.json` 时从入口程序集回退到 `typeof(Basics).Assembly` 及安全默认值；`GetResourceStream` 在非 Windows 下回退清单资源流。 |
| 跨平台本地化 | [Lang.cs](PCL.Core/App/Localization/Lang.cs)、[LocalizationService.cs](PCL.Core/App/Localization/LocalizationService.cs) | `_UnrestrictedTimeZones` 新增 `"Asia/Shanghai"`；`net10.0` 通过 `XDocument` 解析嵌入的 `Languages/*.xaml` 实现 `Lang.Text` 与 `LocalizationService.Apply` 运行时语言切换，不依赖 WPF `Application.Current`。 |
| 跨平台密钥保护 | [EncryptHelper.cs](PCL.Core/Utils/Secret/EncryptHelper.cs)、[Identify.cs](PCL.Core/Utils/Secret/Identify.cs) | 抽象 `IPlatformSecretProtector`；`net10.0` 默认使用 `PosixDerivedSecretProtector`（HKDF + AES-GCM，Key 容器版本 `3`，`UserKey.bin` 落盘设 `0600` 权限）；`Identify` 在 macOS/Linux 通过 `ioreg` / `machine-id` 回退生成硬件指纹。 |
| OS / Native 互操作 | [PclNativeInterop.cs](PCL.Core/Utils/Native/PclNativeInterop.cs)、[HardwareInfo.cs](PCL.Core/Utils/OS/HardwareInfo.cs)、[ProcessInterop.cs](PCL.Core/Utils/OS/ProcessInterop.cs) | 支持加载 `pcl_native.dll` / `libpcl_native.dylib` / `libpcl_native.so` 并在缺失时优雅回退纯 C#；补充 macOS/Linux 物理内存查询（`sysctl` / `/proc/meminfo`）与 POSIX 进程管理。 |
| 宿主生命周期回调 | [LifecycleFlow.cs](PCL.Core/App/IoC/LifecycleFlow.cs)、[RpcService.cs](PCL.Core/App/Essentials/RpcService.cs) | `#if !WINDOWS` 下暴露 `Lifecycle.ApplicationRunner`、`Lifecycle.OnWindowShowRequested` 与 `RpcService.OnActivateRequested`，解耦 WPF `Application`。 |

### 1.2 macOS Java 生态与 Minecraft 跨平台基础引擎

| 模块 | 文件 | 关键能力 |
| --- | --- | --- |
| Mach-O 架构解析器 | [MachOHeaderParser.cs](PCL.Core/Minecraft/Java/Parser/MachOHeaderParser.cs) | 实现 `IJavaParser`，解析 32/64 位 Mach-O 与 Universal Fat Binary（限制 `nfat_arch <= 32` 避免与 Java `.class` 魔数混淆），识别 `Arm64` / `X86_64` / `X86` 并支持 `RequiresRosettaOnAppleSilicon` 判断与 `release` 元数据读取。 |
| macOS / Unix Java 扫描器 | [MacOsJavaScanner.cs](PCL.Core/Minecraft/Java/Scanner/MacOsJavaScanner.cs)、[UnixPathJavaScanner.cs](PCL.Core/Minecraft/Java/Scanner/UnixPathJavaScanner.cs) | 实现 `IJavaScanner`，覆盖 `/Library/Java/JavaVirtualMachines`、`~/Library/Java/JavaVirtualMachines`、Homebrew、SDKMAN、asdf、mise 与 `$PATH`；非目标平台默认安全返回空列表并支持注入自定义根目录用于单测。 |
| 目标平台与规则引擎 | [McPlatformTarget.cs](PCL.Core/Minecraft/CrossPlatform/McPlatformTarget.cs)、[McRuleEvaluator.cs](PCL.Core/Minecraft/CrossPlatform/McRuleEvaluator.cs) | 支持 `windows` / `osx`（兼容 `macos` / `darwin`）/ `linux`、`x64` / `arm64` / `x86` 与 `os.version` 正则、`features` 规则计算。 |
| 原生库与 Rosetta 解析 | [McNativeLibraryResolver.cs](PCL.Core/Minecraft/CrossPlatform/McNativeLibraryResolver.cs) | 统一解析旧版 `natives` + `downloads.classifiers`（含 `${arch}`）与现代 LWJGL 3.3+ 独立 `natives-macos` / `natives-macos-arm64`（均透传 `extract.exclude`）；Apple Silicon 下若无原生 arm64 natives 则自动回退 `AsRosettaX64()` 并标记 `RequiresRosetta`；拦截 `../` 路径穿越。 |
| 启动命令与脚本构建 | [McLaunchCommandBuilder.cs](PCL.Core/Minecraft/CrossPlatform/McLaunchCommandBuilder.cs) | 生成 `ProcessStartInfo.ArgumentList` 友好命令及可导出 `.sh` 脚本；macOS 下自动去重注入 `-XstartOnFirstThread`、使用 `:` 作为 classpath 分隔符、默认目录 `~/Library/Application Support/minecraft`、映射 `javaw` -> `java` 并附加 `-Dpclmoon.framegen.disabled=true` 与 `-Dpclmoon.startup.mmcss.disabled=true`。 |
| macOS JDK 下载规划 | [MacOsJdkDownloadPlanner.cs](PCL.Core/Minecraft/CrossPlatform/MacOsJdkDownloadPlanner.cs) | 生成 Azul Zulu 与 Eclipse Adoptium 的 macOS `aarch64`/`x64` API URL，优先筛选 `.tar.gz`/`.zip` 归档并过滤 `.dmg`/`.pkg` 与非受信域名，提供解压后 `Contents/Home/bin/java` 与 `bin/java` 自动定位。 |

## 2. 阶段 2 完成状态（后端完整闭环 + `PCL.Mac` Avalonia 外壳 MVP）

### 2.1 `PCL.Core` 阶段 2 服务与兼容改造

| 模块 | 文件 | 关键能力 |
| --- | --- | --- |
| 平台 Java 管理适配 | [JavaService.cs](PCL.Core/Minecraft/Java/JavaService.cs)、[JavaManager.cs](PCL.Core/Minecraft/Java/JavaManager.cs) | `!OperatingSystem.IsWindows()` 下自动装配 `MachOHeaderParser` 与 `[MacOsJavaScanner, UnixPathJavaScanner]`；修正非 Windows 下 `bin/java` 路径判定与可用性检查，保持 Windows 行为完全不变。 |
| 账号与线程宿主兼容 | [ProfileService.cs](PCL.Core/Minecraft/Profile/ProfileService.cs)、[LifecycleFlow.cs](PCL.Core/App/IoC/LifecycleFlow.cs) | 修复 `ProfileType.Microsoft` 透传 `ClientId`；`OnInitialize()` 仅在线程尚未命名时设置 `"STA"`，兼容 Avalonia 与测试宿主线程。 |
| 实例目录与配置持久化 | [McInstanceCatalog.cs](PCL.Core/Minecraft/CrossPlatform/McInstanceCatalog.cs)、[McLauncherPreferences.cs](PCL.Core/Minecraft/CrossPlatform/McLauncherPreferences.cs) | 扫描 `.minecraft/versions/*/*.json` 并递归合并 `inheritsFrom`（含循环检测），识别 Vanilla/Fabric/Forge/NeoForge/Quilt、所需 Java 主版本与原生库/Rosetta 摘要；配置持久化至 `Paths.Data/mac-launcher-settings.json`。 |
| 跨平台账号存储 | [McAccountStore.cs](PCL.Core/Minecraft/CrossPlatform/McAccountStore.cs) | 支持离线账号 CRUD 与微软 OAuth 令牌模型，持久化至 `Paths.Data/mac-accounts.json`，敏感令牌经 `EncryptHelper.SecretEncrypt/SecretDecrypt` 加密落盘。 |
| 版本与资源下载服务 | [McVersionDownloadService.cs](PCL.Core/Minecraft/CrossPlatform/McVersionDownloadService.cs) | 支持 `Official` / `BmclApi` 双镜像切换与 URL 重写，完成 `version_manifest_v2.json`、版本 JSON、client JAR、libraries、natives、assetIndex 与 assets 并发下载（SHA-1 校验、已校验文件跳过），解压 natives 时遵循 `extract.exclude` 并拦截 ZipSlip。 |
| macOS JDK 安装服务 | [McJdkInstallService.cs](PCL.Core/Minecraft/CrossPlatform/McJdkInstallService.cs) | 对接 `MacOsJdkDownloadPlanner`，支持 API 拉取、流式下载、SHA-256 校验、`ExtractZipSafely` 与 `ExtractTarGzSafely`（`System.Formats.Tar` + `GZipStream`，拦截 ZipSlip/TarSlip 与逃逸符号链接并在 POSIX 保留可执行权限）及 `Contents/Home/bin/java` 定位。 |
| 端到端启动编排 | [McLaunchOrchestrator.cs](PCL.Core/Minecraft/CrossPlatform/McLaunchOrchestrator.cs) | 串联实例合并、Java 架构/版本择优（支持 Rosetta x64 匹配）、缺失文件检测、natives 解压、命令构建、进程拉起与 `stdout`/`stderr` 实时日志流、强制结束进程与 `.sh` 脚本导出。 |

### 2.2 `PCL.Mac` Avalonia 11 外壳 MVP

- **工程与入口**：[PCL.Mac.csproj](PCL.Mac/PCL.Mac.csproj)（`net10.0`、Avalonia `11.3.23`、`CommunityToolkit.Mvvm` `8.4.2`，嵌入 `PCL.metadata.json`）；[Program.cs](PCL.Mac/Program.cs) 与 [App.axaml.cs](PCL.Mac/App.axaml.cs) 绑定 `Lifecycle.ApplicationRunner`、`Lifecycle.OnWindowShowRequested` 与 `RpcService.OnActivateRequested`。
- **星遥视觉体系**：[StarlightTheme.axaml](PCL.Mac/Themes/StarlightTheme.axaml) 采用深炭黑底色（`#111315`/`#0A0B0D`/`#1B1D21`/`#2A2D32`）+ 琥珀金主色（`#FFB942`），配合 macOS/Windows 中文字体回退及运行时中/英切换（[Loc.cs](PCL.Mac/Localization/Loc.cs)）。
- **五大核心页面（MVVM + `LocalLauncherBackend` 真实对接）**：
  - 启动页（[LaunchView.axaml](PCL.Mac/Views/LaunchView.axaml)、[LaunchPageViewModel.cs](PCL.Mac/ViewModels/LaunchPageViewModel.cs)）：账号切换/离线 CRUD/微软 OAuth 登录入口、实例详情与 Apple Silicon Rosetta 提示、启动进度/取消/`.sh` 导出。
  - 实例管理页（[InstancesView.axaml](PCL.Mac/Views/InstancesView.axaml)、[InstancesPageViewModel.cs](PCL.Mac/ViewModels/InstancesPageViewModel.cs)）：`.minecraft` 目录切换扫描、依赖/原生库摘要、设为启动目标与打开目录。
  - 下载中心（[DownloadView.axaml](PCL.Mac/Views/DownloadView.axaml)、[DownloadPageViewModel.cs](PCL.Mac/ViewModels/DownloadPageViewModel.cs)）：Minecraft 清单（Official/BMCLAPI 切换、正式版/快照筛选与下载）+ macOS ARM64/x64 Zulu/Adoptium JDK 拉取安装。
  - 游戏日志页（[LogsView.axaml](PCL.Mac/Views/LogsView.axaml)、[LogsPageViewModel.cs](PCL.Mac/ViewModels/LogsPageViewModel.cs)）：实时 `stdout`/`stderr` 分级着色、关键词过滤、复制/清空日志与强制结束进程。
  - 设置页（[SettingsView.axaml](PCL.Mac/Views/SettingsView.axaml)、[SettingsPageViewModel.cs](PCL.Mac/ViewModels/SettingsPageViewModel.cs)）：默认 `.minecraft`、Java 运行时扫描/手动添加、内存分配、镜像与语言切换、macOS 启动策略说明。

### 2.3 构建、测试与冒烟截图运行方式

All-in-one 校验命令（工作目录 `d:/data/星遥启动器-mac`）：

```bash
dotnet build PCL.Core/PCL.Core.csproj -f net10.0 -c Release -p:UseSharedCompilation=false
dotnet build PCL.Core/PCL.Core.csproj -f net10.0-windows -c Release -p:UseSharedCompilation=false
dotnet build PCL.Mac/PCL.Mac.csproj -c Release -p:UseSharedCompilation=false
dotnet test PCL.Core.CrossPlatform.Test/PCL.Core.CrossPlatform.Test.csproj -c Release -p:UseSharedCompilation=false
dotnet test PCL.Mac.Test/PCL.Mac.Test.csproj -c Release -p:UseSharedCompilation=false
```

无交互冒烟截图（自动渲染 `launch.png`、`instances.png`、`download.png`、`logs.png`、`settings.png` 共 5 页后退出码 0）：

```bash
dotnet run --project PCL.Mac/PCL.Mac.csproj -c Release --no-build -- --smoke-screenshot <output_dir>
```

测试工程均已追加登记至 [Plain Craft Launcher 2.slnx](Plain%20Craft%20Launcher%202.slnx)：
- [PCL.Core.CrossPlatform.Test.csproj](PCL.Core.CrossPlatform.Test/PCL.Core.CrossPlatform.Test.csproj)：纯 `net10.0` MSTest 4.3.0，覆盖阶段 1 与阶段 2 全部核心引擎与服务（含 Mock `HttpMessageHandler` 与 ZipSlip/TarSlip 防护测试）。
- [PCL.Mac.Test.csproj](PCL.Mac.Test/PCL.Mac.Test.csproj)：`net10.0` + `Avalonia.Headless` `11.3.23`，覆盖 `MainWindowViewModel` / 五大页面 ViewModel 交互与无头窗口渲染/导航/中英切换。

## 3. 阶段 3 后续计划（macOS 实机打包、安全加固与深度兼容）

- **macOS `.app` Bundle 打包与公证**：补充 `osx-arm64` / `osx-x64`（及 `lipo` Universal2 合并）发布脚本、`Info.plist` / `.icns` 图标、`codesign` 签名与 `notarytool` 公证流程；处理下载 JDK/游戏二进制的 `com.apple.quarantine` 隔离属性。
- **macOS Keychain 集成**：实现 `IPlatformSecretProtector` 的 Security.framework / Keychain 包装并在启动早期注入 `EncryptHelper.PlatformProtector`，替换默认派生的 `PosixDerivedSecretProtector`。
- **原生加速库跨平台构建**：在 `native/pcl-native` 补充 `aarch64-apple-darwin` / `x86_64-apple-darwin` 产物（`libpcl_native.dylib`）并打包进 `.app/Contents/MacOS`。
- **实机游戏启动与微软 OAuth 端到端验证**：在真实 Apple Silicon（arm64）与 Intel（x64）macOS 设备上验证 Minecraft 1.8.9–1.21.4（Mojang/Fabric/Forge/NeoForge）、Rosetta 2 回退、LWJGL 窗口焦点/Retina 缩放及完整微软登录链路。
