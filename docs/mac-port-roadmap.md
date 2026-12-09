# PCL-MOON macOS 移植路线图（阶段 1 交接与阶段 2 接入指南）

## 1. 阶段 1 完成状态（`mac_dev` 分支）

阶段 1 目标已达成：在不破坏现有 `net10.0-windows` WPF 构建与行为的前提下，将 `PCL.Core` 改造为 `net10.0-windows;net10.0` 双目标核心库，并落地纯 `net10.0` 的 macOS Java 生态解析/扫描、Minecraft 跨平台规则与原生库解析、启动命令构建、macOS JDK 下载规划及纯跨平台单元测试工程。

### 1.1 `PCL.Core` 跨平台基础层改造

| 模块 | 文件 | 关键能力 |
| --- | --- | --- |
| 多目标工程配置 | [PCL.Core.csproj](PCL.Core/PCL.Core.csproj)、[AssemblyInfo.cs](PCL.Core/AssemblyInfo.cs) | `<TargetFrameworks>net10.0-windows;net10.0</TargetFrameworks>`，开启 `AppendTargetFrameworkToOutputPath=true` 隔离双目标输出；仅 `net10.0-windows` 启用 `UseWPF`、`WINDOWS` 预编译常量与 WPF/DPAPI/WMI 包；`net10.0` 排除 `UI/**`（保留 `UI/WebHost/**`）及 Win32/WinRT 专属文件，并将 `App/Localization/Languages/*.xaml` 嵌入程序集；对 `PCL.Core.CrossPlatform.Test` 开放 `InternalsVisibleTo`。 |
| 跨平台路径策略 | [Paths.cs](PCL.Core/App/Paths.cs) | 提取 `ResolveDefaultPaths`：macOS 下 `Data` / `SharedData` 指向 `~/Library/Application Support/PCL-MOON`（Debug 为 `PCL-MOON_Debug`），`SharedLocalData` 指向 `~/Library/Caches/PCL-MOON`，严禁写入 `.app` 可执行目录；Linux 遵循 `XDG_DATA_HOME` / `XDG_CACHE_HOME`；Windows 保持原布局。 |
| 元数据与资源流 | [Basics.cs](PCL.Core/App/Basics.cs) | `Metadata` 读取 `PCL.metadata.json` 时从入口程序集回退到 `typeof(Basics).Assembly` 及安全默认值；`GetResourceStream` 在非 Windows 下回退清单资源流。 |
| 跨平台本地化 | [Lang.cs](PCL.Core/App/Localization/Lang.cs)、[LocalizationService.cs](PCL.Core/App/Localization/LocalizationService.cs) | `_UnrestrictedTimeZones` 新增 `"Asia/Shanghai"`；`net10.0` 通过 `XDocument` 解析嵌入的 `Languages/*.xaml` 实现 `Lang.Text` 与 `LocalizationService.Apply` 运行时语言切换，不依赖 WPF `Application.Current`。 |
| 跨平台密钥保护 | [EncryptHelper.cs](PCL.Core/Utils/Secret/EncryptHelper.cs)、[Identify.cs](PCL.Core/Utils/Secret/Identify.cs) | 抽象 `IPlatformSecretProtector`；`net10.0` 默认使用 `PosixDerivedSecretProtector`（HKDF + AES-GCM，Key 容器版本 `3`，`UserKey.bin` 落盘设 `0600` 权限）；`Identify` 在 macOS/Linux 通过 `ioreg` / `machine-id` 回退生成硬件指纹；阶段 3 可直接替换为 macOS Keychain 实现。 |
| OS / Native 互操作 | [PclNativeInterop.cs](PCL.Core/Utils/Native/PclNativeInterop.cs)、[HardwareInfo.cs](PCL.Core/Utils/OS/HardwareInfo.cs)、[ProcessInterop.cs](PCL.Core/Utils/OS/ProcessInterop.cs) 等 | 支持加载 `pcl_native.dll` / `libpcl_native.dylib` / `libpcl_native.so` 并在缺失时优雅回退纯 C#；补充 macOS/Linux 物理内存查询（`sysctl` / `/proc/meminfo`）与 POSIX 进程管理。 |
| 宿主生命周期回调 | [LifecycleFlow.cs](PCL.Core/App/IoC/LifecycleFlow.cs)、[RpcService.cs](PCL.Core/App/Essentials/RpcService.cs) | `#if !WINDOWS` 下暴露 `Lifecycle.ApplicationRunner`、`Lifecycle.OnWindowShowRequested` 与 `RpcService.OnActivateRequested`，解耦 WPF `Application`。 |

### 1.2 macOS Java 生态与 Minecraft 跨平台启动引擎

| 模块 | 文件 | 关键能力 |
| --- | --- | --- |
| Mach-O 架构解析器 | [MachOHeaderParser.cs](PCL.Core/Minecraft/Java/Parser/MachOHeaderParser.cs) | 实现 `IJavaParser`，解析 32/64 位 Mach-O（`0xFEEDFACE` / `0xCEFAEDFE` / `0xFEEDFACF` / `0xCFFAEDFE`）及 Universal Fat Binary（`0xCAFEBABE` / `0xBEBAFECA` / `0xCAFEBABF` / `0xBFBAFECA`，限制 `nfat_arch <= 32` 避免与 Java `.class` 魔数混淆），识别 `Arm64` / `X86_64` / `X86` 并支持 `RequiresRosettaOnAppleSilicon` 判断与 `release` 元数据读取。 |
| macOS / Unix Java 扫描器 | [MacOsJavaScanner.cs](PCL.Core/Minecraft/Java/Scanner/MacOsJavaScanner.cs)、[UnixPathJavaScanner.cs](PCL.Core/Minecraft/Java/Scanner/UnixPathJavaScanner.cs) | 实现 `IJavaScanner`，覆盖 `/Library/Java/JavaVirtualMachines`、`~/Library/Java/JavaVirtualMachines`、Homebrew（`/opt/homebrew/opt/openjdk*` 与 `/usr/local/opt/openjdk*`）、SDKMAN、asdf、mise 与 `$PATH`；非目标平台默认安全返回空列表，并支持注入自定义根目录用于跨平台单测。 |
| 目标平台与规则引擎 | [McPlatformTarget.cs](PCL.Core/Minecraft/CrossPlatform/McPlatformTarget.cs)、[McRuleEvaluator.cs](PCL.Core/Minecraft/CrossPlatform/McRuleEvaluator.cs) | 支持 `windows` / `osx`（兼容 `macos` / `darwin`）/ `linux`、`x64` / `arm64` / `x86` 与 `os.version` 正则、`features` 规则计算。 |
| 原生库与 Rosetta 解析 | [McNativeLibraryResolver.cs](PCL.Core/Minecraft/CrossPlatform/McNativeLibraryResolver.cs) | 统一解析旧版 `natives` + `downloads.classifiers`（含 `${arch}`）与现代 LWJGL 3.3+ 独立 `natives-macos` / `natives-macos-arm64`；Apple Silicon 下若无原生 arm64 natives 则自动回退 `AsRosettaX64()` 并标记 `RequiresRosetta`；拦截 `../` 路径穿越。 |
| 启动命令与脚本构建 | [McLaunchCommandBuilder.cs](PCL.Core/Minecraft/CrossPlatform/McLaunchCommandBuilder.cs) | 生成 `ProcessStartInfo.ArgumentList` 友好命令及可导出 `.sh` 脚本；macOS 下自动去重注入 `-XstartOnFirstThread`、使用 `:` 作为 classpath 分隔符、默认目录 `~/Library/Application Support/minecraft`、映射 `javaw` -> `java` 并附加 `-Dpclmoon.framegen.disabled=true` 与 `-Dpclmoon.startup.mmcss.disabled=true`。 |
| macOS JDK 下载规划 | [MacOsJdkDownloadPlanner.cs](PCL.Core/Minecraft/CrossPlatform/MacOsJdkDownloadPlanner.cs) | 生成 Azul Zulu 与 Eclipse Adoptium 的 macOS `aarch64`/`x64` API URL，优先筛选 `.tar.gz`/`.zip` 归档并过滤 `.dmg`/`.pkg` 与非受信域名，提供解压后 `Contents/Home/bin/java` 与 `bin/java` 自动定位。 |

### 1.3 跨平台单元测试工程

- 测试工程：[PCL.Core.CrossPlatform.Test.csproj](PCL.Core.CrossPlatform.Test/PCL.Core.CrossPlatform.Test.csproj)（`<TargetFramework>net10.0</TargetFramework>`，无 WPF / `EnableWindowsTargeting` 依赖，已登记到 [Plain Craft Launcher 2.slnx](Plain%20Craft%20Launcher%202.slnx)）。
- 夹具覆盖：`MachOFixtures`、`MacOsJdkTreeFixture`、`VersionJsonFixtures`（Mojang 1.8.9、Forge 1.12.2、Fabric 1.20.1、Mojang 1.21.4）。
- 运行命令：`dotnet test PCL.Core.CrossPlatform.Test/PCL.Core.CrossPlatform.Test.csproj -c Release -p:UseSharedCompilation=false`

## 2. 阶段 2（Avalonia 外壳 MVP）接入指南

1. **新建宿主工程**：创建 `PCL.Desktop.Avalonia`（`<TargetFramework>net10.0</TargetFramework>`，可引入 `Avalonia.Desktop` 等跨平台 UI 包），直接引用 `PCL.Core`（仅消费 `net10.0` 目标，避免任何 WPF 引用）。
2. **生命周期对接**：
   - 在 `Program.Main` 初始化 Avalonia `AppBuilder` 之前，绑定 [LifecycleFlow.cs](PCL.Core/App/IoC/LifecycleFlow.cs) 中的静态回调：
     - `Lifecycle.ApplicationRunner = () => appBuilder.StartWithClassicDesktopLifetime(args);`
     - `Lifecycle.OnWindowShowRequested = () => Dispatcher.UIThread.Post(() => mainWindow.Show());`
     - `RpcService.OnActivateRequested = () => Dispatcher.UIThread.Post(() => mainWindow.Activate());`
   - 在 Avalonia 主窗口创建完成后调用 `Lifecycle.OnWindowCreated()`，使后台 `LifecycleState.Running` 服务正常启动。
3. **本地化与字体**：直接调用 `LocalizationService.Apply(...)` 与 `Lang.Text(...)`；UI 侧通过订阅 `LocalizationService.LanguageChanged` 刷新绑定文本（无需 WPF `DynamicResource`）。
4. **Java 发现与下载**：在 macOS 宿主下向 `JavaManager` 注入 `MachOHeaderParser` 与 `MacOsJavaScanner`（可搭配 `UnixPathJavaScanner`）；缺省 JDK 下载调用 `MacOsJdkDownloadPlanner` 构建 Zulu/Adoptium 请求并使用 `FindExtractedJdkLayout` 定位 `Contents/Home/bin/java`。
5. **Minecraft 启动链路**：
   - 解析实例 `version.json` 时，使用 `McPlatformTarget.Current()` 传入 `McNativeLibraryResolver.Resolve(...)` 获取依赖库、原生库及 `RequiresRosetta` 状态（若为 `true` 且系统缺少 Rosetta 2，可在 UI 层提前提示安装）。
   - 调用 `McLaunchCommandBuilder.BuildFromVersionJson(...)` 获取 `McLaunchCommand`，直接通过 `CreateProcessStartInfo()` 拉起游戏进程或通过 `ToShellScript()` 导出调试启动脚本。

## 3. 阶段 3 后续待办

- **macOS Keychain 集成**：实现 `IPlatformSecretProtector` 的 Security.framework / Keychain 包装并在启动早期赋值给 `EncryptHelper.PlatformProtector`。
- **原生加速库跨平台构建**：在 `native/pcl-native` 补充 `aarch64-apple-darwin` / `x86_64-apple-darwin` 产物（`libpcl_native.dylib`）打包验证。
- **实机验证**：在真实 Apple Silicon（arm64）与 Intel（x64）macOS 上验证 `.app` Bundle 签名、Gatekeeper 隔离属性清理（`xattr -dr com.apple.quarantine`）、`javaw` 无窗口进程管理及 Minecraft 1.8.9–1.21.4 实机启动。
