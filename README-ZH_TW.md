[简体中文](README.md) | [English](README-EN.md) | **繁體中文**

<div align="center">

<img src="Plain Craft Launcher 2/Images/icon.ico" alt="PCL-MOON" width="80" height="80">

# PCL-MOON

*全新一代 Minecraft 啟動器，讓體驗遊戲更簡單*

[![Stars](https://img.shields.io/github/stars/StarCarefree/PCL-MOON?style=for-the-badge&label=stars&labelColor=444444&color=eac54f)](https://github.com/StarCarefree/PCL-MOON)
[![Release](https://img.shields.io/github/v/release/StarCarefree/PCL-MOON?label=release&logo=github&style=for-the-badge)](https://github.com/StarCarefree/PCL-MOON/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/StarCarefree/PCL-MOON/build-test.yml?branch=dev&label=build&style=for-the-badge)](https://github.com/StarCarefree/PCL-MOON/actions/workflows/build-test.yml)

[![Issues](https://img.shields.io/github/issues/StarCarefree/PCL-MOON?style=for-the-badge&label=issues&labelColor=444444&color=1F883D&logo=github)](https://github.com/StarCarefree/PCL-MOON/issues)
[![Pull requests](https://img.shields.io/github/issues-pr/StarCarefree/PCL-MOON?style=for-the-badge&label=pull%20requests&labelColor=444444&color=1F883D&logo=github)](https://github.com/StarCarefree/PCL-MOON/pulls)

[下載](https://github.com/StarCarefree/PCL-MOON/releases/latest) |
[備用下載（夸克）](https://pan.quark.cn/s/7f34befef01f) |
[問題回報](https://github.com/StarCarefree/PCL-MOON/issues) |
[貢獻說明](CONTRIBUTING.md)

[PCL 上游](https://github.com/Meloong-Git/PCL) |
[PCL CE](https://github.com/PCL-Community/PCL-CE)

</div>

PCL-MOON 是執行於 Windows 的 Minecraft 啟動器，由星遙工坊（StarCarefree）基於 [PCL](https://github.com/Meloong-Git/PCL) 與 [PCL CE](https://github.com/PCL-Community/PCL-CE) 的開放原始碼持續開發，使用獨立的程式名稱、介面品牌與更新來源。

版本號不與 PCL 主線或 PCL CE 對應。使用中遇到問題請提交到 [本儲存庫 Issues](https://github.com/StarCarefree/PCL-MOON/issues)，不要發往上游或 PCL CE，也不要安裝 PCL CE 的 `PCL2_CE_*.exe` 或其鏡像站套件來更新本啟動器。

## 核心特性

- **原生混合介面**：帳號、啟動、我的遊戲、多人遊戲、版本清單與設定均由 .NET 10 / WPF 原生承載；WebView2 僅用於補充「瀏覽」頁面，不覆蓋標題列和側邊欄。
- **Rust 原生加速**：使用 Rust 編寫 `pcl_native` 原生函式庫加速關鍵熱點，涵蓋啟動前檔案校驗、Mod 平行掃描、模糊搜尋、背景模糊與 BsDiff 補丁，並結合持久化雜湊快取減少重複讀取。
- **啟動加速與調校**：
  - 內建實驗性啟動 Agent（`tools/startup-agent`，64 位元 Java 17/21 相容實例預設開啟），最佳化類別與資源查找並整合 Windows MMCSS `Games` 排程註冊，可依需求透過參數關閉；實際效果因整合包而異。
  - 針對 Java 21+ / G1 的保守年輕代調校，並提供可選的 **AppCDS** 應用類別資料共享加速開關（預設關閉，存在 Java Agent 或不相容條件時自動跳過）。
- **多來源資源瀏覽**：支援 **整合包、資料包、地圖、光影包、材質包、伺服器外掛、伺服器** 七類資源瀏覽。來源可多選 **MCL 整合包、CurseForge、Modrinth、MC 百科** 與伺服器目錄 **MCLists**，下載進入原有檔案清單並支援快捷依賴補全。
- **整合包目錄與夸克一鍵轉存下載**：支援設定 `index.json` 主來源和最多 8 個備用來源（首個可用即生效，不合併目錄），獨立 Rust 目錄服務位於 `pcl-moon-cloud/`。整合包可選「夸克」通道：經使用者同意授權後，僅將選中的單個 `.mrpack` / `.zip` 一鍵轉存到網盤 `PCL-MOON` 目錄，再由啟動器原生下載安裝。
- **伺服器管理與用戶端直連**：伺服器隔離存放於啟動器目錄 `servers/<id>/`，與用戶端實例、模組和帳號互不干擾；支援安裝 Vanilla、Paper、Purpur 或整合包伺服器包，並管理主控台與 `server.properties`（不會自動開放防火牆或連接埠對應）。同時內嵌用戶端連線 Agent（`tools/multiplayer-agent`），可在伺服器詳情中啟動遊戲直連或通知主選單實例直接進服。
- **星月啟動動畫與獨立啟動視窗**：獨立懸浮星月載入閃屏與無邊框非強制回應遊戲啟動視窗，即時顯示兩階段啟動進度（Fabric/Quilt 改為行程內清單掃描）。預設開啟，可在「設定 → 個性化 → 基礎選項」關閉，關閉後保留原有啟動進度面板，不影響啟動遊戲。

更細的實作邊界與驗證範圍見下方文件。文件中的測試紀錄不代表所有連網或整合包流程均已在你的機器上跑通。

## 下載

優先從 [本儲存庫 Releases](https://github.com/StarCarefree/PCL-MOON/releases/latest) 取得發布檔案；GitHub 下載較慢時可使用 [夸克網盤備用下載](https://pan.quark.cn/s/7f34befef01f)。啟動器檢查更新時只請求 `https://api.github.com/repos/StarCarefree/PCL-MOON/releases`，並自動匹配目前架構的 `pcl-moon-win-*.exe`。

| 檔案 | 用途 |
| --- | --- |
| `pcl-moon-win-x64.exe` | 64 位元 Windows 單檔程式（推薦，也是內建更新下載的檔案） |
| `pcl-moon-win-ARM64.exe` | ARM64 Windows 單檔程式 |
| `pcl-moon-win-x64-portable.zip` | 64 位元便攜包（內含 Fixed Version WebView2）。解壓整個目錄後執行 `Start-PCL-CY.cmd` |
| `pcl-moon-win-ARM64-portable.zip` | ARM64 便攜包，用法相同 |

- 發布包不附帶 .NET 10 Desktop Runtime。便攜包缺少執行階段時會先彈出確認框，點「是」才從微軟官方網址下載安裝；單檔 exe 會先列出缺少的元件，點擊「同意並下載」後才安裝。若僅缺少瀏覽頁元件，可選擇跳過並啟動。
- Release 同時附帶 `.sigstore.json` 簽章檔供驗證二進位來源。
- x64 與 ARM64 不可混用。不要將便攜包中的 exe 單獨拷出使用：瀏覽頁依賴同層 `WebView2Runtime` 目錄。

## 支援平台

| 作業系統 | 支援情況 | 環境要求 |
| --- | --- | --- |
| Windows 10 1809 (17763) 或更高 | 完整支援 | [.NET 10 Desktop Runtime](https://get.dot.net/10) |
| Windows 8 到 Windows 10 1809 之前 | 可能能開啟，不保證功能完整 | [.NET 10 Desktop Runtime](https://get.dot.net/10) |
| Windows 7 或更低 | 不支援 | — |
| macOS / Linux | 僅支援交叉編譯，不能直接執行 WPF 用戶端 | [.NET 10 SDK](https://get.dot.net/10) |

本儲存庫只維護最新發布版本，WPF 介面不作為 macOS 或 Linux 用戶端提供。

## 自行建置

在 Windows 上安裝 [.NET 10 SDK](https://get.dot.net/10)，於儲存庫根目錄執行：

```powershell
.\scripts\Publish-SingleExe.ps1 -Architecture x64
```

或按兩下 `scripts/Publish-SingleExe.bat`（不需 ReadyToRun 時可用 `scripts/Publish-SingleExe-NoR2R.bat`）。本機單檔產物為 `artifacts/single-exe-win-x64/PCL-MOON.exe`，檔名不同於 Release 上的 `pcl-moon-win-x64.exe`。

建置便攜包：

```powershell
.\scripts\Publish-Portable.ps1 -Architecture x64 -Configuration Release -FixedRuntimeDirectory <FixedVersion根目錄>
```

`x64` 與 `arm64` 需分別建置。其他子模組：

- **Rust 原生加速函式庫**：位於 `native/pcl-native/`，使用 Rust 工具鏈建置。
- **整合包目錄服務**：位於 `pcl-moon-cloud/`，獨立 Rust 服務，見 [pcl-moon-cloud/README.md](pcl-moon-cloud/README.md)。
- **內嵌 Java Agent**：啟動加速 Agent 見 [tools/startup-agent/README.md](tools/startup-agent/README.md)，用戶端連線 Agent 見 [tools/multiplayer-agent/README.md](tools/multiplayer-agent/README.md)。

## 文件

- **介面與瀏覽**：[原生介面與瀏覽頁](docs/hybrid-ui.md) · [資源瀏覽](docs/resource-browse.md) · [分類篩選](docs/browse-categories.md) · [多來源探索器](docs/explorers.md) · [MC 百科瀏覽](docs/mcmod-browse.md) · [整合包目錄來源](docs/catalog-sources.md)
- **效能與啟動**：[補全檔案本機檢查最佳化](docs/file-completion-performance.md) · [保守 JVM 啟動調校](docs/jvm-startup-tuning.md) · [實驗性啟動 Agent](tools/startup-agent/README.md) · [獨立遊戲啟動視窗與動畫](docs/game-launch-animation.md)
- **連線與伺服器**：[伺服器管理](docs/server-management.md) · [伺服器核心來源](docs/server-core-sources.md) · [用戶端連線 Agent](docs/multiplayer-agent.md)
- **散布與打包**：[便攜包與單個 exe](docs/webview2-portable.md)

## 授權條款

- `Plain Craft Launcher 2/` 目錄使用上游 [《PCL 散布有限許可》](Plain%20Craft%20Launcher%202/LICENCE)。除該許可明確授予的權利外，權利仍歸許可方。
- 其餘目錄使用 [Apache License 2.0](LICENSE)。
- 本專案與 Mojang / Microsoft 無關。

## 貢獻者

[![](https://contrib.rocks/image?repo=StarCarefree/PCL-MOON)](https://github.com/StarCarefree/PCL-MOON/graphs/contributors)
