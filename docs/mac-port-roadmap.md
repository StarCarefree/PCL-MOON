# PCL-MOON macOS 移植路线图（阶段 1–3 完整交付与发布指南）

## 1. 阶段 1–2 基线回顾（`mac_dev` 分支）

- **阶段 1（`65efe685`）**：完成 `PCL.Core` 双目标框架改造（`net10.0-windows;net10.0`、`AppendTargetFrameworkToOutputPath=true`），落地 `Paths.ResolveDefaultPaths`（macOS 指向 `~/Library/Application Support/PCL-MOON` 与 `~/Library/Caches/PCL-MOON`）、跨平台 `Lang.Text` + `Asia/Shanghai` 时区、`EncryptHelper` `IPlatformSecretProtector` 抽象、`MachOHeaderParser`、`MacOsJavaScanner` / `UnixPathJavaScanner`、`McPlatformTarget` / `McRuleEvaluator` / `McNativeLibraryResolver`（含 Rosetta x64 回退）、`McLaunchCommandBuilder` 与 `MacOsJdkDownloadPlanner`。
- **阶段 2（`773daffd`）**：完成 `JavaService`/`JavaManager` 非 Windows 自动装配、`ProfileService` / `LifecycleFlow` 跨平台兼容、`McInstanceCatalog`、`McLauncherPreferences`、`McAccountStore`、`McVersionDownloadService`、`McJdkInstallService`、`McLaunchOrchestrator`，以及 `PCL.Mac`（Avalonia `11.3.23`, `net10.0`）星遥主题桌面外壳 MVP 与 `PCL.Mac.Test` 无头测试。

## 2. 阶段 3 完成状态（安全加固、正版登录闭环、WebUi 发现页与 macOS 发布流水线）

### 2.1 `PCL.Core` 阶段 3 新增/升级能力

| 模块 | 文件 | 关键能力 |
| --- | --- | --- |
| macOS Keychain 密钥保护 | [MacOsKeychainSecretProtector.cs](PCL.Core/Utils/Secret/MacOsKeychainSecretProtector.cs)、[EncryptHelper.cs](PCL.Core/Utils/Secret/EncryptHelper.cs) | 定义可注入测试的 `IMacKeychainBackend` 与真实 `SecurityFrameworkKeychainBackend`（`OperatingSystem.IsMacOS()` 运行期 P/Invoke `Security.framework`/`CoreFoundation.framework`，统一 `finally` 释放 `CFTypeRef`）；`MacOsKeychainSecretProtector` 在 Keychain 托管 32 字节主密钥（`com.pclmoon.launcher` / `master-key-v1`）并执行 AES-256-GCM 加解密；通过 `FallbackSecretProtector` 在 macOS 默认组合 Keychain + `PosixDerivedSecretProtector` 回退，暴露 `EncryptHelper.PlatformProtectorDescription`。 |
| 跨平台页面宿主评估 | [WebHostCapability.cs](PCL.Core/UI/WebHost/WebHostCapability.cs) | 保留旧版 `Evaluate(...)` 行为零回归，新增 `EvaluateCrossPlatform(...)` 在 macOS 报告 `AvaloniaWkWebView` / `AvaloniaFallback` 引擎状态。 |
| macOS 应用更新规划器 | [MacOsAppUpdatePlanner.cs](PCL.Core/App/Updates/MacOsAppUpdatePlanner.cs) | 实现 `MacOsSemVer` 语义版本比较、发布资产按 `Arm64`/`X64`/`Universal` 筛选 `.zip`/`.dmg`（排除 `.exe`/`.msi`/非受信 URL）、SHA-256 校验，以及生成原子替换 `.app`（含等待父进程退出、`xattr -dr com.apple.quarantine` 与回滚重启）升级脚本。 |
| 微软 OAuth Device Code 服务 | [McMicrosoftAuthService.cs](PCL.Core/Minecraft/CrossPlatform/McMicrosoftAuthService.cs) | 抽象 `IMicrosoftAuthBackend`（默认对接 `MicrosoftProvider`），提供 `SignInWithDeviceCodeAsync`（处理 `authorization_pending`/`slow_down`/`expired_token`/`access_denied`/取消，加密落盘 `McAccountStore`）与 `EnsureFreshAccountAsync`（临近过期自动通过 `RefreshToken` 静默刷新）。 |
| 跨平台 WebUi 桥接器 | [MacWebUiBridge.cs](PCL.Core/Minecraft/CrossPlatform/MacWebUiBridge.cs) | 纯 `net10.0` 实现 `app.js` 双向 JSON 协议（`status`、`bootstrap`、`launcher`、`platform` 回传 `requestId`、`mcmod`、`native`、`openExternal`），复用 `PlatformPackClient`、`McmodCatalog`、`PackCatalogClient`。 |

### 2.2 `PCL.Mac` 阶段 3 界面与宿主能力

- **审查微调修复**：[DownloadView.axaml](PCL.Mac/Views/DownloadView.axaml) 调整 JDK 下拉框布局使 `ARM64 (Apple Silicon)` 完整展示；[LocalLauncherBackend.cs](PCL.Mac/Services/LocalLauncherBackend.cs) 统一通过 `ProcessStartInfo.ArgumentList.Add(...)` 传参打开目录与 `http`/`https` 外链。
- **微软 Device Code 登录闭环**：[LaunchView.axaml](PCL.Mac/Views/LaunchView.axaml) 与 [LaunchPageViewModel.cs](PCL.Mac/ViewModels/LaunchPageViewModel.cs) 新增内嵌设备码面板（大号等宽 `DeviceUserCode`、一键复制、打开浏览器、实时状态与取消），游戏启动前自动调用 `EnsureAccountFreshAsync` 刷新临期令牌。
- **资源探索（Discover）与 `MacWkWebViewHost`**：新增第 6 项侧边栏 `NavPage.Discover`（[DiscoverPageViewModel.cs](PCL.Mac/ViewModels/DiscoverPageViewModel.cs)、[DiscoverView.axaml](PCL.Mac/Views/DiscoverView.axaml)）及 [MacWkWebViewHost.cs](PCL.Mac/Controls/MacWkWebViewHost.cs)（macOS 通过 `libobjc.dylib`/`WebKit.framework` 创建原生 `WKWebView` 并注入 `window.chrome.webview` shim 加载嵌入的 `WebUi/www`；非 macOS 自动降级原生 Avalonia 探索面板）。
- **密钥状态展示与原生库条件打包**：[SettingsPageViewModel.cs](PCL.Mac/ViewModels/SettingsPageViewModel.cs) 与 [SettingsView.axaml](PCL.Mac/Views/SettingsView.axaml) 展示 `EncryptHelper.PlatformProtectorDescription`；[PCL.Mac.csproj](PCL.Mac/PCL.Mac.csproj) 嵌入 `WebUi/www/*` 并在存在 `libpcl_native.dylib` 时自动打包。

### 2.3 测试工程覆盖汇总

| 测试工程 | 目标框架 | 覆盖范围 |
| --- | --- | --- |
| [PCL.Core.CrossPlatform.Test.csproj](PCL.Core.CrossPlatform.Test/PCL.Core.CrossPlatform.Test.csproj) | `net10.0` | `Paths`、`Lang`/`Asia/Shanghai`、`EncryptHelper`、`MacOsKeychainSecretProtector` & `FallbackSecretProtector`、`WebHostCapability`、`MacOsAppUpdatePlanner`、`MachOHeaderParser`、`MacOsJavaScanner`/`UnixPathJavaScanner`、`McRuleEvaluator` & `McNativeLibraryResolver`、`McLaunchCommandBuilder`、`MacOsJdkDownloadPlanner`、`McInstanceCatalog`、`McAccountStore`、`McMicrosoftAuthService`、`MacWebUiBridge`、`McVersionDownloadService`、`McJdkInstallService`、`McLaunchOrchestrator`、`JavaService`/`JavaManager`。 |
| [PCL.Mac.Test.csproj](PCL.Mac.Test/PCL.Mac.Test.csproj) | `net10.0` | `MainWindowViewModel` 6 页导航、`LaunchPage`（离线账号 + Rosetta 提示 + 微软设备码状态机 + 启动/取消/`.sh` 导出）、`InstancesPage`、`DiscoverPage`（搜索 + WebUi 桥接 + 原生跳转）、`DownloadPage`、`LogsPage`、`SettingsPage`（语言切换 + 密钥状态），以及 `Avalonia.Headless` `MainWindow` 无头渲染验证。 |

## 3. macOS 原生库编译、打包、签名公证与 CI 发布指南

### 3.1 脚本与配置文件清单

- [build-pcl-native.sh](scripts/mac/build-pcl-native.sh)：编译 `native/pcl-native` Rust 动态库（支持 `--arch arm64|x64|universal`，`universal` 使用 `lipo -create` 合成 `native/pcl-native/target/universal-apple-darwin/release/libpcl_native.dylib`）。
- [generate-icns.sh](scripts/mac/generate-icns.sh)：使用 `sips` + `iconutil` 将 `Plain Craft Launcher 2/Images/icon.png` 转换为多分辨率 `PCL-MOON.icns`。
- [Info.plist.template](scripts/mac/Info.plist.template)：`.app` Bundle 元数据模板（`CFBundleIdentifier=com.pclmoon.launcher`、`CFBundleExecutable=PCL.Mac`、`LSMinimumSystemVersion=12.0`）。
- [entitlements.plist](scripts/mac/entitlements.plist)：Hardened Runtime 权限清单（`allow-jit`、`allow-unsigned-executable-memory`、`disable-library-validation`、`network.client`）。
- [publish-macos.sh](scripts/mac/publish-macos.sh)：执行 `dotnet publish PCL.Mac/PCL.Mac.csproj -c Release -r <rid> --self-contained true`，组装 `PCL-MOON.app/Contents/{MacOS,Resources,Frameworks}`、合入 `libpcl_native.dylib` 与 `.icns`、按需执行 `codesign` / `xcrun notarytool` / `stapler`、生成 `.app.tar.gz` 与 `.dmg` 及 `.sha256` 校验文件。
- [build-macos.yml](.github/workflows/build-macos.yml)：GitHub Actions `macos-15` 自动化构建、双测试套件回归、`osx-arm64` & `osx-x64` 打包与（配置证书 Secrets 后）自动签名公证工作流。

### 3.2 macOS 本机一键打包命令示例

```bash
# 1. 编译通用架构 Rust 原生加速库（Apple Silicon + Intel）
bash scripts/mac/build-pcl-native.sh --arch universal

# 2. 打包 osx-arm64 与 osx-x64（生成 .app.tar.gz 与 .dmg）
bash scripts/mac/publish-macos.sh --rid osx-arm64 --version 2.18.0 --dmg
bash scripts/mac/publish-macos.sh --rid osx-x64 --version 2.18.0 --dmg

# 3. 带开发者证书签名与 Apple 公证（需提前配置环境变量或 keychain profile）
bash scripts/mac/publish-macos.sh \
  --rid osx-arm64 \
  --version 2.18.0 \
  --sign-identity "Developer ID Application: <Team>" \
  --notarize \
  --dmg
```

### 3.3 实机联调与冒烟验收命令

```bash
dotnet build PCL.Core/PCL.Core.csproj -f net10.0 -c Release -p:UseSharedCompilation=false
dotnet build PCL.Core/PCL.Core.csproj -f net10.0-windows -c Release -p:UseSharedCompilation=false
dotnet build PCL.Mac/PCL.Mac.csproj -c Release -p:UseSharedCompilation=false
dotnet test PCL.Core.CrossPlatform.Test/PCL.Core.CrossPlatform.Test.csproj -c Release -p:UseSharedCompilation=false
dotnet test PCL.Mac.Test/PCL.Mac.Test.csproj -c Release -p:UseSharedCompilation=false
dotnet run --project PCL.Mac/PCL.Mac.csproj -c Release --no-build -- --smoke-screenshot <output_dir>
```

（若分发自建未公证包给其他 Mac 用户测试，首次运行前需执行 `xattr -dr com.apple.quarantine PCL-MOON.app`；生产发布请在 CI Secrets 配置 `MACOS_CERT_P12`、`MACOS_CERT_PASSWORD`、`MACOS_SIGN_IDENTITY`、`APPLE_ID`、`APPLE_TEAM_ID` 与 `APPLE_APP_SPECIFIC_PASSWORD`。）
