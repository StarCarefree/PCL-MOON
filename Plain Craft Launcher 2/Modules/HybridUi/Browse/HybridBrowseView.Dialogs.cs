using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using PCL.Core.Minecraft.Launcher;
using PCL.Core.UI;

namespace PCL;

public partial class HybridBrowseView
{
    private const string QuarkDriveWebUrl = "https://pan.quark.cn/list#/list/all";
    private const string Pan123WebUrl = "https://yun.123pan.cn/";

    private static readonly HttpClient BaiduQrImageHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private sealed record NetdiskDownloadTarget(
        string? PresetPackId,
        int WikiId,
        string PackName,
        NetdiskShareLink Link,
        string SharePath,
        string FileName,
        NetdiskShareFile? ShareFile,
        string? PasscodeOverride = null,
        string? CustomInstanceName = null,
        string? SaveFolder = null);

    private BrowseItem? _activeDetail;
    private bool _detailMarkdownLoaded;
    private CancellationTokenSource? _detailCts;

    private NetdiskShareLink? _activeNetdiskLink;
    private string _quarkUrl = "";
    private string _quarkShareId = "";
    private string _quarkPath = "";
    private string? _netdiskPasscodeOverride;
    private string? _quarkXyeUrl;
    private string? _quarkPresetPackId;
    private string? _netdiskSaveFolder;
    private string _quarkTitleOverride = "";
    private string _quarkLastAction = "";
    private CancellationTokenSource? _quarkListCts;
    private CancellationTokenSource? _quarkAccountCts;
    private CancellationTokenSource? _quarkAuthCts;
    private NetdiskProviderKind _activeAuthKind = NetdiskProviderKind.Quark;
    private QuarkAuthorizeStart? _activeAuthStart;
    private NetdiskDownloadTarget? _pendingRenameTarget;
    private NetdiskDownloadTarget? _pendingDownloadAfterAuth;
    private NetdiskProviderKind _fallbackKind = NetdiskProviderKind.Quark;
    private string _fallbackShareUrl = "";
    private string _fallbackVipUrl = "";
    private bool _quarkOverlayOnlyMode;
    private bool _keepStandaloneQuarkOverlay;

    internal void OpenStandaloneQuark(BrowseItem item, string canonicalShareUrl)
    {
        if (NetdiskLinkParser.TryParseQuark(canonicalShareUrl, out var link))
        {
            OpenStandaloneNetdisk(item, link);
            return;
        }
        OpenStandaloneNetdisk(item, new NetdiskShareLink(NetdiskProviderKind.Quark, canonicalShareUrl, ExtractQuarkShareId(canonicalShareUrl)));
    }

    internal void OpenStandaloneNetdisk(BrowseItem item, NetdiskShareLink link)
    {
        _quarkOverlayOnlyMode = true;
        _keepStandaloneQuarkOverlay = false;
        _netdiskSaveFolder = null;
        Background = Brushes.Transparent;
        MainScroll.Visibility = Visibility.Collapsed;
        SyncTheme();
        _activeDetail = item;
        _ = OpenNetdiskDirectoryAsync(link, null, "", null, item.Name);
    }

    internal void OpenStandaloneNetdiskFile(NetdiskShareLink link, string targetFolder)
    {
        _quarkOverlayOnlyMode = true;
        _keepStandaloneQuarkOverlay = false;
        _netdiskSaveFolder = targetFolder;
        Background = Brushes.Transparent;
        MainScroll.Visibility = Visibility.Collapsed;
        SyncTheme();
        _activeDetail = null;
        _ = OpenNetdiskDirectoryAsync(link, null, "", null, $"{ProviderDisplayName(link.Kind)}文件下载");
    }

    private void ExitStandaloneQuarkIfIdle()
    {
        if (!_quarkOverlayOnlyMode || _keepStandaloneQuarkOverlay) return;
        if (QuarkOverlay.Visibility == Visibility.Visible ||
            QuarkRenameOverlay.Visibility == Visibility.Visible ||
            QuarkAuthOverlay.Visibility == Visibility.Visible ||
            QuarkFallbackOverlay.Visibility == Visibility.Visible)
            return;

        _quarkOverlayOnlyMode = false;
        SetResourceReference(BackgroundProperty, "Browse.Canvas");
        MainScroll.Visibility = Visibility.Visible;
        _form?.WebUi.HideStandaloneQuarkOverlay();
    }
    private bool _suppressQuarkCleanupEvent = true;

    private bool _markdownNavBound;

    private void OpenDetail(BrowseItem item)
    {
        _activeDetail = item;
        _detailMarkdownLoaded = false;
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        _detailCts = new CancellationTokenSource();

        if (!_markdownNavBound)
        {
            _markdownNavBound = true;
            DetailMarkdownViewer.CommandBindings.Add(new CommandBinding(
                NavigationCommands.GoToPage,
                (_, e) =>
                {
                    if (e.Parameter is string url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                        ModBase.OpenWebsite(uri.AbsoluteUri);
                }));
            DetailMarkdownViewer.AddHandler(Hyperlink.RequestNavigateEvent,
                new System.Windows.Navigation.RequestNavigateEventHandler((_, e) =>
                {
                    if (e.Uri is { Scheme: "http" or "https" } uri)
                    {
                        ModBase.OpenWebsite(uri.AbsoluteUri);
                        e.Handled = true;
                    }
                }));
        }

        DetailDescExpander.IsExpanded = false;
        DetailMarkdownViewer.Markdown = "";
        DetailDownloadErrorPanel.Visibility = Visibility.Collapsed;
        BtnDetailRetry.Visibility = Visibility.Collapsed;
        PopulateDetailFields(item);

        DetailOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(DetailCard, DetailOverlay);

        if (!item.IsDetailLoaded && item.Source is "curseforge" or "modrinth" or "mcmod")
            _ = FetchDetailAsync(item, _detailCts.Token);
    }

    private async Task FetchDetailAsync(BrowseItem item, CancellationToken ct)
    {
        if (_service is null) return;
        DetailStatusText.Text = "正在加载完整详情、支持版本与外部链接…";
        DetailStatusBar.SetResourceReference(Border.BorderBrushProperty, "Browse.Gold");
        BtnDetailRetry.Visibility = Visibility.Collapsed;
        DetailStatusBar.Visibility = Visibility.Visible;

        try
        {
            BrowseItem loaded;
            if (item.Source == "mcmod")
            {
                var d = await _service.GetMcmodDetailAsync(item.WikiId, item.ResourceType, ct);
                loaded = BrowseItem.FromMcmodPack(d, isDetail: true);
                item.CurseForgeUrl = loaded.CurseForgeUrl;
                item.ModrinthUrl = loaded.ModrinthUrl;
                item.Links = loaded.Links;
            }
            else
            {
                var d = await _service.GetPlatformDetailAsync(item.Source, item.ProjectId, item.ResourceType, ct);
                loaded = BrowseItem.FromPlatformPack(d, isDetail: true);
            }

            if (ct.IsCancellationRequested || _activeDetail?.Id != item.Id) return;
            loaded.TranslatedDescription = item.TranslatedDescription;
            loaded.ShowTranslated = item.ShowTranslated;
            _activeDetail = loaded;
            PopulateDetailFields(loaded);
            DetailStatusBar.Visibility = Visibility.Collapsed;
            if (DetailDescExpander.IsExpanded)
            {
                DetailMarkdownViewer.Markdown = loaded.DisplayDescription;
                _detailMarkdownLoaded = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_activeDetail?.Id != item.Id) return;
            DetailStatusText.Text = "详情加载失败：" + ex.Message;
            DetailStatusBar.SetResourceReference(Border.BorderBrushProperty, "Browse.Danger");
            BtnDetailRetry.Visibility = Visibility.Visible;
            DetailStatusBar.Visibility = Visibility.Visible;
        }
    }

    private void PopulateDetailFields(BrowseItem item)
    {
        var typeLabel = ResourceTypeLabel(item.ResourceType);
        DetailSourceBadge.Text = item.Source == "mcmod"
            ? $"{item.SourceLabel} · {typeLabel}资料"
            : $"{item.SourceLabel} · {typeLabel}";
        DetailPackVerLabel.Text = $"{typeLabel}版本";
        DetailPackVer.Text = string.IsNullOrWhiteSpace(item.Version) ? "未提供" : item.Version;
        DetailStatLabel.Text = item.Source == "mcmod" ? "浏览量" : "下载量";
        DetailStatText.Text = string.IsNullOrWhiteSpace(item.StatText) ? "未提供" : item.StatText;
        DetailDownloadHeading.Text = $"获取{typeLabel}";
        DetailDescExpander.Header = $"{typeLabel}介绍";
        DetailTitle.Text = item.Name;
        DetailEnglishTitle.Text = item.EnglishName;
        DetailEnglishTitle.Visibility = string.IsNullOrWhiteSpace(item.EnglishName) ? Visibility.Collapsed : Visibility.Visible;

        DetailIcon.Stretch = item.Id == PackCatalog.StarRailId ? Stretch.UniformToFill : Stretch.Uniform;
        DetailIcon.Margin = item.Id == PackCatalog.StarRailId ? new Thickness(0) : new Thickness(5);
        BrowseImageLoader.Load(DetailIcon, item.IconUrl, 160);

        DetailMcVer.Text = item.VersionSummary;
        DetailLoaders.Text = item.Loaders.Length > 0 ? string.Join(" / ", item.Loaders) : "未标注";
        DetailAuthors.Text = item.Authors.Length > 0 ? string.Join("、", item.Authors) : "未标注";
        DetailCategories.Text = item.Categories.Length > 0
            ? string.Join(" · ", item.Categories.Select(CategoryLabelMapper.Format))
            : "未标注";

        var distinctVers = item.MinecraftVersions.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctVers.Length >= 2)
        {
            DetailVersionsSection.Visibility = Visibility.Visible;
            DetailVersionsExpander.IsExpanded = false;
            DetailVersionsFullText.Text = string.Join("  ·  ", distinctVers);
        }
        else
        {
            DetailVersionsSection.Visibility = Visibility.Collapsed;
        }

        // 单详情翻译按钮
        var canTranslate = item.Source is "curseforge" or "modrinth";
        BtnDetailTranslate.Visibility = canTranslate ? Visibility.Visible : Visibility.Collapsed;
        BtnDetailTranslate.Tag = item.ShowTranslated ? "active" : null;
        BtnDetailTranslate.ToolTip = item.ShowTranslated ? "切回原文" : "翻译介绍";

        // 分类型与来源获取指引
        DetailGuidanceText.Text = item.ResourceType switch
        {
            "plugin" => "点击「选择版本并下载」后将先选择目标服务端与对应版本目录，由启动器直接安装到 plugins。",
            "datapack" => "数据包可由启动器直接下载到对应世界，或在 MC百科作者链接中获取手动版本。",
            "world" or "shader" or "resourcepack" => "点击「选择版本并下载」将转入启动器原生版本列表，下载并自动放入对应目录。",
            _ when item.Source == "mcl" => "此条目为 PCL-MOON 预设整合包，可直接点击「在启动器中查看」安装/更新，或通过下方 Gitee/网盘链接获取。",
            _ when item.Source == "mcmod" => "优先从下方「选择版本并下载」转入关联的 CurseForge / Modrinth 原生版本列表；也可通过作者夸克 / 123 / 百度 / XyeBBS 链接站内直下。",
            _ => "点击「选择版本并下载」将转入启动器原生版本列表，下载后可自动创建并选择实例。"
        };

        // 外部与作者链接（含预设包夸克 / 123 / 百度 / Gitee 链接）
        DetailLinksPanel.Children.Clear();
        if (item.Source == "mcl" && item.PackDef is { } packDef)
        {
            if (!string.IsNullOrWhiteSpace(packDef.DownloadUrl))
                AddDetailLinkButton("Gitee 下载 ↗", () => ModBase.OpenWebsite(packDef.DownloadUrl));
            if (!string.IsNullOrWhiteSpace(packDef.ShareUrl))
            {
                if (TryParseNetdiskLink(packDef.ShareUrl, null, out var presetNetdisk))
                {
                    AddDetailLinkButton(ProviderDisplayName(presetNetdisk.Kind), () =>
                    {
                        _netdiskSaveFolder = null;
                        _ = OpenNetdiskDirectoryAsync(presetNetdisk, null, "", packDef.Id, packDef.Name);
                    });
                }
                else
                {
                    AddDetailLinkButton("网盘链接 ↗", () => ModBase.OpenWebsite(packDef.ShareUrl));
                }
            }
        }
        foreach (var link in item.Links)
        {
            var url = link.Url;
            var label = string.IsNullOrWhiteSpace(link.Name) ? "外部链接" : link.Name;
            var isXye = item.ResourceType == "modpack" && XyeBbsCatalog.TryParse(url, out _);
            NetdiskShareLink? netdiskLink = null;
            var isNetdisk = !isXye && item.ResourceType == "modpack" && TryParseNetdiskLink(url, link.Description, link.Name, out netdiskLink);
            var buttonLabel = isXye
                ? $"{label} · 直下"
                : isNetdisk && netdiskLink is not null
                    ? $"{label} · {ProviderShortTag(netdiskLink.Kind)}"
                    : $"{label} ↗";
            AddDetailLinkButton(buttonLabel, () =>
            {
                if (isXye) { _netdiskSaveFolder = null; _ = OpenXyeVersionsAsync(url); }
                else if (isNetdisk && netdiskLink is not null) { _netdiskSaveFolder = null; _ = OpenNetdiskDirectoryAsync(netdiskLink, null, "", null, item.Name); }
                else ModBase.OpenWebsite(url);
            }, link.Description);
        }

        // 操作按钮可见性
        var canNativeDownload = item.Source is "curseforge" or "modrinth"
                                || (item.Source == "mcmod" && (McmodCatalog.IsCurseForgeResource(item.CurseForgeUrl, item.ResourceType)
                                                               || McmodCatalog.IsModrinthResource(item.ModrinthUrl, item.ResourceType)));
        BtnDetailDownload.Visibility = canNativeDownload ? Visibility.Visible : Visibility.Collapsed;

        var modrinthUrl = item.FindModrinthUrl();
        BtnDetailModrinth.Visibility = !string.IsNullOrEmpty(modrinthUrl) && item.Source != "modrinth"
            ? Visibility.Visible : Visibility.Collapsed;
        BtnDetailModrinth.Tag = modrinthUrl;

        BtnDetailImport.Visibility = item.ResourceType == "modpack" ? Visibility.Visible : Visibility.Collapsed;
        BtnDetailNative.Visibility = item.Source == "mcl" ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(item.Website))
        {
            BtnDetailWebsite.Visibility = Visibility.Visible;
            BtnDetailWebsite.Content = item.Source == "mcmod" ? "在 MC百科查看 ↗" : "访问项目网站 ↗";
        }
        else
        {
            BtnDetailWebsite.Visibility = Visibility.Collapsed;
        }
    }

    private void AddDetailLinkButton(string label, Action onClick, string? tooltip = null)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource("Browse.Btn"),
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 8, 8)
        };
        if (!string.IsNullOrWhiteSpace(tooltip))
            btn.ToolTip = tooltip;
        btn.Click += (_, _) => onClick();
        DetailLinksPanel.Children.Add(btn);
    }

    private void DetailDescExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (_activeDetail is null || _detailMarkdownLoaded) return;
        DetailMarkdownViewer.Markdown = string.IsNullOrWhiteSpace(_activeDetail.DisplayDescription)
            ? "暂无介绍。"
            : _activeDetail.DisplayDescription;
        _detailMarkdownLoaded = true;
    }

    private async void BtnDetailTranslate_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetail is null || _service is null) return;
        var item = _activeDetail;
        if (item.ShowTranslated)
        {
            item.ShowTranslated = false;
            BtnDetailTranslate.Tag = null;
            BtnDetailTranslate.ToolTip = "翻译介绍";
            if (DetailDescExpander.IsExpanded) DetailMarkdownViewer.Markdown = item.DisplayDescription;
            return;
        }
        if (string.IsNullOrWhiteSpace(item.TranslatedDescription))
        {
            BtnDetailTranslate.Tag = "busy";
            BtnDetailTranslate.IsEnabled = false;
            try
            {
                item.TranslatedDescription = await _service.TranslateAsync(item.Source, item.ProjectId);
            }
            catch (Exception ex)
            {
                BtnDetailTranslate.Tag = null;
                BtnDetailTranslate.IsEnabled = true;
                HintService.Hint("翻译失败：" + ex.Message, HintType.Error);
                return;
            }
            BtnDetailTranslate.IsEnabled = true;
        }
        item.ShowTranslated = true;
        BtnDetailTranslate.Tag = "active";
        BtnDetailTranslate.ToolTip = "切回原文";
        DetailDescExpander.IsExpanded = true;
        DetailMarkdownViewer.Markdown = item.DisplayDescription;
        _detailMarkdownLoaded = true;
    }

    private void BtnDetailRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetail is null) return;
        _detailCts?.Cancel();
        _detailCts = new CancellationTokenSource();
        _ = FetchDetailAsync(_activeDetail, _detailCts.Token);
    }

    private async void BtnDetailDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetail is null || _service is null || _form is null) return;
        var item = _activeDetail;
        DetailDownloadErrorPanel.Visibility = Visibility.Collapsed;
        ShowVersionWait(item.Name);
        try
        {
            var opened = await _service.OpenNativeDownloadAsync(item, _form, () =>
            {
                CloseDetail();
                _form.SetBrowseVisible(false);
            });
            if (!opened)
            {
                DetailDownloadStatusText.Text = "已取消或无法跳转至原生版本列表。";
                DetailDownloadErrorPanel.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            DetailDownloadStatusText.Text = "打开版本列表失败：" + ex.Message;
            DetailDownloadErrorPanel.Visibility = Visibility.Visible;
        }
        finally
        {
            HideVersionWait();
        }
    }

    private void BtnDetailModrinth_Click(object sender, RoutedEventArgs e)
    {
        if (BtnDetailModrinth.Tag is string url && !string.IsNullOrWhiteSpace(url))
            ModBase.OpenWebsite(url);
    }

    private void BtnDetailImport_Click(object sender, RoutedEventArgs e) => ModModpack.ModpackInstall();

    private async void BtnDetailNative_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetail is null || _library is null || _form is null) return;
        await _library.SelectPackOrInstanceAsync(_activeDetail.Id, _form);
        CloseDetail();
        RefreshFromHost();
        BtnBannerPrimary.Focus();
    }

    private void BtnDetailWebsite_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetail is { Website.Length: > 0 } item)
            ModBase.OpenWebsite(item.Website);
    }

    private void CloseDetail()
    {
        _detailCts?.Cancel();
        DetailOverlay.Visibility = Visibility.Collapsed;
        BrowseImageLoader.Clear(DetailIcon);
        DetailMarkdownViewer.Markdown = "";
        _detailMarkdownLoaded = false;
    }

    private void BtnCloseDetail_Click(object sender, RoutedEventArgs e) => CloseDetail();
    private void DetailOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseDetail();

    // --- VersionWaitOverlay (#version-wait) ---
    private void ShowVersionWait(string name)
    {
        VersionWaitText.Text = $"正在解析「{name}」，完成后会自动跳转。";
        VersionWaitOverlay.Visibility = Visibility.Visible;
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = RepeatBehavior.Forever };
        VersionWaitSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    private void HideVersionWait()
    {
        VersionWaitSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        VersionWaitOverlay.Visibility = Visibility.Collapsed;
    }

    private static string ExtractQuarkShareId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segs.Length >= 2 && segs[0].Equals("s", StringComparison.OrdinalIgnoreCase) ? segs[1] : segs.LastOrDefault() ?? "";
    }

    private static bool TryParseNetdiskLink(string? url, string? hintText, out NetdiskShareLink link) =>
        TryParseNetdiskLink(url, hintText, null, out link);

    private static bool TryParseNetdiskLink(string? url, string? description, string? label, out NetdiskShareLink link)
    {
        link = null!;
        if (!NetdiskLinkParser.TryParse(url, out var parsed)
            || parsed.Kind is not (NetdiskProviderKind.Quark or NetdiskProviderKind.Pan123 or NetdiskProviderKind.Baidu))
            return false;
        if (string.IsNullOrEmpty(parsed.Passcode))
        {
            var pwd = NetdiskLinkParser.ExtractPasscode(description);
            if (string.IsNullOrEmpty(pwd))
                pwd = NetdiskLinkParser.ExtractPasscode(label);
            if (!string.IsNullOrEmpty(pwd))
                parsed = parsed.WithPasscode(pwd);
        }
        link = parsed;
        return true;
    }

    private static string ProviderDisplayName(NetdiskProviderKind kind) => kind switch
    {
        NetdiskProviderKind.Quark => "夸克网盘",
        NetdiskProviderKind.Pan123 => "123 网盘",
        NetdiskProviderKind.Baidu => "百度网盘",
        _ => "网盘"
    };

    private static string ProviderShortTag(NetdiskProviderKind kind) => kind switch
    {
        NetdiskProviderKind.Quark => "夸克",
        NetdiskProviderKind.Pan123 => "123",
        NetdiskProviderKind.Baidu => "百度",
        _ => "网盘"
    };

    private static string ProviderAuthButtonLabel(NetdiskProviderKind kind) => kind switch
    {
        NetdiskProviderKind.Quark => "立即授权",
        NetdiskProviderKind.Pan123 => "立即登录",
        NetdiskProviderKind.Baidu => "扫码登录",
        _ => "立即登录"
    };

    private NetdiskProviderKind ActiveOverlayProviderKind =>
        _activeNetdiskLink?.Kind is { } k and not NetdiskProviderKind.None ? k : NetdiskProviderKind.Quark;

    private static string FormatByteSize(long bytes)
    {
        if (bytes <= 0) return "";
        const double kb = 1024d;
        const double mb = kb * 1024d;
        const double gb = mb * 1024d;
        const double tb = gb * 1024d;
        if (bytes >= tb) return $"{bytes / tb:0.##} TB";
        if (bytes >= gb) return $"{bytes / gb:0.##} GB";
        if (bytes >= mb) return $"{bytes / mb:0.#} MB";
        if (bytes >= kb) return $"{bytes / kb:0.#} KB";
        return $"{bytes} B";
    }

    private static string FormatNetdiskAccountInfo(NetdiskAccountInfo info)
    {
        var fallbackName = info.Kind switch
        {
            NetdiskProviderKind.Quark => "夸克用户",
            NetdiskProviderKind.Pan123 => "123 用户",
            NetdiskProviderKind.Baidu => "百度用户",
            _ => "网盘用户"
        };
        var parts = new List<string>(3)
        {
            string.IsNullOrWhiteSpace(info.Nickname) ? fallbackName : info.Nickname.Trim(),
            string.IsNullOrWhiteSpace(info.VipLabel) ? (info.IsVip ? "会员" : "普通用户") : info.VipLabel.Trim()
        };
        if (info.CapacityBytes > 0)
            parts.Add($"剩余 {FormatByteSize(info.RemainingBytes)}");
        return string.Join(" · ", parts);
    }

    private void SyncQuarkCleanupUi()
    {
        if (ChkQuarkAutoDelete is null || ChkServicesQuarkAutoDelete is null
            || QuarkCleanupHintText is null || BtnQuarkOpenDrive is null
            || ServicesQuarkCleanupHintText is null || ServicesQuarkCleanupHintRow is null)
            return;
        _suppressQuarkCleanupEvent = true;
        try
        {
            var activeKind = ActiveOverlayProviderKind;
            var activeCloudDelete = LauncherLibrary.NetdiskCloudDeleteSupported(activeKind);
            var quarkCloudDelete = LauncherLibrary.QuarkCloudDeleteSupported;

            ChkQuarkAutoDelete.Content = activeCloudDelete
                ? "下载并导入成功后自动清理网盘临时转存目录与本地缓存（取消勾选则保留）"
                : "下载并导入成功后删除本地缓存包（取消勾选则保留）";
            ChkServicesQuarkAutoDelete.Content = quarkCloudDelete
                ? "下载并导入成功后自动清理夸克 / 123 / 百度临时转存与本地缓存（取消勾选则保留）"
                : "下载并导入成功后自动清理 123 / 百度临时目录与本地缓存（夸克仅删本地；取消勾选则保留）";

            var enabled = LauncherLibrary.DeleteNetdiskSavedAfterDownload;
            ChkQuarkAutoDelete.IsChecked = enabled;
            ChkServicesQuarkAutoDelete.IsChecked = enabled;

            if (activeCloudDelete)
            {
                QuarkCleanupHintText.Text = $"转存与清理均限定在 {ProviderDisplayName(activeKind)} PCL-MOON 临时子目录内。";
                QuarkCleanupHintText.Visibility = Visibility.Visible;
                BtnQuarkOpenDrive.Visibility = Visibility.Collapsed;
            }
            else
            {
                QuarkCleanupHintText.Text = "夸克网盘 PCL-MOON 复用已有文件不重复转存（开放平台暂不支持代删云端文件）。";
                QuarkCleanupHintText.Visibility = Visibility.Visible;
                BtnQuarkOpenDrive.Visibility = Visibility.Visible;
            }

            if (quarkCloudDelete)
            {
                ServicesQuarkCleanupHintRow.Visibility = Visibility.Collapsed;
            }
            else
            {
                ServicesQuarkCleanupHintText.Text = "三家统一使用网盘 PCL-MOON 临时目录：123 / 百度自动清理临时子目录，夸克复用已有文件不代删。";
                ServicesQuarkCleanupHintRow.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _suppressQuarkCleanupEvent = false;
        }
    }

    private void ChkQuarkAutoDelete_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressQuarkCleanupEvent || _suppressEvents || ChkQuarkAutoDelete is null || ChkServicesQuarkAutoDelete is null) return;
        LauncherLibrary.DeleteNetdiskSavedAfterDownload = ChkQuarkAutoDelete.IsChecked == true;
        SyncQuarkCleanupUi();
    }

    private void ChkServicesQuarkAutoDelete_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressQuarkCleanupEvent || _suppressEvents || ChkQuarkAutoDelete is null || ChkServicesQuarkAutoDelete is null) return;
        LauncherLibrary.DeleteNetdiskSavedAfterDownload = ChkServicesQuarkAutoDelete.IsChecked == true;
        SyncQuarkCleanupUi();
    }

    private void BtnQuarkOpenDrive_Click(object sender, RoutedEventArgs e) => ModBase.OpenWebsite(QuarkDriveWebUrl);

    private void RefreshAllNetdiskAccountsUi(bool fetchRemote)
    {
        if (_library is null) return;
        ApplyServiceAccountUi(NetdiskProviderKind.Quark);
        ApplyServiceAccountUi(NetdiskProviderKind.Pan123);
        ApplyServiceAccountUi(NetdiskProviderKind.Baidu);
        ApplyOverlayAccountUi(ActiveOverlayProviderKind);

        if (!fetchRemote) return;
        _quarkAccountCts?.Cancel();
        _quarkAccountCts?.Dispose();
        _quarkAccountCts = new CancellationTokenSource();
        var ct = _quarkAccountCts.Token;

        foreach (var kind in new[] { NetdiskProviderKind.Quark, NetdiskProviderKind.Pan123, NetdiskProviderKind.Baidu })
        {
            if (_library.IsNetdiskAuthorized(kind))
                _ = FetchNetdiskAccountAsync(kind, _library.GetCachedNetdiskAccountInfo(kind) is not null, ct);
        }
    }

    private void ApplyOverlayAccountUi(NetdiskProviderKind kind)
    {
        if (_library is null) return;
        var providerName = ProviderDisplayName(kind);
        var authorized = _library.IsNetdiskAuthorized(kind);
        BtnQuarkOverlayAuth.Content = ProviderAuthButtonLabel(kind);

        if (!authorized)
        {
            QuarkAccountDot.SetResourceReference(Border.BackgroundProperty, "Browse.Faint");
            QuarkAccountStatusText.Text = kind == NetdiskProviderKind.Quark
                ? "夸克网盘：未授权 · 授权后可直接下载选中的整合包"
                : $"{providerName}：未登录 · 登录后可直接下载选中的整合包";
            BtnQuarkOverlayAuth.Visibility = Visibility.Visible;
            BtnQuarkOverlaySwitch.Visibility = Visibility.Collapsed;
            return;
        }

        QuarkAccountDot.SetResourceReference(Border.BackgroundProperty, "Browse.Ok");
        BtnQuarkOverlayAuth.Visibility = Visibility.Collapsed;
        BtnQuarkOverlaySwitch.Visibility = Visibility.Visible;
        var cached = _library.GetCachedNetdiskAccountInfo(kind);
        QuarkAccountStatusText.Text = cached is not null
            ? FormatNetdiskAccountInfo(cached)
            : (kind == NetdiskProviderKind.Quark ? "已授权 · 正在读取账号信息…" : "已登录 · 正在读取账号信息…");
    }

    private void ApplyServiceAccountUi(NetdiskProviderKind kind)
    {
        if (_library is null) return;
        var (dot, statusText, authBtn, revokeBtn) = GetServiceAccountControls(kind);
        var authorized = _library.IsNetdiskAuthorized(kind);
        if (!authorized)
        {
            dot.SetResourceReference(Border.BackgroundProperty, "Browse.Faint");
            statusText.Text = kind == NetdiskProviderKind.Quark
                ? "未授权 · 授权后可直接下载选中的整合包"
                : "未登录 · 登录后可直接下载选中的整合包";
            authBtn.Visibility = Visibility.Visible;
            revokeBtn.Visibility = Visibility.Collapsed;
            return;
        }

        dot.SetResourceReference(Border.BackgroundProperty, "Browse.Ok");
        authBtn.Visibility = Visibility.Collapsed;
        revokeBtn.Visibility = Visibility.Visible;
        var cached = _library.GetCachedNetdiskAccountInfo(kind);
        statusText.Text = cached is not null
            ? FormatNetdiskAccountInfo(cached)
            : (kind == NetdiskProviderKind.Quark ? "已授权 · 正在读取账号信息…" : "已登录 · 正在读取账号信息…");
    }

    private (Border Dot, TextBlock Status, Button AuthBtn, Button RevokeBtn) GetServiceAccountControls(NetdiskProviderKind kind) => kind switch
    {
        NetdiskProviderKind.Pan123 => (ServicesPan123Dot, ServicesPan123AuthStatus, BtnAuthorizePan123, BtnRevokePan123),
        NetdiskProviderKind.Baidu => (ServicesBaiduDot, ServicesBaiduAuthStatus, BtnAuthorizeBaidu, BtnRevokeBaidu),
        _ => (ServicesQuarkDot, ServicesQuarkAuthStatus, BtnAuthorizeQuark, BtnRevokeQuark)
    };

    private async Task FetchNetdiskAccountAsync(NetdiskProviderKind kind, bool hadCached, CancellationToken ct)
    {
        if (_library is null) return;
        try
        {
            var info = await _library.GetNetdiskAccountInfoAsync(kind, ct);
            if (ct.IsCancellationRequested || _library is null) return;
            if (!_library.IsNetdiskAuthorized(kind))
            {
                ApplyServiceAccountUi(kind);
                if (ActiveOverlayProviderKind == kind) ApplyOverlayAccountUi(kind);
                return;
            }
            var summary = info is not null
                ? FormatNetdiskAccountInfo(info)
                : (!hadCached ? (kind == NetdiskProviderKind.Quark ? "已授权" : "已登录") : null);
            if (summary is not null)
            {
                GetServiceAccountControls(kind).Status.Text = summary;
                if (ActiveOverlayProviderKind == kind) QuarkAccountStatusText.Text = summary;
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (ct.IsCancellationRequested) return;
            if (!hadCached && _library?.IsNetdiskAuthorized(kind) == true)
            {
                var fallback = kind == NetdiskProviderKind.Quark ? "已授权（暂未获取到账号详情）" : "已登录（暂未获取到账号详情）";
                GetServiceAccountControls(kind).Status.Text = fallback;
                if (ActiveOverlayProviderKind == kind) QuarkAccountStatusText.Text = fallback;
            }
        }
    }

    private void BtnQuarkOverlayAuth_Click(object sender, RoutedEventArgs e)
        => _ = StartNetdiskAuthFlowAsync(ActiveOverlayProviderKind, pendingDownload: null);

    private void BtnQuarkOverlaySwitch_Click(object sender, RoutedEventArgs e)
        => _ = HandleNetdiskSwitchOrRevokeAsync(ActiveOverlayProviderKind);

    private void BtnAuthorizeQuark_Click(object sender, RoutedEventArgs e)
        => _ = StartNetdiskAuthFlowAsync(NetdiskProviderKind.Quark, pendingDownload: null);

    private void BtnRevokeQuark_Click(object sender, RoutedEventArgs e)
        => _ = HandleNetdiskSwitchOrRevokeAsync(NetdiskProviderKind.Quark);

    private void BtnAuthorizePan123_Click(object sender, RoutedEventArgs e)
        => _ = StartNetdiskAuthFlowAsync(NetdiskProviderKind.Pan123, pendingDownload: null);

    private void BtnRevokePan123_Click(object sender, RoutedEventArgs e)
        => _ = HandleNetdiskSwitchOrRevokeAsync(NetdiskProviderKind.Pan123);

    private void BtnAuthorizeBaidu_Click(object sender, RoutedEventArgs e)
        => _ = StartNetdiskAuthFlowAsync(NetdiskProviderKind.Baidu, pendingDownload: null);

    private void BtnRevokeBaidu_Click(object sender, RoutedEventArgs e)
        => _ = HandleNetdiskSwitchOrRevokeAsync(NetdiskProviderKind.Baidu);

    private async Task HandleNetdiskSwitchOrRevokeAsync(NetdiskProviderKind kind)
    {
        if (_library is null) return;
        var name = ProviderDisplayName(kind);
        var choice = ModMain.MyMsgBox(
            $"解绑后将清除本机保存的{name}登录凭证。你也可以直接切换到另一个{name}账号。",
            $"解绑或切换{name}账号",
            "切换账号",
            "仅解绑",
            "取消");
        if (choice is not (1 or 2)) return;

        var (_, _, _, serviceRevokeBtn) = GetServiceAccountControls(kind);
        BtnQuarkOverlaySwitch.IsEnabled = false;
        serviceRevokeBtn.IsEnabled = false;
        try
        {
            await _library.RevokeNetdiskAsync(kind);
            RefreshAllNetdiskAccountsUi(fetchRemote: false);
            HintService.Hint(choice == 1 ? $"已解绑原{name}账号，请登录目标账号。" : $"已解绑{name}账号。", HintType.Success);
            if (choice == 1)
                await StartNetdiskAuthFlowAsync(kind, pendingDownload: null);
        }
        catch (Exception ex)
        {
            HintService.Hint($"解绑{name}账号失败：" + ex.Message, HintType.Error);
            RefreshAllNetdiskAccountsUi(fetchRemote: false);
        }
        finally
        {
            BtnQuarkOverlaySwitch.IsEnabled = true;
            serviceRevokeBtn.IsEnabled = true;
        }
    }

    // --- QuarkOverlay (#quark-download，通用网盘目录弹窗) ---
    private async Task OpenXyeVersionsAsync(string url)
    {
        if (_service is null || _activeDetail is null) return;
        _quarkListCts?.Cancel();
        _quarkListCts?.Dispose();
        _quarkListCts = new CancellationTokenSource();
        var ct = _quarkListCts.Token;

        _activeNetdiskLink = null;
        _netdiskPasscodeOverride = null;
        _quarkUrl = url;
        _quarkXyeUrl = url;
        _quarkPresetPackId = null;
        _quarkTitleOverride = _activeDetail.Name;
        _quarkLastAction = "xye";
        NetdiskProviderBadgeText.Text = "夸克网盘";
        QuarkEyebrow.Text = "XyeBBS 版本解析";
        QuarkTitle.Text = _activeDetail.Name;
        QuarkStatusText.Text = "正在解析 XyeBBS 分享版本…";
        BaiduSpeedHintBar.Visibility = Visibility.Collapsed;
        NetdiskPasscodeBar.Visibility = Visibility.Collapsed;
        BtnQuarkUp.Visibility = Visibility.Collapsed;
        BtnQuarkRetry.Visibility = Visibility.Collapsed;
        QuarkListPanel.Children.Clear();
        SyncQuarkCleanupUi();
        RefreshAllNetdiskAccountsUi(fetchRemote: true);
        if (QuarkOverlay.Visibility != Visibility.Visible)
        {
            QuarkOverlay.Visibility = Visibility.Visible;
            HybridMotion.Pop(QuarkCard, QuarkOverlay);
        }

        try
        {
            var listing = await _service.ResolveXyeVersionsAsync(_activeDetail, url, ct);
            if (ct.IsCancellationRequested) return;
            // XyeBBS 单版本时直接跳过列表进入网盘目录
            if (listing.Versions.Count == 1)
            {
                var only = listing.Versions[0];
                if (TryParseNetdiskLink(only.ShareUrl, only.Label, out var onlyLink))
                {
                    await OpenNetdiskDirectoryAsync(onlyLink, url, "", null, _activeDetail.Name);
                    return;
                }
            }
            QuarkStatusText.Text = $"共 {listing.Versions.Count} 个版本，请选择进入网盘目录：";
            foreach (var v in listing.Versions)
            {
                var ver = v;
                var hasLink = TryParseNetdiskLink(ver.ShareUrl, ver.Label, out var verLink);
                var sub = hasLink ? $"{ProviderDisplayName(verLink.Kind)}版本" : "网盘版本";
                AddQuarkRow(ver.Label, sub, "打开目录", primary: false, () =>
                {
                    if (hasLink)
                        _ = OpenNetdiskDirectoryAsync(verLink, url, "", null, _activeDetail.Name);
                    else
                        ModBase.OpenWebsite(ver.ShareUrl);
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            QuarkStatusText.Text = "解析失败：" + ex.Message;
            BtnQuarkRetry.Visibility = Visibility.Visible;
        }
    }

    private Task OpenQuarkDirectoryAsync(string shareUrl, string shareId, string? xyeUrl, string path, string? presetPackId, string? titleOverride = null)
    {
        var link = TryParseNetdiskLink(shareUrl, null, out var parsed)
            ? parsed
            : new NetdiskShareLink(NetdiskProviderKind.Quark, shareUrl, shareId);
        return OpenNetdiskDirectoryAsync(link, xyeUrl, path, presetPackId, titleOverride);
    }

    private async Task OpenNetdiskDirectoryAsync(
        NetdiskShareLink link,
        string? xyeUrl,
        string path,
        string? presetPackId,
        string? titleOverride = null,
        string? passcodeOverride = null)
    {
        if (_service is null) return;
        _quarkListCts?.Cancel();
        _quarkListCts?.Dispose();
        _quarkListCts = new CancellationTokenSource();
        var ct = _quarkListCts.Token;

        var effectivePasscode = !string.IsNullOrWhiteSpace(passcodeOverride)
            ? passcodeOverride.Trim()
            : (!string.IsNullOrWhiteSpace(link.Passcode) ? link.Passcode.Trim() : null);
        var effectiveLink = !string.IsNullOrWhiteSpace(effectivePasscode) ? link.WithPasscode(effectivePasscode) : link;

        _activeNetdiskLink = effectiveLink;
        _netdiskPasscodeOverride = effectivePasscode;
        _quarkUrl = effectiveLink.CanonicalUrl;
        _quarkShareId = effectiveLink.ShareId;
        _quarkXyeUrl = xyeUrl;
        _quarkPath = path;
        _quarkPresetPackId = presetPackId;
        if (!string.IsNullOrWhiteSpace(titleOverride)) _quarkTitleOverride = titleOverride;
        _quarkLastAction = "dir";

        var isGenericFileMode = !string.IsNullOrEmpty(_netdiskSaveFolder);
        var providerName = ProviderDisplayName(effectiveLink.Kind);
        var displayTitle = !string.IsNullOrWhiteSpace(_quarkTitleOverride)
            ? _quarkTitleOverride
            : _activeDetail?.Name ?? $"{providerName}版本";
        NetdiskProviderBadgeText.Text = providerName;
        QuarkEyebrow.Text = isGenericFileMode
            ? $"{providerName}文件下载"
            : (string.IsNullOrEmpty(presetPackId) ? $"{providerName}目录" : $"预设包{providerName}直下");
        QuarkTitle.Text = displayTitle;
        QuarkStatusText.Text = string.IsNullOrEmpty(path) ? "正在读取分享根目录…" : $"正在读取 {path}…";
        BaiduSpeedHintBar.Visibility = effectiveLink.Kind == NetdiskProviderKind.Baidu ? Visibility.Visible : Visibility.Collapsed;
        NetdiskPasscodeBar.Visibility = Visibility.Collapsed;
        BtnQuarkUp.Visibility = string.IsNullOrEmpty(path) ? Visibility.Collapsed : Visibility.Visible;
        BtnQuarkRetry.Visibility = Visibility.Collapsed;
        QuarkListPanel.Children.Clear();
        SyncQuarkCleanupUi();
        RefreshAllNetdiskAccountsUi(fetchRemote: true);
        if (QuarkOverlay.Visibility != Visibility.Visible)
        {
            QuarkOverlay.Visibility = Visibility.Visible;
            HybridMotion.Pop(QuarkCard, QuarkOverlay);
        }

        try
        {
            NetdiskShareListing listing;
            if (!string.IsNullOrEmpty(presetPackId) && _library is not null)
            {
                listing = await _library.ListPresetNetdiskListingAsync(presetPackId, effectiveLink.ShareId, path, effectivePasscode, ct);
            }
            else if (_activeDetail is not null)
            {
                listing = await _service.ListNetdiskEntriesAsync(_activeDetail, effectiveLink, path, effectivePasscode, ct);
            }
            else if (_library is not null)
            {
                listing = await _library.ListNetdiskListingAsync(effectiveLink, path, effectivePasscode, ct);
            }
            else return;

            if (ct.IsCancellationRequested) return;

            var visible = isGenericFileMode
                ? listing.Entries.ToList()
                : listing.Entries.Where(e => e.Directory
                    || e.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)
                    || e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();

            var isSinglePrimary = visible.Count == 1 && !visible[0].Directory;
            if (visible.Count == 0)
            {
                QuarkStatusText.Text = isGenericFileMode
                    ? "此目录下没有可下载的文件。"
                    : "此目录下没有可导入的 .mrpack 或 .zip 整合包文件。";
            }
            else if (isSinglePrimary)
            {
                var onlySize = FormatByteSize(visible[0].Size);
                if (isGenericFileMode)
                    QuarkStatusText.Text = string.IsNullOrEmpty(onlySize)
                        ? "已定位唯一文件，点击下方按钮即可下载到目标目录。"
                        : $"已定位唯一文件（{onlySize}），点击下方按钮即可下载到目标目录。";
                else
                    QuarkStatusText.Text = string.IsNullOrEmpty(onlySize)
                        ? "已定位唯一整合包，点击下方按钮即可下载并自动导入。"
                        : $"已定位唯一整合包（{onlySize}），点击下方按钮即可下载并自动导入。";
            }
            else
            {
                QuarkStatusText.Text = isGenericFileMode
                    ? $"当前目录：{(string.IsNullOrEmpty(path) ? "/" : path)} · 共 {visible.Count} 项"
                    : $"当前目录：{(string.IsNullOrEmpty(path) ? "/" : path)} · 共 {visible.Count} 项（仅展示目录与整合包压缩文件）";
            }

            foreach (var entry in visible)
            {
                var e = entry;
                if (e.Directory)
                {
                    AddQuarkRow(e.Name, "文件夹", "进入", primary: false, () =>
                        _ = OpenNetdiskDirectoryAsync(effectiveLink, xyeUrl, e.Path, presetPackId, displayTitle, effectivePasscode));
                }
                else
                {
                    var formattedSize = FormatByteSize(e.Size);
                    var sizeText = isGenericFileMode
                        ? (string.IsNullOrEmpty(formattedSize) ? "文件" : formattedSize)
                        : (string.IsNullOrEmpty(formattedSize)
                            ? (isSinglePrimary ? "整合包压缩文件 · 可直接下载并导入" : "整合包压缩文件")
                            : (isSinglePrimary ? $"{formattedSize} · 唯一可导入整合包" : formattedSize));
                    var wikiId = _activeDetail is not null ? Math.Max(1, _activeDetail.WikiId) : 1;
                    var target = new NetdiskDownloadTarget(
                        PresetPackId: presetPackId,
                        WikiId: wikiId,
                        PackName: displayTitle,
                        Link: effectiveLink,
                        SharePath: e.Path,
                        FileName: e.Name,
                        ShareFile: e.ShareFile,
                        PasscodeOverride: effectivePasscode,
                        SaveFolder: _netdiskSaveFolder);
                    AddQuarkRow(e.Name, sizeText, isGenericFileMode ? "下载" : "下载并导入", primary: isSinglePrimary, () =>
                        _ = BeginNetdiskDownloadEntryAsync(target));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (NetdiskException nex) when (nex.ErrorKind is NetdiskErrorKind.PasscodeRequired or NetdiskErrorKind.InvalidPasscode)
        {
            if (ct.IsCancellationRequested) return;
            NetdiskPasscodeHintText.Text = nex.ErrorKind == NetdiskErrorKind.InvalidPasscode
                ? "提取码错误，请重新输入 4 位提取码："
                : "该分享需要提取码，请输入后继续浏览：";
            NetdiskPasscodeBox.Text = effectivePasscode ?? "";
            NetdiskPasscodeBar.Visibility = Visibility.Visible;
            QuarkStatusText.Text = nex.Message;
            BtnQuarkRetry.Visibility = Visibility.Collapsed;
            NetdiskPasscodeBox.Focus();
            NetdiskPasscodeBox.SelectAll();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            QuarkStatusText.Text = $"读取{providerName}目录失败：" + ex.Message;
            BtnQuarkRetry.Visibility = Visibility.Visible;
        }
    }

    private void NetdiskPasscodeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SubmitNetdiskPasscode();
        }
    }

    private void BtnNetdiskPasscodeConfirm_Click(object sender, RoutedEventArgs e) => SubmitNetdiskPasscode();

    private void SubmitNetdiskPasscode()
    {
        if (_activeNetdiskLink is null) return;
        var code = NetdiskPasscodeBox.Text.Trim();
        if (string.IsNullOrEmpty(code))
        {
            NetdiskPasscodeHintText.Text = "请先输入提取码后再确认：";
            NetdiskPasscodeBox.Focus();
            return;
        }
        var updated = _activeNetdiskLink.WithPasscode(code);
        _ = OpenNetdiskDirectoryAsync(updated, _quarkXyeUrl, _quarkPath, _quarkPresetPackId, _quarkTitleOverride, code);
    }

    private void AddQuarkRow(string title, string sub, string actionText, bool primary, Action onClick)
    {
        var row = new Border
        {
            MinHeight = primary ? 62 : 48,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(primary ? 1.5 : 1),
            Padding = primary ? new Thickness(16, 11, 14, 11) : new Thickness(14, 7, 12, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };
        row.SetResourceReference(Border.BackgroundProperty, primary ? "Browse.ChipCheckedBg" : "Browse.Raised2");
        row.SetResourceReference(Border.BorderBrushProperty, primary ? "Browse.Gold" : "Browse.Line");

        var dock = new DockPanel();
        var btn = new Button
        {
            Content = actionText,
            Style = (Style)FindResource(primary ? "Browse.PrimaryBtn" : "Browse.Btn"),
            Height = primary ? 34 : 28,
            Padding = primary ? new Thickness(16, 0, 16, 0) : new Thickness(11, 0, 11, 0),
            FontSize = primary ? 12.5 : 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        DockPanel.SetDock(btn, Dock.Right);
        dock.Children.Add(btn);

        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var t = new TextBlock
        {
            Text = title,
            FontSize = primary ? 14 : 13,
            FontWeight = primary ? FontWeights.Bold : FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ink");
        var s = new TextBlock { Text = sub, FontSize = primary ? 12 : 11, Margin = new Thickness(0, 2, 0, 0) };
        s.SetResourceReference(TextBlock.ForegroundProperty, primary ? "Browse.InkSoft" : "Browse.Muted");
        copy.Children.Add(t);
        copy.Children.Add(s);
        dock.Children.Add(copy);
        row.Child = dock;
        QuarkListPanel.Children.Add(row);
    }

    private async Task BeginNetdiskDownloadEntryAsync(NetdiskDownloadTarget target)
    {
        if (_library is null) return;
        if (_library.IsTaskBusy)
        {
            HintService.Hint("已有下载或整合包任务在进行，请稍候。", HintType.Info);
            return;
        }
        if (target.SaveFolder is null)
        {
            if (!ModFolder.ValidateSelectedFolderForVersion(out _))
                return;
            // 前置重名检测：存在同名版本时在下载前让用户改名，不重名直接跳过
            if (LauncherLibrary.HasDuplicateInstanceName(target.FileName, out var defaultName, out var suggestedName))
            {
                OpenQuarkRename(target, defaultName, suggestedName);
                return;
            }
        }
        await ContinueNetdiskDownloadAfterNameAsync(target);
    }

    private async Task ContinueNetdiskDownloadAfterNameAsync(NetdiskDownloadTarget target)
    {
        if (_library is null) return;
        if (!_library.IsNetdiskAuthorized(target.Link.Kind))
        {
            await StartNetdiskAuthFlowAsync(target.Link.Kind, target);
            return;
        }
        _keepStandaloneQuarkOverlay = true;
        try
        {
            CloseQuark();
            await ExecuteNetdiskDownloadAsync(target);
        }
        finally
        {
            _keepStandaloneQuarkOverlay = false;
            ExitStandaloneQuarkIfIdle();
        }
    }

    private async Task ExecuteNetdiskDownloadAsync(NetdiskDownloadTarget target)
    {
        if (_library is null) return;
        try
        {
            if (!string.IsNullOrEmpty(target.SaveFolder))
            {
                await _library.DownloadNetdiskFileToFolderAsync(
                    target.Link, target.SharePath, target.ShareFile,
                    target.SaveFolder, target.PasscodeOverride);
            }
            else if (!string.IsNullOrEmpty(target.PresetPackId))
                await _library.DownloadPresetNetdiskAsync(
                    target.PresetPackId, target.Link.ShareId, target.SharePath,
                    target.ShareFile, target.PasscodeOverride, target.CustomInstanceName);
            else
                await _library.InstallBrowseNetdiskAsync(
                    target.WikiId, target.PackName, target.Link, target.SharePath,
                    target.ShareFile, target.PasscodeOverride, target.CustomInstanceName);
            RefreshFromHost();
        }
        catch (QuarkOpenException qex) when (IsQuarkLimitError(qex))
        {
            ShowQuarkFallback(target.Link.CanonicalUrl, qex);
        }
        catch (NetdiskException nex) when (IsNetdiskLimitError(nex))
        {
            ShowNetdiskFallback(target.Link.Kind, target.Link.CanonicalUrl, nex);
        }
        catch (NetdiskException nex) when (nex.ErrorKind is NetdiskErrorKind.AuthRequired or NetdiskErrorKind.AuthExpired)
        {
            HintService.Hint(nex.Message, HintType.Error);
            RefreshAllNetdiskAccountsUi(fetchRemote: false);
            await StartNetdiskAuthFlowAsync(target.Link.Kind, target);
        }
        catch (Exception ex)
        {
            HintService.Hint($"{ProviderDisplayName(target.Link.Kind)}下载失败：" + ex.Message, HintType.Error);
        }
    }

    private static bool IsQuarkLimitError(QuarkOpenException ex) =>
        ex.ErrorCode is 23018 or 32003 or 32004 or 41014 or 41035
        || !string.IsNullOrWhiteSpace(ex.MemberHint)
        || !string.IsNullOrWhiteSpace(ex.VipUrl);

    private static bool IsNetdiskLimitError(NetdiskException ex) =>
        ex.ErrorKind is NetdiskErrorKind.QuotaOrSizeLimited or NetdiskErrorKind.RateLimited
        || !string.IsNullOrWhiteSpace(ex.MemberHint)
        || !string.IsNullOrWhiteSpace(ex.VipUrl);

    // --- QuarkRenameOverlay (#quark-rename) ---
    private void OpenQuarkRename(NetdiskDownloadTarget target, string defaultName, string suggestedName)
    {
        _pendingRenameTarget = target;
        QuarkRenameDesc.Text = $"游戏目录中已存在名为「{defaultName}」的版本。请在开始下载前输入新的实例名称，下载完成后将自动导入。";
        QuarkRenameBox.Text = suggestedName;
        ValidateQuarkRenameInput();
        QuarkRenameOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(QuarkRenameCard, QuarkRenameOverlay);
        QuarkRenameBox.Focus();
        QuarkRenameBox.SelectAll();
    }

    private void ValidateQuarkRenameInput()
    {
        var name = QuarkRenameBox.Text.Trim();
        var valid = LauncherLibrary.ValidateInstanceName(name, out var error);
        if (valid)
        {
            QuarkRenameError.Visibility = Visibility.Collapsed;
            BtnQuarkRenameConfirm.IsEnabled = true;
        }
        else
        {
            QuarkRenameError.Text = string.IsNullOrWhiteSpace(error) ? "实例名称无效或已存在。" : error;
            QuarkRenameError.Visibility = Visibility.Visible;
            BtnQuarkRenameConfirm.IsEnabled = false;
        }
    }

    private void QuarkRenameBox_TextChanged(object sender, TextChangedEventArgs e) => ValidateQuarkRenameInput();

    private void QuarkRenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && BtnQuarkRenameConfirm.IsEnabled)
        {
            e.Handled = true;
            ConfirmQuarkRename();
        }
    }

    private void BtnQuarkRenameConfirm_Click(object sender, RoutedEventArgs e) => ConfirmQuarkRename();

    private void ConfirmQuarkRename()
    {
        if (_pendingRenameTarget is null) return;
        var name = QuarkRenameBox.Text.Trim();
        if (!LauncherLibrary.ValidateInstanceName(name, out _))
        {
            ValidateQuarkRenameInput();
            return;
        }
        var next = _pendingRenameTarget with { CustomInstanceName = name };
        CloseQuarkRename();
        _ = ContinueNetdiskDownloadAfterNameAsync(next);
    }

    private void CloseQuarkRename()
    {
        _pendingRenameTarget = null;
        QuarkRenameOverlay.Visibility = Visibility.Collapsed;
        ExitStandaloneQuarkIfIdle();
    }

    private void BtnQuarkRenameCancel_Click(object sender, RoutedEventArgs e) => CloseQuarkRename();
    private void QuarkRenameOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseQuarkRename();

    // --- QuarkAuthOverlay (#quark-auth：统一夸克 / 123 / 百度登录浮层) ---
    private void ClearSensitiveAuthInputs()
    {
        QuarkAuthCodeBox.Text = "";
        Pan123PasswordBox.Clear();
        Pan123TokenBox.Text = "";
        BaiduCookieBox.Text = "";
        BaiduQrImage.Source = null;
    }

    private Task StartNetdiskAuthFlowAsync(NetdiskProviderKind kind, NetdiskDownloadTarget? pendingDownload) => kind switch
    {
        NetdiskProviderKind.Pan123 => StartPan123AuthFlowAsync(pendingDownload),
        NetdiskProviderKind.Baidu => StartBaiduAuthFlowAsync(pendingDownload),
        _ => StartQuarkAuthFlowAsync(pendingDownload)
    };

    private void PrepareAuthOverlayChrome(NetdiskProviderKind kind, bool showSpinner)
    {
        _activeAuthKind = kind;
        QuarkAuthPanel.Visibility = kind == NetdiskProviderKind.Quark ? Visibility.Visible : Visibility.Collapsed;
        Pan123AuthPanel.Visibility = kind == NetdiskProviderKind.Pan123 ? Visibility.Visible : Visibility.Collapsed;
        BaiduAuthPanel.Visibility = kind == NetdiskProviderKind.Baidu ? Visibility.Visible : Visibility.Collapsed;

        NetdiskAuthEyebrow.Text = kind switch
        {
            NetdiskProviderKind.Pan123 => "123PAN LOGIN",
            NetdiskProviderKind.Baidu => "BAIDU QR LOGIN",
            _ => "QUARK OAUTH"
        };
        NetdiskAuthTitle.Text = kind switch
        {
            NetdiskProviderKind.Pan123 => "登录 123 网盘",
            NetdiskProviderKind.Baidu => "扫码登录百度网盘",
            _ => "等待夸克网盘授权"
        };

        QuarkAuthSpinnerBox.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        if (showSpinner)
        {
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = RepeatBehavior.Forever };
            QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
        }
        else
        {
            QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        }

        if (QuarkAuthOverlay.Visibility != Visibility.Visible)
        {
            QuarkAuthOverlay.Visibility = Visibility.Visible;
            HybridMotion.Pop(QuarkAuthCard, QuarkAuthOverlay);
        }
    }

    private async Task StartQuarkAuthFlowAsync(NetdiskDownloadTarget? pendingDownload)
    {
        if (_library is null) return;
        CancelQuarkAuth();
        _pendingDownloadAfterAuth = pendingDownload;
        _activeAuthStart = null;
        _quarkAuthCts = new CancellationTokenSource();
        var ct = _quarkAuthCts.Token;

        QuarkAuthStatusText.Text = "正在向夸克开放平台申请授权页面…";
        QuarkAuthErrorText.Visibility = Visibility.Collapsed;
        QuarkAuthManualExpander.IsExpanded = false;
        QuarkAuthCodeBox.Text = "";
        BtnQuarkAuthReopen.IsEnabled = false;
        BtnQuarkAuthSubmitCode.IsEnabled = false;

        PrepareAuthOverlayChrome(NetdiskProviderKind.Quark, showSpinner: true);

        try
        {
            var start = await _library.BeginQuarkAuthorizeAsync(ct);
            if (ct.IsCancellationRequested) return;
            _activeAuthStart = start;
            BtnQuarkAuthReopen.IsEnabled = true;
            BtnQuarkAuthSubmitCode.IsEnabled = true;

            if (!QuarkClientLaunch.TryOpenAuthorizePage(start.PageUrl))
            {
                QuarkAuthErrorText.Text = "未能自动拉起浏览器，请点击「重新打开授权页」或在下方粘贴授权码。";
                QuarkAuthErrorText.Visibility = Visibility.Visible;
                QuarkAuthManualExpander.IsExpanded = true;
            }

            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                var remain = Math.Max(0, (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds));
                QuarkAuthStatusText.Text = $"已打开浏览器，请在页面中确认夸克授权（剩余 {remain} 秒）…";
                try
                {
                    var session = await _library.PollQuarkAuthorizeAsync(start, ct);
                    if (ct.IsCancellationRequested) return;
                    QuarkAuthErrorText.Visibility = Visibility.Collapsed;
                    if (session is not null)
                    {
                        await FinishNetdiskAuthSuccessAsync(NetdiskProviderKind.Quark);
                        return;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    QuarkAuthErrorText.Text = "检测授权状态时网络波动，正在继续重试：" + ex.Message;
                    QuarkAuthErrorText.Visibility = Visibility.Visible;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }

            if (!ct.IsCancellationRequested)
            {
                QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                QuarkAuthStatusText.Text = "等待授权超时。可点击「重新打开授权页」或展开下方粘贴授权码。";
                QuarkAuthErrorText.Text = "授权超时（3 分钟内未完成确认），未保存令牌。";
                QuarkAuthErrorText.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            QuarkAuthErrorText.Text = "授权流程中断：" + ex.Message;
            QuarkAuthErrorText.Visibility = Visibility.Visible;
        }
    }

    private Task StartPan123AuthFlowAsync(NetdiskDownloadTarget? pendingDownload)
    {
        if (_library is null) return Task.CompletedTask;
        CancelQuarkAuth();
        _pendingDownloadAfterAuth = pendingDownload;
        _quarkAuthCts = new CancellationTokenSource();

        Pan123PasswordBox.Clear();
        Pan123TokenBox.Text = "";
        ChkPan123RememberPassword.IsChecked = true;
        Pan123AuthErrorText.Visibility = Visibility.Collapsed;
        Pan123TokenExpander.IsExpanded = false;
        BtnPan123AuthSubmit.IsEnabled = true;
        BtnPan123SubmitToken.IsEnabled = true;

        PrepareAuthOverlayChrome(NetdiskProviderKind.Pan123, showSpinner: false);
        Pan123UserBox.Focus();
        return Task.CompletedTask;
    }

    private void Pan123UserBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Pan123PasswordBox.Focus();
        }
    }

    private void Pan123PasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && BtnPan123AuthSubmit.IsEnabled)
        {
            e.Handled = true;
            _ = SubmitPan123PasswordAsync();
        }
    }

    private void BtnPan123AuthSubmit_Click(object sender, RoutedEventArgs e) => _ = SubmitPan123PasswordAsync();

    private async Task SubmitPan123PasswordAsync()
    {
        if (_library is null) return;
        var user = Pan123UserBox.Text.Trim();
        var password = Pan123PasswordBox.Password;
        var remember = ChkPan123RememberPassword.IsChecked == true;
        // 读取后立刻清空 PasswordBox 明文，避免残留在界面控件内存中
        Pan123PasswordBox.Clear();

        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password))
        {
            Pan123AuthErrorText.Text = "请填写 123 网盘账号和密码。";
            Pan123AuthErrorText.Visibility = Visibility.Visible;
            return;
        }

        BtnPan123AuthSubmit.IsEnabled = false;
        BtnPan123SubmitToken.IsEnabled = false;
        Pan123AuthErrorText.Visibility = Visibility.Collapsed;
        var ct = _quarkAuthCts?.Token ?? CancellationToken.None;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(30));
            await _library.LoginPan123PasswordAsync(user, password, remember, linked.Token);
            if (ct.IsCancellationRequested) return;
            await FinishNetdiskAuthSuccessAsync(NetdiskProviderKind.Pan123);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (NetdiskException nex) when (nex.ErrorKind == NetdiskErrorKind.CaptchaRequired)
        {
            Pan123AuthErrorText.Text = "123 网盘触发了安全验证，请展开下方折叠区，在网页版登录后粘贴 authorToken 完成绑定。";
            Pan123AuthErrorText.Visibility = Visibility.Visible;
            Pan123TokenExpander.IsExpanded = true;
            BtnPan123AuthSubmit.IsEnabled = true;
            BtnPan123SubmitToken.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Pan123AuthErrorText.Text = "登录失败：" + ex.Message;
            Pan123AuthErrorText.Visibility = Visibility.Visible;
            BtnPan123AuthSubmit.IsEnabled = true;
            BtnPan123SubmitToken.IsEnabled = true;
        }
    }

    private void BtnPan123OpenWeb_Click(object sender, RoutedEventArgs e) => ModBase.OpenWebsite(Pan123WebUrl);

    private void Pan123TokenBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && BtnPan123SubmitToken.IsEnabled)
        {
            e.Handled = true;
            _ = SubmitPan123TokenAsync();
        }
    }

    private void BtnPan123SubmitToken_Click(object sender, RoutedEventArgs e) => _ = SubmitPan123TokenAsync();

    private async Task SubmitPan123TokenAsync()
    {
        if (_library is null) return;
        var token = Pan123TokenBox.Text.Trim();
        Pan123TokenBox.Text = "";
        if (string.IsNullOrEmpty(token))
        {
            Pan123AuthErrorText.Text = "请先粘贴网页版 authorToken 后再提交。";
            Pan123AuthErrorText.Visibility = Visibility.Visible;
            return;
        }

        BtnPan123AuthSubmit.IsEnabled = false;
        BtnPan123SubmitToken.IsEnabled = false;
        Pan123AuthErrorText.Visibility = Visibility.Collapsed;
        var ct = _quarkAuthCts?.Token ?? CancellationToken.None;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(30));
            await _library.LoginPan123TokenAsync(token, linked.Token);
            if (ct.IsCancellationRequested) return;
            await FinishNetdiskAuthSuccessAsync(NetdiskProviderKind.Pan123);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Pan123AuthErrorText.Text = "Token 校验失败：" + ex.Message;
            Pan123AuthErrorText.Visibility = Visibility.Visible;
            BtnPan123AuthSubmit.IsEnabled = true;
            BtnPan123SubmitToken.IsEnabled = true;
        }
    }

    private async Task StartBaiduAuthFlowAsync(NetdiskDownloadTarget? pendingDownload)
    {
        if (_library is null) return;
        CancelQuarkAuth();
        _pendingDownloadAfterAuth = pendingDownload;

        BaiduCookieBox.Text = "";
        BaiduCookieExpander.IsExpanded = false;
        BaiduAuthErrorText.Visibility = Visibility.Collapsed;
        BtnBaiduSubmitCookie.IsEnabled = true;

        PrepareAuthOverlayChrome(NetdiskProviderKind.Baidu, showSpinner: false);
        await RunBaiduQrSessionAsync();
    }

    private async Task RunBaiduQrSessionAsync()
    {
        if (_library is null) return;
        _quarkAuthCts?.Cancel();
        _quarkAuthCts?.Dispose();
        _quarkAuthCts = new CancellationTokenSource();
        var ct = _quarkAuthCts.Token;

        BaiduQrImage.Source = null;
        BaiduQrPlaceholderText.Text = "正在获取二维码…";
        BaiduQrPlaceholderText.Visibility = Visibility.Visible;
        BaiduQrStatusText.Text = "正在向百度申请登录二维码…";
        BaiduAuthErrorText.Visibility = Visibility.Collapsed;
        BtnBaiduQrRefresh.IsEnabled = false;

        try
        {
            var qr = await _library.StartBaiduQrAsync(ct);
            if (ct.IsCancellationRequested) return;
            if (!BaiduQrLoginClient.IsTrustedQrImageUrl(qr.ImageUrl))
                throw new InvalidOperationException("二维码地址未通过安全校验。");

            var bytes = await BaiduQrImageHttp.GetByteArrayAsync(qr.ImageUrl, ct);
            if (ct.IsCancellationRequested) return;
            var bmp = DecodeFrozenBitmap(bytes);
            BaiduQrImage.Source = bmp;
            BaiduQrPlaceholderText.Visibility = Visibility.Collapsed;
            BaiduQrStatusText.Text = "请使用百度 App 或百度网盘 App 扫描二维码";
            BtnBaiduQrRefresh.IsEnabled = true;

            while (!ct.IsCancellationRequested)
            {
                BaiduQrPollResult poll;
                try
                {
                    poll = await _library.PollBaiduQrAsync(qr, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    BaiduAuthErrorText.Text = "检查扫码状态时网络波动，正在继续重试：" + ex.Message;
                    BaiduAuthErrorText.Visibility = Visibility.Visible;
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }

                if (ct.IsCancellationRequested) return;
                BaiduAuthErrorText.Visibility = Visibility.Collapsed;

                switch (poll.State)
                {
                    case BaiduQrPollState.Waiting:
                        BaiduQrStatusText.Text = "待扫码：请使用百度 App 或百度网盘 App 扫描上方二维码";
                        await Task.Delay(TimeSpan.FromMilliseconds(1500), ct);
                        break;
                    case BaiduQrPollState.Scanned:
                        BaiduQrStatusText.Text = "已扫码，请在百度 App 中确认登录…";
                        await Task.Delay(TimeSpan.FromMilliseconds(1200), ct);
                        break;
                    case BaiduQrPollState.Confirmed:
                        BaiduQrStatusText.Text = "已确认，正在完成登录并读取账号信息…";
                        BtnBaiduQrRefresh.IsEnabled = false;
                        await _library.CompleteBaiduQrAsync(poll, ct);
                        if (ct.IsCancellationRequested) return;
                        await FinishNetdiskAuthSuccessAsync(NetdiskProviderKind.Baidu);
                        return;
                    case BaiduQrPollState.Expired:
                        BaiduQrStatusText.Text = "二维码已过期，请点击「刷新二维码」重新获取。";
                        BaiduQrPlaceholderText.Text = "二维码已过期";
                        BaiduQrPlaceholderText.Visibility = Visibility.Visible;
                        BaiduQrImage.Source = null;
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            BaiduQrImage.Source = null;
            BaiduQrPlaceholderText.Text = "二维码加载失败";
            BaiduQrPlaceholderText.Visibility = Visibility.Visible;
            BaiduQrStatusText.Text = "未能获取百度二维码，可点击刷新或展开下方手动粘贴 Cookie。";
            BaiduAuthErrorText.Text = ex.Message;
            BaiduAuthErrorText.Visibility = Visibility.Visible;
            BtnBaiduQrRefresh.IsEnabled = true;
        }
    }

    private static BitmapImage DecodeFrozenBitmap(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void BtnBaiduQrRefresh_Click(object sender, RoutedEventArgs e) => _ = RunBaiduQrSessionAsync();

    private void BaiduCookieBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && BtnBaiduSubmitCookie.IsEnabled)
        {
            e.Handled = true;
            _ = SubmitBaiduCookieAsync();
        }
    }

    private void BtnBaiduSubmitCookie_Click(object sender, RoutedEventArgs e) => _ = SubmitBaiduCookieAsync();

    private async Task SubmitBaiduCookieAsync()
    {
        if (_library is null) return;
        var cookie = BaiduCookieBox.Text.Trim();
        BaiduCookieBox.Text = "";
        if (string.IsNullOrEmpty(cookie))
        {
            BaiduAuthErrorText.Text = "请先粘贴包含 BDUSS 的百度网盘 Cookie。";
            BaiduAuthErrorText.Visibility = Visibility.Visible;
            return;
        }

        BtnBaiduSubmitCookie.IsEnabled = false;
        BaiduAuthErrorText.Visibility = Visibility.Collapsed;
        BaiduQrStatusText.Text = "正在验证 Cookie 并读取账号信息…";
        var ct = _quarkAuthCts?.Token ?? CancellationToken.None;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(30));
            await _library.LoginBaiduCookieAsync(cookie, linked.Token);
            if (ct.IsCancellationRequested) return;
            await FinishNetdiskAuthSuccessAsync(NetdiskProviderKind.Baidu);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BaiduAuthErrorText.Text = "Cookie 无效或已失效：" + ex.Message;
            BaiduAuthErrorText.Visibility = Visibility.Visible;
            BtnBaiduSubmitCookie.IsEnabled = true;
        }
    }

    private async Task FinishNetdiskAuthSuccessAsync(NetdiskProviderKind kind)
    {
        var next = _pendingDownloadAfterAuth;
        var name = ProviderDisplayName(kind);
        StopQuarkAuthOverlayOnly();
        RefreshAllNetdiskAccountsUi(fetchRemote: true);
        HintService.Hint(next is not null ? $"{name}登录成功，正在开始下载整合包…" : $"{name}已登录。", HintType.Success);
        if (next is not null)
        {
            _keepStandaloneQuarkOverlay = true;
            try
            {
                CloseQuark();
                await ExecuteNetdiskDownloadAsync(next);
            }
            finally
            {
                _keepStandaloneQuarkOverlay = false;
                ExitStandaloneQuarkIfIdle();
            }
            return;
        }
        if (QuarkOverlay.Visibility == Visibility.Visible && _activeNetdiskLink?.Kind == kind && BtnQuarkRetry.Visibility == Visibility.Visible)
        {
            _ = OpenNetdiskDirectoryAsync(_activeNetdiskLink, _quarkXyeUrl, _quarkPath, _quarkPresetPackId, _quarkTitleOverride, _netdiskPasscodeOverride);
        }
    }

    private void StopQuarkAuthOverlayOnly()
    {
        _quarkAuthCts?.Cancel();
        _quarkAuthCts?.Dispose();
        _quarkAuthCts = null;
        _activeAuthStart = null;
        _pendingDownloadAfterAuth = null;
        ClearSensitiveAuthInputs();
        QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        QuarkAuthOverlay.Visibility = Visibility.Collapsed;
        ExitStandaloneQuarkIfIdle();
    }

    private void CancelQuarkAuth() => StopQuarkAuthOverlayOnly();

    private void BtnQuarkAuthReopen_Click(object sender, RoutedEventArgs e)
    {
        if (_activeAuthStart is null) return;
        if (QuarkClientLaunch.TryOpenAuthorizePage(_activeAuthStart.PageUrl))
            QuarkAuthErrorText.Visibility = Visibility.Collapsed;
        else
        {
            QuarkAuthErrorText.Text = "无法打开浏览器授权页，请检查默认浏览器设置。";
            QuarkAuthErrorText.Visibility = Visibility.Visible;
        }
    }

    private void BtnQuarkAuthCancel_Click(object sender, RoutedEventArgs e) => CancelQuarkAuth();

    private void QuarkAuthCodeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && BtnQuarkAuthSubmitCode.IsEnabled)
        {
            e.Handled = true;
            _ = SubmitQuarkManualCodeAsync();
        }
    }

    private void BtnQuarkAuthSubmitCode_Click(object sender, RoutedEventArgs e) => _ = SubmitQuarkManualCodeAsync();

    private async Task SubmitQuarkManualCodeAsync()
    {
        if (_library is null || _activeAuthStart is null) return;
        var code = QuarkAuthCodeBox.Text.Trim();
        QuarkAuthCodeBox.Text = "";
        if (string.IsNullOrEmpty(code))
        {
            QuarkAuthErrorText.Text = "请先粘贴授权码后再提交。";
            QuarkAuthErrorText.Visibility = Visibility.Visible;
            return;
        }
        BtnQuarkAuthSubmitCode.IsEnabled = false;
        QuarkAuthErrorText.Visibility = Visibility.Collapsed;
        QuarkAuthStatusText.Text = "正在校验授权码并绑定账号…";
        var ct = _quarkAuthCts?.Token ?? CancellationToken.None;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(30));
            await _library.CompleteQuarkAuthCodeAsync(_activeAuthStart, code, linked.Token);
            if (ct.IsCancellationRequested) return;
            await FinishNetdiskAuthSuccessAsync(NetdiskProviderKind.Quark);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            QuarkAuthErrorText.Text = "授权码无效或已过期：" + ex.Message;
            QuarkAuthErrorText.Visibility = Visibility.Visible;
            BtnQuarkAuthSubmitCode.IsEnabled = true;
        }
    }

    // --- QuarkFallbackOverlay (#quark-fallback) ---
    private void ShowQuarkFallback(string shareUrl, QuarkOpenException ex)
    {
        var title = ex.ErrorCode switch
        {
            23018 or 32004 => "单文件超出当前下载限制",
            32003 => "夸克网盘空间不足",
            41014 or 41035 => "夸克转存数量受限",
            _ => "夸克网盘下载受限"
        };
        ShowNetdiskFallbackCore(NetdiskProviderKind.Quark, shareUrl, title, ex.Message, ex.MemberHint, ex.VipUrl);
    }

    private void ShowNetdiskFallback(NetdiskProviderKind kind, string shareUrl, NetdiskException ex)
    {
        var name = ProviderDisplayName(kind);
        var title = ex.ErrorKind switch
        {
            NetdiskErrorKind.QuotaOrSizeLimited => $"{name}空间或单文件受限",
            NetdiskErrorKind.RateLimited => $"{name}请求触发限流",
            _ => $"{name}下载受限"
        };
        ShowNetdiskFallbackCore(kind, shareUrl, title, ex.Message, ex.MemberHint, ex.VipUrl);
    }

    private void ShowNetdiskFallbackCore(
        NetdiskProviderKind kind,
        string shareUrl,
        string title,
        string message,
        string? memberHint,
        string? vipUrl)
    {
        _fallbackKind = kind;
        _fallbackShareUrl = shareUrl;
        _fallbackVipUrl = IsSafeProviderVipUrl(kind, vipUrl) ? vipUrl! : "";

        var name = ProviderDisplayName(kind);
        QuarkFallbackEyebrow.Text = kind switch
        {
            NetdiskProviderKind.Pan123 => "123PAN DOWNLOAD LIMIT",
            NetdiskProviderKind.Baidu => "BAIDU DOWNLOAD LIMIT",
            _ => "QUARK DOWNLOAD LIMIT"
        };
        QuarkFallbackTitle.Text = title;
        QuarkFallbackMessage.Text = message;
        QuarkFallbackDesc.Text = kind == NetdiskProviderKind.Quark
            ? "你可以直接改用夸克客户端下载该分享，再一键导入本地整合包："
            : $"你可以直接改用浏览器或{name}客户端下载该分享，再一键导入本地整合包：";
        BtnQuarkFallbackVip.Content = $"查看{ProviderShortTag(kind)}权益 ↗";
        BtnQuarkFallbackClient.Content = kind == NetdiskProviderKind.Quark
            ? "用夸克客户端打开分享"
            : $"在浏览器打开{ProviderShortTag(kind)}分享";

        if (!string.IsNullOrWhiteSpace(memberHint))
        {
            QuarkFallbackMemberHint.Text = memberHint;
            QuarkFallbackMemberHint.Visibility = Visibility.Visible;
        }
        else
        {
            QuarkFallbackMemberHint.Visibility = Visibility.Collapsed;
        }

        BtnQuarkFallbackVip.Visibility = string.IsNullOrEmpty(_fallbackVipUrl) ? Visibility.Collapsed : Visibility.Visible;
        QuarkFallbackOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(QuarkFallbackCard, QuarkFallbackOverlay);
    }

    private static bool IsSafeProviderVipUrl(NetdiskProviderKind kind, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        return kind switch
        {
            NetdiskProviderKind.Quark => uri.Host.Equals("quark.cn", StringComparison.OrdinalIgnoreCase)
                                         || uri.Host.EndsWith(".quark.cn", StringComparison.OrdinalIgnoreCase),
            NetdiskProviderKind.Pan123 => uri.Host.Equals("123pan.com", StringComparison.OrdinalIgnoreCase)
                                          || uri.Host.EndsWith(".123pan.com", StringComparison.OrdinalIgnoreCase)
                                          || uri.Host.Equals("123pan.cn", StringComparison.OrdinalIgnoreCase)
                                          || uri.Host.EndsWith(".123pan.cn", StringComparison.OrdinalIgnoreCase),
            NetdiskProviderKind.Baidu => uri.Host.Equals("baidu.com", StringComparison.OrdinalIgnoreCase)
                                         || uri.Host.EndsWith(".baidu.com", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private void BtnQuarkFallbackClient_Click(object sender, RoutedEventArgs e)
    {
        var url = _fallbackShareUrl;
        var kind = _fallbackKind;
        CloseQuarkFallback();
        if (string.IsNullOrWhiteSpace(url)) return;
        if (kind == NetdiskProviderKind.Quark && (QuarkClientLaunch.TryOpenDriveShare(url) || QuarkClientLaunch.TryOpenShare(url)))
            return;
        ModBase.OpenWebsite(url);
    }

    private void BtnQuarkFallbackImport_Click(object sender, RoutedEventArgs e)
    {
        CloseQuarkFallback();
        ModModpack.ModpackInstall();
    }

    private void BtnQuarkFallbackVip_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_fallbackVipUrl))
            ModBase.OpenWebsite(_fallbackVipUrl);
    }

    private void CloseQuarkFallback()
    {
        QuarkFallbackOverlay.Visibility = Visibility.Collapsed;
        ExitStandaloneQuarkIfIdle();
    }
    private void BtnCloseQuarkFallback_Click(object sender, RoutedEventArgs e) => CloseQuarkFallback();
    private void QuarkFallbackOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseQuarkFallback();

    private void BtnQuarkUp_Click(object sender, RoutedEventArgs e)
    {
        if (_activeNetdiskLink is null) return;
        var trimmed = _quarkPath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        var parent = idx > 0 ? trimmed[..idx] : "";
        _ = OpenNetdiskDirectoryAsync(_activeNetdiskLink, _quarkXyeUrl, parent, _quarkPresetPackId, _quarkTitleOverride, _netdiskPasscodeOverride);
    }

    private void BtnQuarkRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_quarkLastAction == "xye") _ = OpenXyeVersionsAsync(_quarkUrl);
        else if (_activeNetdiskLink is not null)
            _ = OpenNetdiskDirectoryAsync(_activeNetdiskLink, _quarkXyeUrl, _quarkPath, _quarkPresetPackId, _quarkTitleOverride, _netdiskPasscodeOverride);
    }

    private void BtnQuarkOpenWeb_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_quarkUrl)) ModBase.OpenWebsite(_quarkUrl);
    }

    private void CloseQuark()
    {
        _quarkListCts?.Cancel();
        NetdiskPasscodeBox.Text = "";
        NetdiskPasscodeBar.Visibility = Visibility.Collapsed;
        QuarkOverlay.Visibility = Visibility.Collapsed;
        ExitStandaloneQuarkIfIdle();
    }

    private void BtnCloseQuark_Click(object sender, RoutedEventArgs e) => CloseQuark();
    private void QuarkOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseQuark();

    // --- ServicesOverlay (#services) ---
    private void BtnServices_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        ServicesCatalogBox.Text = string.Join(Environment.NewLine, _library.CatalogUrls);
        ServicesQuarkUrlBox.Text = _library.QuarkServiceUrl;
        ServicesCatalogSourceStatus.Text = string.IsNullOrWhiteSpace(_library.CatalogSource)
            ? "上次成功源：尚未拉取"
            : "上次成功源：" + _library.CatalogSource;
        SyncQuarkCleanupUi();
        RefreshAllNetdiskAccountsUi(fetchRemote: true);
        ValidateServicesInputs();
        ServicesOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(ServicesCard, ServicesOverlay);
    }

    private void ServicesInput_TextChanged(object sender, TextChangedEventArgs e) => ValidateServicesInputs();

    private void BtnUseDefaultCatalog_Click(object sender, RoutedEventArgs e)
    {
        ServicesCatalogBox.Text = "";
        ValidateServicesInputs();
    }

    private void ValidateServicesInputs()
    {
        var lines = ServicesCatalogBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        if (lines.Length == 0)
        {
            ServicesDefaultStatus.Text = "当前启用默认 Gitee 预设目录源";
            ServicesDefaultStatus.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ok");
        }
        else
        {
            ServicesDefaultStatus.Text = $"已填写 {lines.Length} 个自定义目录源（覆盖默认源）";
            ServicesDefaultStatus.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        }

        var errors = new List<string>();
        var warns = new List<string>();
        if (lines.Length > 8) errors.Add("目录源最多支持 8 行。");
        foreach (var line in lines) CheckUrlSafety(line, "目录源", errors, warns);

        var quark = ServicesQuarkUrlBox.Text.Trim();
        if (quark.Length > 0) CheckUrlSafety(quark, "夸克解析服务", errors, warns);

        if (errors.Count > 0)
        {
            ServicesUrlWarning.Text = "输入有误：" + string.Join("；", errors);
            ServicesUrlWarning.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Danger");
            ServicesUrlWarning.Visibility = Visibility.Visible;
            BtnSaveServices.IsEnabled = false;
        }
        else if (warns.Count > 0)
        {
            ServicesUrlWarning.Text = "安全提示：" + string.Join("；", warns);
            ServicesUrlWarning.SetResourceReference(TextBlock.ForegroundProperty, "Browse.UrlWarn");
            ServicesUrlWarning.Visibility = Visibility.Visible;
            BtnSaveServices.IsEnabled = true;
        }
        else
        {
            ServicesUrlWarning.Visibility = Visibility.Collapsed;
            BtnSaveServices.IsEnabled = true;
        }
    }

    private static void CheckUrlSafety(string raw, string label, List<string> errors, List<string> warns)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            errors.Add($"{label}地址必须以 http:// 或 https:// 开头");
            return;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errors.Add($"{label}地址不能包含用户名或密码");
            return;
        }
        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            errors.Add($"{label}地址不能包含 # 片段");
            return;
        }
        if (uri.Scheme == "http" && !(uri.IsLoopback || uri.Host is "localhost" or "127.0.0.1" or "::1"))
            warns.Add($"{label}使用了未加密 HTTP，请确认信任该来源");
    }

    private async void BtnSaveServices_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _form is null) return;
        var urls = ServicesCatalogBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        try
        {
            await _library.SaveServicesConfigAsync(urls, ServicesQuarkUrlBox.Text.Trim(), _form);
            ServicesOverlay.Visibility = Visibility.Collapsed;
            RefreshFromHost();
        }
        catch (Exception ex)
        {
            HintService.Hint("保存服务配置失败：" + ex.Message, HintType.Error);
        }
    }

    private void BtnCloseServices_Click(object sender, RoutedEventArgs e) => ServicesOverlay.Visibility = Visibility.Collapsed;
    private void ServicesOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => ServicesOverlay.Visibility = Visibility.Collapsed;
}
