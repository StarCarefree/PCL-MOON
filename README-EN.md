[简体中文](README.md) | **English** | [繁體中文](README-ZH_TW.md)

<div align="center">

<img src="Plain Craft Launcher 2/Images/icon.ico" alt="PCL-MOON" width="80" height="80">

# PCL-MOON

*A next-generation Minecraft launcher designed to make playing simpler*

[![Stars](https://img.shields.io/github/stars/StarCarefree/PCL-MOON?style=for-the-badge&label=stars&labelColor=444444&color=eac54f)](https://github.com/StarCarefree/PCL-MOON)
[![Release](https://img.shields.io/github/v/release/StarCarefree/PCL-MOON?label=release&logo=github&style=for-the-badge)](https://github.com/StarCarefree/PCL-MOON/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/StarCarefree/PCL-MOON/build-test.yml?branch=dev&label=build&style=for-the-badge)](https://github.com/StarCarefree/PCL-MOON/actions/workflows/build-test.yml)

[![Issues](https://img.shields.io/github/issues/StarCarefree/PCL-MOON?style=for-the-badge&label=issues&labelColor=444444&color=1F883D&logo=github)](https://github.com/StarCarefree/PCL-MOON/issues)
[![Pull requests](https://img.shields.io/github/issues-pr/StarCarefree/PCL-MOON?style=for-the-badge&label=pull%20requests&labelColor=444444&color=1F883D&logo=github)](https://github.com/StarCarefree/PCL-MOON/pulls)

[Download](https://github.com/StarCarefree/PCL-MOON/releases/latest) |
[Mirror Download (Quark)](https://pan.quark.cn/s/7f34befef01f) |
[Issues](https://github.com/StarCarefree/PCL-MOON/issues) |
[Contributing](CONTRIBUTING.md)

[PCL upstream](https://github.com/Meloong-Git/PCL) |
[PCL CE](https://github.com/PCL-Community/PCL-CE)

</div>

PCL-MOON is a Windows Minecraft launcher developed by StarCarefree on top of the open-source code of [PCL](https://github.com/Meloong-Git/PCL) and [PCL CE](https://github.com/PCL-Community/PCL-CE), with its own product identity, UI brand, and release source.

Version numbers do not track PCL or PCL CE. Report PCL-MOON issues to [this repository](https://github.com/StarCarefree/PCL-MOON/issues) rather than upstream, and do not install PCL CE `PCL2_CE_*.exe` or mirror builds as updates for this launcher.

## Key features

- **Native hybrid shell**: accounts, launch, My Games, Multiplayer, instance list, and settings remain native .NET 10 / WPF. WebView2 only supplements the Browse view without covering the title bar or sidebar.
- **Rust native acceleration**: `native/pcl-native` accelerates hot paths including pre-launch file verification, parallel mod scanning, fuzzy search, background blur, and BsDiff patching, paired with a persistent hash cache to avoid redundant reads.
- **Launch acceleration & JVM tuning**:
  - Built-in experimental startup agent (`tools/startup-agent`, enabled by default on compatible 64-bit Java 17/21 instances) optimizes class/resource lookups and integrates Windows MMCSS `Games` thread scheduling. It can be disabled per instance; gains vary by modpack.
  - Conservative young-generation tuning for Java 21+ with G1, plus an optional **AppCDS** toggle (off by default, automatically skipped when a Java agent or incompatible configuration is present).
- **Multi-source resource browse**: browse seven categories — **modpacks, datapacks, maps, shaders, resource packs, server plugins, and servers** — across **MCL, CurseForge, Modrinth, MCMod**, and **MCLists** (server directory). Downloads flow into the native file list with automatic dependency checks.
- **Modpack catalog & Quark one-click transfer**: configure one primary `index.json` source and up to eight fallbacks (first valid source wins; sources are not merged), backed by the standalone Rust catalog server in `pcl-moon-cloud/`. After user authorization, Quark shares transfer only the selected `.mrpack` / `.zip` into the `PCL-MOON` drive folder and download natively.
- **Server management & direct join**: servers are isolated under `servers/<id>/` separate from client instances, mods, and accounts. Supports Vanilla, Paper, Purpur, or author server packs with console and `server.properties` management (does not open firewall ports or port forwarding). An embedded multiplayer agent (`tools/multiplayer-agent`) enables launching directly into servers or joining from a running main-menu instance.
- **Minimal splash & standalone launch window**: borderless matte moon-orbit splash and non-modal two-stage game launch progress window (in-process Fabric/Quilt manifest scanning). Enabled by default; can be turned off under Settings → Personalization → Basic without affecting game launching.

See the docs below for detailed boundaries and limitations. Verification notes do not guarantee that every online or modpack flow has been tested on your machine.

## Download

Download releases primarily from [GitHub Releases](https://github.com/StarCarefree/PCL-MOON/releases/latest), or use the [Quark mirror](https://pan.quark.cn/s/7f34befef01f) when GitHub is slow. The built-in updater queries `https://api.github.com/repos/StarCarefree/PCL-MOON/releases` and selects `pcl-moon-win-*.exe` for the current architecture.

| File | Use |
| --- | --- |
| `pcl-moon-win-x64.exe` | 64-bit Windows single executable (recommended; also used by the built-in updater) |
| `pcl-moon-win-ARM64.exe` | ARM64 Windows single executable |
| `pcl-moon-win-x64-portable.zip` | 64-bit portable bundle with Fixed Version WebView2. Extract all files, then run `Start-PCL-CY.cmd` |
| `pcl-moon-win-ARM64-portable.zip` | ARM64 portable bundle, same usage |

- Releases do not bundle the .NET 10 Desktop Runtime. The portable bundle prompts before downloading it from Microsoft; the single executable lists missing components first and downloads only after **Agree and download** (missing Browse runtime can be skipped).
- Releases include `.sigstore.json` signatures for binary provenance verification.
- Do not mix x64 and ARM64 builds, and do not copy the executable out of a portable package since Browse depends on the sibling `WebView2Runtime` directory.

## Supported platforms

| Operating system | Support | Requirement |
| --- | --- | --- |
| Windows 10 1809 (17763) or later | Supported | [.NET 10 Desktop Runtime](https://get.dot.net/10) |
| Windows 8 through Windows 10 before 1809 | May open; features are not guaranteed | [.NET 10 Desktop Runtime](https://get.dot.net/10) |
| Windows 7 or earlier | Not supported | — |
| macOS / Linux | Cross-compile only; cannot run the WPF client | [.NET 10 SDK](https://get.dot.net/10) |

Only the latest release from this repository is maintained.

## Build

Install the [.NET 10 SDK](https://get.dot.net/10) on Windows and run from the repository root:

```powershell
.\scripts\Publish-SingleExe.ps1 -Architecture x64
```

Or double-click `scripts/Publish-SingleExe.bat` (`scripts/Publish-SingleExe-NoR2R.bat` to skip ReadyToRun). Local single-file output is written to `artifacts/single-exe-win-x64/PCL-MOON.exe`, which differs in filename from `pcl-moon-win-x64.exe` on Releases.

Portable bundle:

```powershell
.\scripts\Publish-Portable.ps1 -Architecture x64 -Configuration Release -FixedRuntimeDirectory <FixedVersion-root>
```

Build `x64` and `arm64` separately. Additional components:

- **Rust native library**: `native/pcl-native/` (built with Rust).
- **Modpack catalog service**: `pcl-moon-cloud/` (standalone Rust server; see [pcl-moon-cloud/README.md](pcl-moon-cloud/README.md)).
- **Embedded Java agents**: startup agent in [tools/startup-agent/README.md](tools/startup-agent/README.md) and multiplayer agent in [tools/multiplayer-agent/README.md](tools/multiplayer-agent/README.md).

## Docs

- **UI & Browse**: [Native shell and browse page](docs/hybrid-ui.md) · [Resource browse](docs/resource-browse.md) · [Browse categories](docs/browse-categories.md) · [Multi-source explorers](docs/explorers.md) · [MCMod browse](docs/mcmod-browse.md) · [Modpack catalog sources](docs/catalog-sources.md)
- **Performance & Launch**: [File completion optimization](docs/file-completion-performance.md) · [Conservative JVM tuning](docs/jvm-startup-tuning.md) · [Startup agent](tools/startup-agent/README.md) · [Launch window & animation](docs/game-launch-animation.md)
- **Multiplayer & Servers**: [Server management](docs/server-management.md) · [Server core sources](docs/server-core-sources.md) · [Multiplayer agent](docs/multiplayer-agent.md)
- **Packaging**: [Portable package and single executable](docs/webview2-portable.md)

## License

- `Plain Craft Launcher 2/` uses the upstream [PCL limited distribution license](Plain%20Craft%20Launcher%202/LICENCE). Rights not expressly granted remain with the licensor.
- Every other directory uses the [Apache License 2.0](LICENSE).
- Not affiliated with Mojang or Microsoft.

## Contributors

[![](https://contrib.rocks/image?repo=StarCarefree/PCL-MOON)](https://github.com/StarCarefree/PCL-MOON/graphs/contributors)
