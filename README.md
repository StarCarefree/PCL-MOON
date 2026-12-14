**简体中文** | [English](README-EN.md) | [繁體中文](README-ZH_TW.md)

<div align="center">

<img src="Plain Craft Launcher 2/Images/icon.ico" alt="PCL-MOON" width="80" height="80">

# PCL-MOON

*全新一代 Minecraft 启动器，让体验游戏更简单*

[![Stars](https://img.shields.io/github/stars/StarCarefree/PCL-MOON?style=for-the-badge&label=stars&labelColor=444444&color=eac54f)](https://github.com/StarCarefree/PCL-MOON)
[![Release](https://img.shields.io/github/v/release/StarCarefree/PCL-MOON?label=release&logo=github&style=for-the-badge)](https://github.com/StarCarefree/PCL-MOON/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/StarCarefree/PCL-MOON/build-test.yml?branch=dev&label=build&style=for-the-badge)](https://github.com/StarCarefree/PCL-MOON/actions/workflows/build-test.yml)

[![Issues](https://img.shields.io/github/issues/StarCarefree/PCL-MOON?style=for-the-badge&label=issues&labelColor=444444&color=1F883D&logo=github)](https://github.com/StarCarefree/PCL-MOON/issues)
[![Pull requests](https://img.shields.io/github/issues-pr/StarCarefree/PCL-MOON?style=for-the-badge&label=pull%20requests&labelColor=444444&color=1F883D&logo=github)](https://github.com/StarCarefree/PCL-MOON/pulls)

[下载](https://github.com/StarCarefree/PCL-MOON/releases/latest) |
[备用下载（夸克）](https://pan.quark.cn/s/7f34befef01f) |
[问题反馈](https://github.com/StarCarefree/PCL-MOON/issues) |
[贡献说明](CONTRIBUTING.md)

[PCL 上游](https://github.com/Meloong-Git/PCL) |
[PCL CE](https://github.com/PCL-Community/PCL-CE)

</div>

PCL-MOON 是运行在 Windows 上的 Minecraft 启动器，由星遥工坊（StarCarefree）基于 [PCL](https://github.com/Meloong-Git/PCL) 与 [PCL CE](https://github.com/PCL-Community/PCL-CE) 的开源代码继续开发，使用独立的程序名、界面品牌与更新源。

版本号不与 PCL 主线或 PCL CE 对应。使用中遇到问题请提交到 [本仓库 Issues](https://github.com/StarCarefree/PCL-MOON/issues)，不要发往上游或 PCL CE，也不要使用 PCL CE 的 `PCL2_CE_*.exe` 或其镜像站包更新本启动器。

## 核心特性

- **原生混合界面**：账号、启动、我的游戏、多人游戏、版本列表与设置均由 .NET 10 / WPF 原生承载；WebView2 仅用于补充「浏览」页面，不覆盖标题栏和侧边栏。
- **Rust 原生加速**：使用 Rust 编写 `pcl_native` 原生库加速关键热点，覆盖启动前文件校验、Mod 并行扫描、模糊搜索、背景模糊与 BsDiff 补丁，并结合持久化哈希缓存减少重复读取。
- **启动加速与调优**：
  - 内置实验性启动 Agent（`tools/startup-agent`，64 位 Java 17/21 兼容实例默认开启），优化类与资源查找并集成 Windows MMCSS `Games` 调度注册，可按需通过参数关闭；实际效果因整合包而异。
  - 针对 Java 21+ / G1 的保守年轻代调优，并提供可选的 **AppCDS** 应用类数据共享加速开关（默认关闭，存在 Java Agent 或不兼容条件时自动跳过）。
- **多源资源浏览**：支持 **整合包、数据包、地图、光影包、材质包、服务器插件、服务器** 七类资源浏览。来源可多选 **MCL 整合包、CurseForge、Modrinth、MC 百科** 与服务器目录 **MCLists**，下载进入原有文件列表并支持快捷依赖补全。
- **整合包目录与夸克一键转存下载**：支持配置 `index.json` 主源和最多 8 个备用源（首个可用即生效，不合并目录），独立 Rust 目录服务位于 `pcl-moon-cloud/`。整合包可选「夸克」通道：经用户同意授权后，仅将选中的单个 `.mrpack` / `.zip` 一键转存到网盘 `PCL-MOON` 目录，再由启动器原生下载安装。
- **服务端管理与客户端直连**：服务端隔离存放在启动器目录 `servers/<id>/`，与客户端实例、模组和账号互不干扰；支持安装 Vanilla、Paper、Purpur 或整合包服务端包，并管理控制台与 `server.properties`（不会自动开放防火墙或端口映射）。同时内嵌客户端联机 Agent（`tools/multiplayer-agent`），可在服务器详情中拉起游戏直连或通知主菜单实例直接进服。
- **星月启动动画与独立启动窗口**：独立悬浮星月加载闪屏与无边框非模态游戏启动窗口，实时展示两阶段启动进度（Fabric/Quilt 改为进程内清单扫描）。默认开启，可在「设置 → 个性化 → 基础选项」关闭，关闭后保留原有启动进度面板，不影响启动游戏。

更细的实现边界与验证范围见下方文档。文档中的测试记录不代表所有联网或整合包流程均已在你的机器上跑通。

## 下载

优先从 [本仓库 Releases](https://github.com/StarCarefree/PCL-MOON/releases/latest) 获取发布文件；GitHub 下载较慢时可使用 [夸克网盘备用下载](https://pan.quark.cn/s/7f34befef01f)。启动器检查更新时只请求 `https://api.github.com/repos/StarCarefree/PCL-MOON/releases`，并自动匹配当前架构的 `pcl-moon-win-*.exe`。

| 文件 | 用途 |
| --- | --- |
| `pcl-moon-win-x64.exe` | 64 位 Windows 单文件程序（推荐，也是内置更新下载的文件） |
| `pcl-moon-win-ARM64.exe` | ARM64 Windows 单文件程序 |
| `pcl-moon-win-x64-portable.zip` | 64 位便携包（内含 Fixed Version WebView2）。解压整个目录后运行 `Start-PCL-CY.cmd` |
| `pcl-moon-win-ARM64-portable.zip` | ARM64 便携包，用法相同 |

- 发布包不附带 .NET 10 Desktop Runtime。便携包缺少运行时时会先弹出确认框，点“是”才从微软官方地址下载安装；单文件 exe 会先列出缺少的组件，点击「同意并下载」后才安装。若仅缺少浏览页组件，可选择跳过并启动。
- Release 同时附带 `.sigstore.json` 签名文件用于校验二进制来源。
- x64 与 ARM64 不可混用。不要将便携包中的 exe 单独拷出使用：浏览页依赖同级 `WebView2Runtime` 目录。

## 支持平台

| 操作系统 | 支持情况 | 环境要求 |
| --- | --- | --- |
| Windows 10 1809 (17763) 或更高 | 完整支持 | [.NET 10 Desktop Runtime](https://get.dot.net/10) |
| Windows 8 到 Windows 10 1809 之前 | 可能能打开，不保证功能完整 | [.NET 10 Desktop Runtime](https://get.dot.net/10) |
| Windows 7 或更低 | 不支持 | — |
| macOS / Linux | 仅支持交叉编译，不能直接运行 WPF 客户端 | [.NET 10 SDK](https://get.dot.net/10) |

本仓库只维护最新发布版本，WPF 界面不作为 macOS 或 Linux 客户端提供。

## 自行构建

在 Windows 上安装 [.NET 10 SDK](https://get.dot.net/10)，于仓库根目录执行：

```powershell
.\scripts\Publish-SingleExe.ps1 -Architecture x64
```

或双击 `scripts/Publish-SingleExe.bat`（无需 ReadyToRun 时可用 `scripts/Publish-SingleExe-NoR2R.bat`）。本地单文件输出为 `artifacts/single-exe-win-x64/PCL-MOON.exe`，文件名不同于 Release 上的 `pcl-moon-win-x64.exe`。

构建便携包：

```powershell
.\scripts\Publish-Portable.ps1 -Architecture x64 -Configuration Release -FixedRuntimeDirectory <FixedVersion根目录>
```

`x64` 与 `arm64` 需分别构建。其他子模块：

- **Rust 原生加速库**：位于 `native/pcl-native/`，使用 Rust 工具链构建。
- **整合包目录服务**：位于 `pcl-moon-cloud/`，独立 Rust 服务，见 [pcl-moon-cloud/README.md](pcl-moon-cloud/README.md)。
- **内嵌 Java Agent**：启动加速 Agent 见 [tools/startup-agent/README.md](tools/startup-agent/README.md)，客户端联机 Agent 见 [tools/multiplayer-agent/README.md](tools/multiplayer-agent/README.md)。

## 文档

- **界面与浏览**：[原生界面与浏览页](docs/hybrid-ui.md) · [资源浏览](docs/resource-browse.md) · [分类筛选](docs/browse-categories.md) · [多源探索器](docs/explorers.md) · [MC 百科浏览](docs/mcmod-browse.md) · [整合包目录源](docs/catalog-sources.md)
- **性能与启动**：[补全文件本地检查优化](docs/file-completion-performance.md) · [保守 JVM 启动调优](docs/jvm-startup-tuning.md) · [实验性启动 Agent](tools/startup-agent/README.md) · [独立游戏启动窗口与动画](docs/game-launch-animation.md)
- **联机与服务端**：[服务端管理](docs/server-management.md) · [服务端核心来源](docs/server-core-sources.md) · [客户端联机 Agent](docs/multiplayer-agent.md)
- **分发与打包**：[便携包与单个 exe](docs/webview2-portable.md)

## 许可证

- `Plain Craft Launcher 2/` 目录使用上游 [《PCL 分发有限许可》](Plain%20Craft%20Launcher%202/LICENCE)。除该许可明确授予的权利外，权利仍归许可方。
- 其余目录使用 [Apache License 2.0](LICENSE)。
- 本项目与 Mojang / Microsoft 无关。

## 贡献者

[![](https://contrib.rocks/image?repo=StarCarefree/PCL-MOON)](https://github.com/StarCarefree/PCL-MOON/graphs/contributors)
