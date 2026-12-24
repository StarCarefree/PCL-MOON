using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PCL.Core.Minecraft.Launcher;
using PCL.Core.UI;

namespace PCL;

public partial class HybridBrowseView
{
    private const string QuarkDriveWebUrl = "https://pan.quark.cn/list#/list/all";

    private sealed record QuarkDownloadTarget(
        string? PresetPackId,
        int WikiId,
        string PackName,
        string ShareUrl,
        string ShareId,
        string SharePath,
        string FileName,
        QuarkShareFile? ShareFile,
        string? CustomInstanceName = null);

    private BrowseItem? _activeDetail;
    private bool _detailMarkdownLoaded;
    private CancellationTokenSource? _detailCts;

    private string _quarkUrl = "";
    private string _quarkShareId = "";
    private string _quarkPath = "";
    private string? _quarkXyeUrl;
    private string? _quarkPresetPackId;
    private string _quarkTitleOverride = "";
    private string _quarkLastAction = "";
    private CancellationTokenSource? _quarkListCts;
    private CancellationTokenSource? _quarkAccountCts;
    private CancellationTokenSource? _quarkAuthCts;
    private QuarkAuthorizeStart? _activeAuthStart;
    private QuarkDownloadTarget? _pendingRenameTarget;
    private QuarkDownloadTarget? _pendingDownloadAfterAuth;
    private string _fallbackShareUrl = "";
    private string _fallbackVipUrl = "";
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
            _ when item.Source == "mcl" => "此条目为 PCL-MOON 预设整合包，可直接点击「在启动器中查看」安装/更新，或通过下方 Gitee/夸克链接获取。",
            _ when item.Source == "mcmod" => "优先从下方「选择版本并下载」转入关联的 CurseForge / Modrinth 原生版本列表；也可通过作者/夸克/XyeBBS 链接下载后手动导入。",
            _ => "点击「选择版本并下载」将转入启动器原生版本列表，下载后可自动创建并选择实例。"
        };

        // 外部与作者链接（含预设包夸克/Gitee 链接）
        DetailLinksPanel.Children.Clear();
        if (item.Source == "mcl" && item.PackDef is { } packDef)
        {
            if (!string.IsNullOrWhiteSpace(packDef.DownloadUrl))
                AddDetailLinkButton("Gitee 下载 ↗", () => ModBase.OpenWebsite(packDef.DownloadUrl));
            if (!string.IsNullOrWhiteSpace(packDef.ShareUrl))
                AddDetailLinkButton("夸克网盘", () => _ = OpenQuarkDirectoryAsync(packDef.ShareUrl, ExtractQuarkShareId(packDef.ShareUrl), null, "", packDef.Id, packDef.Name));
        }
        foreach (var link in item.Links)
        {
            var url = link.Url;
            var label = string.IsNullOrWhiteSpace(link.Name) ? "外部链接" : link.Name;
            var isXye = item.ResourceType == "modpack" && XyeBbsCatalog.TryParse(url, out _);
            var isQuark = item.ResourceType == "modpack" && QuarkClientLaunch.IsShareUrl(url);
            AddDetailLinkButton(isXye ? $"{label} · 直下" : isQuark ? $"{label} · 夸克" : $"{label} ↗", () =>
            {
                if (isXye) _ = OpenXyeVersionsAsync(url);
                else if (isQuark) _ = OpenQuarkDirectoryAsync(url, ExtractQuarkShareId(url), null, "", null, item.Name);
                else ModBase.OpenWebsite(url);
            });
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

    private void AddDetailLinkButton(string label, Action onClick)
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

    private static string FormatAccountInfo(QuarkAccountInfo info)
    {
        var parts = new List<string>(3);
        parts.Add(string.IsNullOrWhiteSpace(info.Nickname) ? "夸克用户" : info.Nickname.Trim());
        parts.Add(string.IsNullOrWhiteSpace(info.DisplayVipType) ? (info.IsVip ? "超级会员" : "普通用户") : info.DisplayVipType);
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
            var cloudDelete = LauncherLibrary.QuarkCloudDeleteSupported;
            var label = cloudDelete
                ? "下载并导入成功后自动删除网盘转存文件（取消勾选则保留）"
                : "下载并导入成功后删除本地缓存包（取消勾选则保留）";
            ChkQuarkAutoDelete.Content = label;
            ChkServicesQuarkAutoDelete.Content = label;
            ChkQuarkAutoDelete.IsChecked = LauncherLibrary.DeleteQuarkSavedAfterDownload;
            ChkServicesQuarkAutoDelete.IsChecked = LauncherLibrary.DeleteQuarkSavedAfterDownload;

            const string noCloudHint = "网盘 PCL-MOON 复用已有文件不重复转存（开放平台暂不支持代删云端文件）";
            if (cloudDelete)
            {
                QuarkCleanupHintText.Visibility = Visibility.Collapsed;
                BtnQuarkOpenDrive.Visibility = Visibility.Collapsed;
                ServicesQuarkCleanupHintRow.Visibility = Visibility.Collapsed;
            }
            else
            {
                QuarkCleanupHintText.Text = noCloudHint;
                QuarkCleanupHintText.Visibility = Visibility.Visible;
                BtnQuarkOpenDrive.Visibility = Visibility.Visible;
                ServicesQuarkCleanupHintText.Text = noCloudHint;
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
        LauncherLibrary.DeleteQuarkSavedAfterDownload = ChkQuarkAutoDelete.IsChecked == true;
        SyncQuarkCleanupUi();
    }

    private void ChkServicesQuarkAutoDelete_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressQuarkCleanupEvent || _suppressEvents || ChkQuarkAutoDelete is null || ChkServicesQuarkAutoDelete is null) return;
        LauncherLibrary.DeleteQuarkSavedAfterDownload = ChkServicesQuarkAutoDelete.IsChecked == true;
        SyncQuarkCleanupUi();
    }

    private void BtnQuarkOpenDrive_Click(object sender, RoutedEventArgs e) => ModBase.OpenWebsite(QuarkDriveWebUrl);

    private void RefreshQuarkAccountUi(bool fetchRemote)
    {
        if (_library is null) return;
        var authorized = _library.IsQuarkAuthorized;
        if (!authorized)
        {
            _quarkAccountCts?.Cancel();
            QuarkAccountDot.SetResourceReference(Border.BackgroundProperty, "Browse.Faint");
            ServicesQuarkDot.SetResourceReference(Border.BackgroundProperty, "Browse.Faint");
            QuarkAccountStatusText.Text = "夸克网盘：未授权 · 授权后可直接下载选中的整合包";
            ServicesQuarkAuthStatus.Text = "未授权 · 授权后可直接下载选中的整合包";
            BtnQuarkOverlayAuth.Visibility = Visibility.Visible;
            BtnQuarkOverlaySwitch.Visibility = Visibility.Collapsed;
            BtnAuthorizeQuark.Visibility = Visibility.Visible;
            BtnRevokeQuark.Visibility = Visibility.Collapsed;
            return;
        }

        QuarkAccountDot.SetResourceReference(Border.BackgroundProperty, "Browse.Ok");
        ServicesQuarkDot.SetResourceReference(Border.BackgroundProperty, "Browse.Ok");
        BtnQuarkOverlayAuth.Visibility = Visibility.Collapsed;
        BtnQuarkOverlaySwitch.Visibility = Visibility.Visible;
        BtnAuthorizeQuark.Visibility = Visibility.Collapsed;
        BtnRevokeQuark.Visibility = Visibility.Visible;

        var cached = _library.GetCachedQuarkAccountInfo();
        var text = cached is not null ? FormatAccountInfo(cached) : "已授权 · 正在读取账号信息…";
        QuarkAccountStatusText.Text = text;
        ServicesQuarkAuthStatus.Text = text;

        if (!fetchRemote) return;
        _quarkAccountCts?.Cancel();
        _quarkAccountCts?.Dispose();
        _quarkAccountCts = new CancellationTokenSource();
        var ct = _quarkAccountCts.Token;
        _ = FetchQuarkAccountAsync(cached is not null, ct);
    }

    private async Task FetchQuarkAccountAsync(bool hadCached, CancellationToken ct)
    {
        if (_library is null) return;
        try
        {
            var info = await _library.GetQuarkAccountInfoAsync(ct);
            if (ct.IsCancellationRequested || _library is null) return;
            if (!_library.IsQuarkAuthorized)
            {
                RefreshQuarkAccountUi(fetchRemote: false);
                return;
            }
            if (info is not null)
            {
                var summary = FormatAccountInfo(info);
                QuarkAccountStatusText.Text = summary;
                ServicesQuarkAuthStatus.Text = summary;
            }
            else if (!hadCached)
            {
                QuarkAccountStatusText.Text = "已授权";
                ServicesQuarkAuthStatus.Text = "已授权";
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (ct.IsCancellationRequested) return;
            if (!hadCached && _library?.IsQuarkAuthorized == true)
            {
                QuarkAccountStatusText.Text = "已授权（暂未获取到账号详情）";
                ServicesQuarkAuthStatus.Text = "已授权（暂未获取到账号详情）";
            }
        }
    }

    private void BtnQuarkOverlayAuth_Click(object sender, RoutedEventArgs e)
        => _ = StartQuarkAuthFlowAsync(pendingDownload: null);

    private void BtnQuarkOverlaySwitch_Click(object sender, RoutedEventArgs e)
        => _ = HandleQuarkSwitchOrRevokeAsync();

    private void BtnRevokeQuark_Click(object sender, RoutedEventArgs e)
        => _ = HandleQuarkSwitchOrRevokeAsync();

    private async Task HandleQuarkSwitchOrRevokeAsync()
    {
        if (_library is null) return;
        var choice = ModMain.MyMsgBox(
            "解绑后将撤销当前夸克网盘授权并清除本地凭证。你也可以直接切换到另一个夸克账号。",
            "解绑或切换夸克账号",
            "切换账号",
            "仅解绑",
            "取消");
        if (choice is not (1 or 2)) return;

        BtnQuarkOverlaySwitch.IsEnabled = false;
        BtnRevokeQuark.IsEnabled = false;
        try
        {
            await _library.RevokeQuarkAsync();
            RefreshQuarkAccountUi(fetchRemote: false);
            HintService.Hint(choice == 1 ? "已解绑原账号，请在新页面授权目标账号。" : "已解绑夸克网盘账号。", HintType.Success);
            if (choice == 1)
                await StartQuarkAuthFlowAsync(pendingDownload: null);
        }
        catch (Exception ex)
        {
            HintService.Hint("解绑夸克账号失败：" + ex.Message, HintType.Error);
            RefreshQuarkAccountUi(fetchRemote: false);
        }
        finally
        {
            BtnQuarkOverlaySwitch.IsEnabled = true;
            BtnRevokeQuark.IsEnabled = true;
        }
    }

    // --- QuarkOverlay (#quark-download) ---
    private async Task OpenXyeVersionsAsync(string url)
    {
        if (_service is null || _activeDetail is null) return;
        _quarkListCts?.Cancel();
        _quarkListCts?.Dispose();
        _quarkListCts = new CancellationTokenSource();
        var ct = _quarkListCts.Token;

        _quarkUrl = url;
        _quarkXyeUrl = url;
        _quarkPresetPackId = null;
        _quarkTitleOverride = _activeDetail.Name;
        _quarkLastAction = "xye";
        QuarkEyebrow.Text = "XyeBBS 版本解析";
        QuarkTitle.Text = _activeDetail.Name;
        QuarkStatusText.Text = "正在解析 XyeBBS 分享版本…";
        BtnQuarkUp.Visibility = Visibility.Collapsed;
        BtnQuarkRetry.Visibility = Visibility.Collapsed;
        QuarkListPanel.Children.Clear();
        SyncQuarkCleanupUi();
        RefreshQuarkAccountUi(fetchRemote: true);
        if (QuarkOverlay.Visibility != Visibility.Visible)
        {
            QuarkOverlay.Visibility = Visibility.Visible;
            HybridMotion.Pop(QuarkCard, QuarkOverlay);
        }

        try
        {
            var listing = await _service.ResolveXyeVersionsAsync(_activeDetail, url, ct);
            if (ct.IsCancellationRequested) return;
            // XyeBBS 单版本时直接跳过列表进入夸克目录
            if (listing.Versions.Count == 1)
            {
                var only = listing.Versions[0];
                var sid = ExtractQuarkShareId(only.ShareUrl);
                if (!string.IsNullOrEmpty(sid))
                {
                    await OpenQuarkDirectoryAsync(only.ShareUrl, sid, url, "", null, _activeDetail.Name);
                    return;
                }
            }
            QuarkStatusText.Text = $"共 {listing.Versions.Count} 个版本，请选择进入夸克目录：";
            foreach (var v in listing.Versions)
            {
                var ver = v;
                var sid = ExtractQuarkShareId(ver.ShareUrl);
                AddQuarkRow(ver.Label, "夸克网盘版本", "打开目录", primary: false, () =>
                    _ = OpenQuarkDirectoryAsync(ver.ShareUrl, sid, url, "", null, _activeDetail.Name));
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

    private async Task OpenQuarkDirectoryAsync(string shareUrl, string shareId, string? xyeUrl, string path, string? presetPackId, string? titleOverride = null)
    {
        if (_service is null) return;
        _quarkListCts?.Cancel();
        _quarkListCts?.Dispose();
        _quarkListCts = new CancellationTokenSource();
        var ct = _quarkListCts.Token;

        _quarkUrl = shareUrl;
        _quarkShareId = shareId;
        _quarkXyeUrl = xyeUrl;
        _quarkPath = path;
        _quarkPresetPackId = presetPackId;
        if (!string.IsNullOrWhiteSpace(titleOverride)) _quarkTitleOverride = titleOverride;
        _quarkLastAction = "dir";

        var displayTitle = !string.IsNullOrWhiteSpace(_quarkTitleOverride)
            ? _quarkTitleOverride
            : _activeDetail?.Name ?? "夸克网盘版本";
        QuarkEyebrow.Text = string.IsNullOrEmpty(presetPackId) ? "夸克网盘目录" : "预设包夸克直下";
        QuarkTitle.Text = displayTitle;
        QuarkStatusText.Text = string.IsNullOrEmpty(path) ? "正在读取分享根目录…" : $"正在读取 {path}…";
        BtnQuarkUp.Visibility = string.IsNullOrEmpty(path) ? Visibility.Collapsed : Visibility.Visible;
        BtnQuarkRetry.Visibility = Visibility.Collapsed;
        QuarkListPanel.Children.Clear();
        SyncQuarkCleanupUi();
        RefreshQuarkAccountUi(fetchRemote: true);
        if (QuarkOverlay.Visibility != Visibility.Visible)
        {
            QuarkOverlay.Visibility = Visibility.Visible;
            HybridMotion.Pop(QuarkCard, QuarkOverlay);
        }

        try
        {
            QuarkShareListing listing;
            if (!string.IsNullOrEmpty(presetPackId) && _library is not null)
            {
                listing = await _library.ListPresetQuarkListingAsync(presetPackId, shareId, path, ct);
            }
            else if (_activeDetail is not null)
            {
                var (_, resolvedListing) = await _service.ListQuarkEntriesAsync(_activeDetail, shareId, xyeUrl, path, ct);
                listing = resolvedListing;
            }
            else return;

            if (ct.IsCancellationRequested) return;

            // 严格过滤仅展示目录与 .mrpack / .zip
            var visible = listing.Entries.Where(e => e.Directory
                || e.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)
                || e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();

            var isSinglePrimary = visible.Count == 1 && !visible[0].Directory;
            if (visible.Count == 0)
            {
                QuarkStatusText.Text = "此目录下没有可导入的 .mrpack 或 .zip 整合包文件。";
            }
            else if (isSinglePrimary)
            {
                var onlySize = FormatByteSize(visible[0].Size);
                QuarkStatusText.Text = string.IsNullOrEmpty(onlySize)
                    ? "已定位唯一整合包，点击下方按钮即可下载并自动导入。"
                    : $"已定位唯一整合包（{onlySize}），点击下方按钮即可下载并自动导入。";
            }
            else
            {
                QuarkStatusText.Text = $"当前目录：{(string.IsNullOrEmpty(path) ? "/" : path)} · 共 {visible.Count} 项（仅展示目录与整合包压缩文件）";
            }

            foreach (var entry in visible)
            {
                var e = entry;
                if (e.Directory)
                {
                    AddQuarkRow(e.Name, "文件夹", "进入", primary: false, () =>
                        _ = OpenQuarkDirectoryAsync(shareUrl, shareId, xyeUrl, e.Path, presetPackId, displayTitle));
                }
                else
                {
                    var formattedSize = FormatByteSize(e.Size);
                    var sizeText = string.IsNullOrEmpty(formattedSize)
                        ? (isSinglePrimary ? "整合包压缩文件 · 可直接下载并导入" : "整合包压缩文件")
                        : (isSinglePrimary ? $"{formattedSize} · 唯一可导入整合包" : formattedSize);
                    var wikiId = _activeDetail is not null ? Math.Max(1, _activeDetail.WikiId) : 1;
                    var target = new QuarkDownloadTarget(
                        PresetPackId: presetPackId,
                        WikiId: wikiId,
                        PackName: displayTitle,
                        ShareUrl: shareUrl,
                        ShareId: shareId,
                        SharePath: e.Path,
                        FileName: e.Name,
                        ShareFile: e.ShareFile);
                    AddQuarkRow(e.Name, sizeText, "下载并导入", primary: isSinglePrimary, () =>
                        _ = BeginQuarkDownloadEntryAsync(target));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            QuarkStatusText.Text = "读取夸克目录失败：" + ex.Message;
            BtnQuarkRetry.Visibility = Visibility.Visible;
        }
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

    private async Task BeginQuarkDownloadEntryAsync(QuarkDownloadTarget target)
    {
        if (_library is null) return;
        if (!ModFolder.ValidateSelectedFolderForVersion(out _))
            return;
        if (_library.IsTaskBusy)
        {
            HintService.Hint("已有整合包任务在进行，请稍候。", HintType.Info);
            return;
        }
        // 前置重名检测：存在同名版本时在下载前让用户改名，不重名直接跳过
        if (LauncherLibrary.HasDuplicateInstanceName(target.FileName, out var defaultName, out var suggestedName))
        {
            OpenQuarkRename(target, defaultName, suggestedName);
            return;
        }
        await ContinueQuarkDownloadAfterNameAsync(target);
    }

    private async Task ContinueQuarkDownloadAfterNameAsync(QuarkDownloadTarget target)
    {
        if (_library is null) return;
        if (!_library.IsQuarkAuthorized)
        {
            await StartQuarkAuthFlowAsync(target);
            return;
        }
        CloseQuark();
        await ExecuteQuarkDownloadAsync(target);
    }

    private async Task ExecuteQuarkDownloadAsync(QuarkDownloadTarget target)
    {
        if (_library is null) return;
        try
        {
            if (!string.IsNullOrEmpty(target.PresetPackId))
                await _library.DownloadPresetQuarkAsync(target.PresetPackId, target.ShareId, target.SharePath, target.ShareFile, target.CustomInstanceName);
            else
                await _library.InstallBrowseQuarkAsync(target.WikiId, target.PackName, target.ShareUrl, target.SharePath, target.ShareFile, target.CustomInstanceName);
            RefreshFromHost();
        }
        catch (QuarkOpenException qex) when (IsQuarkLimitError(qex))
        {
            ShowQuarkFallback(target.ShareUrl, qex);
        }
        catch (Exception ex)
        {
            HintService.Hint("夸克下载失败：" + ex.Message, HintType.Error);
        }
    }

    private static bool IsQuarkLimitError(QuarkOpenException ex) =>
        ex.ErrorCode is 23018 or 32003 or 32004 or 41014 or 41035
        || !string.IsNullOrWhiteSpace(ex.MemberHint)
        || !string.IsNullOrWhiteSpace(ex.VipUrl);

    // --- QuarkRenameOverlay (#quark-rename) ---
    private void OpenQuarkRename(QuarkDownloadTarget target, string defaultName, string suggestedName)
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
        _ = ContinueQuarkDownloadAfterNameAsync(next);
    }

    private void CloseQuarkRename()
    {
        _pendingRenameTarget = null;
        QuarkRenameOverlay.Visibility = Visibility.Collapsed;
    }

    private void BtnQuarkRenameCancel_Click(object sender, RoutedEventArgs e) => CloseQuarkRename();
    private void QuarkRenameOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseQuarkRename();

    // --- QuarkAuthOverlay (#quark-auth) ---
    private async Task StartQuarkAuthFlowAsync(QuarkDownloadTarget? pendingDownload)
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

        QuarkAuthOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(QuarkAuthCard, QuarkAuthOverlay);
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = RepeatBehavior.Forever };
        QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);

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
                        await FinishQuarkAuthSuccessAsync();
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

    private async Task FinishQuarkAuthSuccessAsync()
    {
        var next = _pendingDownloadAfterAuth;
        StopQuarkAuthOverlayOnly();
        RefreshQuarkAccountUi(fetchRemote: true);
        HintService.Hint(next is not null ? "夸克授权成功，正在开始下载整合包…" : "夸克网盘已授权。", HintType.Success);
        if (next is not null)
        {
            CloseQuark();
            await ExecuteQuarkDownloadAsync(next);
        }
    }

    private void StopQuarkAuthOverlayOnly()
    {
        _quarkAuthCts?.Cancel();
        _quarkAuthCts?.Dispose();
        _quarkAuthCts = null;
        _activeAuthStart = null;
        _pendingDownloadAfterAuth = null;
        QuarkAuthSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        QuarkAuthOverlay.Visibility = Visibility.Collapsed;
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
        if (string.IsNullOrEmpty(code))
        {
            QuarkAuthErrorText.Text = "请先粘贴授权码后再提交。";
            QuarkAuthErrorText.Visibility = Visibility.Visible;
            return;
        }
        BtnQuarkAuthSubmitCode.IsEnabled = false;
        QuarkAuthErrorText.Visibility = Visibility.Collapsed;
        QuarkAuthStatusText.Text = "正在校验授权码并绑定账号…";
        try
        {
            using var submitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _library.CompleteQuarkAuthCodeAsync(_activeAuthStart, code, submitCts.Token);
            await FinishQuarkAuthSuccessAsync();
        }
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
        _fallbackShareUrl = shareUrl;
        _fallbackVipUrl = IsSafeQuarkVipUrl(ex.VipUrl) ? ex.VipUrl! : "";

        QuarkFallbackTitle.Text = ex.ErrorCode switch
        {
            23018 or 32004 => "单文件超出当前下载限制",
            32003 => "夸克网盘空间不足",
            41014 or 41035 => "夸克转存数量受限",
            _ => "夸克网盘下载受限"
        };
        QuarkFallbackMessage.Text = ex.Message;

        if (!string.IsNullOrWhiteSpace(ex.MemberHint))
        {
            QuarkFallbackMemberHint.Text = ex.MemberHint;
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

    private static bool IsSafeQuarkVipUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.Host.Equals("quark.cn", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".quark.cn", StringComparison.OrdinalIgnoreCase));
    }

    private void BtnQuarkFallbackClient_Click(object sender, RoutedEventArgs e)
    {
        var url = _fallbackShareUrl;
        CloseQuarkFallback();
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!QuarkClientLaunch.TryOpenDriveShare(url) && !QuarkClientLaunch.TryOpenShare(url))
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

    private void CloseQuarkFallback() => QuarkFallbackOverlay.Visibility = Visibility.Collapsed;
    private void BtnCloseQuarkFallback_Click(object sender, RoutedEventArgs e) => CloseQuarkFallback();
    private void QuarkFallbackOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseQuarkFallback();

    private void BtnQuarkUp_Click(object sender, RoutedEventArgs e)
    {
        var trimmed = _quarkPath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        var parent = idx > 0 ? trimmed[..idx] : "";
        _ = OpenQuarkDirectoryAsync(_quarkUrl, _quarkShareId, _quarkXyeUrl, parent, _quarkPresetPackId);
    }

    private void BtnQuarkRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_quarkLastAction == "xye") _ = OpenXyeVersionsAsync(_quarkUrl);
        else _ = OpenQuarkDirectoryAsync(_quarkUrl, _quarkShareId, _quarkXyeUrl, _quarkPath, _quarkPresetPackId);
    }

    private void BtnQuarkOpenWeb_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_quarkUrl)) ModBase.OpenWebsite(_quarkUrl);
    }

    private void CloseQuark()
    {
        _quarkListCts?.Cancel();
        QuarkOverlay.Visibility = Visibility.Collapsed;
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
        RefreshQuarkAccountUi(fetchRemote: true);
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

    private void BtnAuthorizeQuark_Click(object sender, RoutedEventArgs e)
        => _ = StartQuarkAuthFlowAsync(pendingDownload: null);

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
