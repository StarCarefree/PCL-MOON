using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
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
    private BrowseItem? _activeDetail;
    private bool _detailMarkdownLoaded;
    private CancellationTokenSource? _detailCts;

    private string _pendingChoiceUrl = "";
    private string _pendingChoiceKind = "";
    private string? _pendingChoicePresetId;
    private string _pendingChoiceShareId = "";

    private string _quarkUrl = "";
    private string _quarkShareId = "";
    private string _quarkPath = "";
    private string? _quarkXyeUrl;
    private string? _quarkPresetPackId;
    private string _quarkLastAction = "";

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
                AddDetailLinkButton("夸克网盘", () => OpenQuarkOrXyeChoice(packDef.ShareUrl, "quark", packDef.Id));
        }
        foreach (var link in item.Links)
        {
            var url = link.Url;
            var label = string.IsNullOrWhiteSpace(link.Name) ? "外部链接" : link.Name;
            var isXye = item.ResourceType == "modpack" && XyeBbsCatalog.TryParse(url, out _);
            var isQuark = item.ResourceType == "modpack" && QuarkClientLaunch.IsShareUrl(url);
            AddDetailLinkButton(isXye ? $"{label} · 直下" : isQuark ? $"{label} · 夸克" : $"{label} ↗", () =>
            {
                if (isXye) OpenQuarkOrXyeChoice(url, "xye", null);
                else if (isQuark) OpenQuarkOrXyeChoice(url, "quark", null);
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

    // --- QuarkChoiceOverlay (#quark-choice) ---
    private void OpenQuarkOrXyeChoice(string url, string kind, string? presetPackId)
    {
        _pendingChoiceUrl = url;
        _pendingChoiceKind = kind;
        _pendingChoicePresetId = presetPackId;
        _pendingChoiceShareId = kind == "quark" ? ExtractQuarkShareId(url) : "";
        QuarkChoiceEyebrow.Text = kind == "xye" ? "XyeBBS 下载页" : "夸克网盘";
        QuarkChoiceTitle.Text = kind == "xye" ? "选择 XyeBBS 获取方式" : "选择夸克下载方式";
        QuarkChoiceText.Text = kind == "xye"
            ? "可以直接在启动器内解析 XyeBBS 版本并进入夸克网盘下载单个 .mrpack / .zip，也可以跳转到浏览器查看。"
            : "可以直接在启动器内浏览分享目录并仅转存目标整合包，不会转存整个分享；也可以跳转到浏览器打开。";
        QuarkChoiceOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(QuarkChoiceCard, QuarkChoiceOverlay);
    }

    private void CloseQuarkChoice() => QuarkChoiceOverlay.Visibility = Visibility.Collapsed;
    private void BtnQuarkChoiceCancel_Click(object sender, RoutedEventArgs e) => CloseQuarkChoice();
    private void QuarkChoiceOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => CloseQuarkChoice();
    private void BtnQuarkChoiceOpenWeb_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_pendingChoiceUrl)) ModBase.OpenWebsite(_pendingChoiceUrl);
        CloseQuarkChoice();
    }
    private async void BtnQuarkChoiceDirect_Click(object sender, RoutedEventArgs e)
    {
        var url = _pendingChoiceUrl;
        var kind = _pendingChoiceKind;
        var presetId = _pendingChoicePresetId;
        var shareId = _pendingChoiceShareId;
        CloseQuarkChoice();
        if (kind == "xye") await OpenXyeVersionsAsync(url);
        else await OpenQuarkDirectoryAsync(url, shareId, null, "", presetId);
    }

    private static string ExtractQuarkShareId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segs.Length >= 2 && segs[0].Equals("s", StringComparison.OrdinalIgnoreCase) ? segs[1] : segs.LastOrDefault() ?? "";
    }

    // --- QuarkOverlay (#quark-download) ---
    private async Task OpenXyeVersionsAsync(string url)
    {
        if (_service is null || _activeDetail is null) return;
        _quarkUrl = url;
        _quarkXyeUrl = url;
        _quarkPresetPackId = null;
        _quarkLastAction = "xye";
        QuarkEyebrow.Text = "XyeBBS 版本解析";
        QuarkTitle.Text = _activeDetail.Name;
        QuarkStatusText.Text = "正在解析 XyeBBS 分享版本…";
        BtnQuarkUp.Visibility = Visibility.Collapsed;
        BtnQuarkRetry.Visibility = Visibility.Collapsed;
        QuarkListPanel.Children.Clear();
        QuarkOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(QuarkCard, QuarkOverlay);

        try
        {
            var listing = await _service.ResolveXyeVersionsAsync(_activeDetail, url);
            // XyeBBS 单版本时直接跳过列表进入夸克目录
            if (listing.Versions.Count == 1)
            {
                var only = listing.Versions[0];
                var sid = ExtractQuarkShareId(only.ShareUrl);
                if (!string.IsNullOrEmpty(sid))
                {
                    await OpenQuarkDirectoryAsync(only.ShareUrl, sid, url, "", null);
                    return;
                }
            }
            QuarkStatusText.Text = $"共 {listing.Versions.Count} 个版本，请选择进入夸克目录：";
            foreach (var v in listing.Versions)
            {
                var ver = v;
                var sid = ExtractQuarkShareId(ver.ShareUrl);
                AddQuarkRow(ver.Label, "夸克网盘版本", "打开目录", () =>
                    _ = OpenQuarkDirectoryAsync(ver.ShareUrl, sid, url, "", null));
            }
        }
        catch (Exception ex)
        {
            QuarkStatusText.Text = "解析失败：" + ex.Message;
            BtnQuarkRetry.Visibility = Visibility.Visible;
        }
    }

    private async Task OpenQuarkDirectoryAsync(string shareUrl, string shareId, string? xyeUrl, string path, string? presetPackId)
    {
        if (_service is null) return;
        _quarkUrl = shareUrl;
        _quarkShareId = shareId;
        _quarkXyeUrl = xyeUrl;
        _quarkPath = path;
        _quarkPresetPackId = presetPackId;
        _quarkLastAction = "dir";

        QuarkEyebrow.Text = string.IsNullOrEmpty(presetPackId) ? "夸克网盘目录" : "预设包夸克直下";
        QuarkTitle.Text = _activeDetail?.Name ?? "夸克网盘版本";
        QuarkStatusText.Text = string.IsNullOrEmpty(path) ? "正在读取分享根目录…" : $"正在读取 {path}…";
        BtnQuarkUp.Visibility = string.IsNullOrEmpty(path) ? Visibility.Collapsed : Visibility.Visible;
        BtnQuarkRetry.Visibility = Visibility.Collapsed;
        QuarkListPanel.Children.Clear();
        QuarkOverlay.Visibility = Visibility.Visible;

        try
        {
            IReadOnlyList<(string Name, string Path, bool Dir, long Size)> entries;
            if (!string.IsNullOrEmpty(presetPackId) && _library is not null)
            {
                var reply = await _library.ListPresetQuarkAsync(presetPackId, shareId, path, CancellationToken.None);
                var arr = reply["entries"] as JsonArray ?? [];
                entries = arr.OfType<JsonObject>()
                    .Select(o => (
                        Name: o["name"]?.GetValue<string>() ?? "",
                        Path: o["path"]?.GetValue<string>() ?? "",
                        Dir: o["directory"]?.GetValue<bool>() ?? false,
                        Size: o["size"]?.GetValue<long>() ?? 0L))
                    .ToList();
            }
            else if (_activeDetail is not null)
            {
                var (_, listing) = await _service.ListQuarkEntriesAsync(_activeDetail, shareId, xyeUrl, path);
                entries = listing.Entries.Select(e => (e.Name, e.Path, e.Directory, e.Size)).ToList();
            }
            else return;

            // 严格过滤仅展示目录与 .mrpack / .zip
            var visible = entries.Where(e => e.Dir
                || e.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)
                || e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();

            QuarkStatusText.Text = visible.Count == 0
                ? "此目录下没有可导入的 .mrpack 或 .zip 整合包文件。"
                : $"当前目录：{ (string.IsNullOrEmpty(path) ? "/" : path) } · 共 {visible.Count} 项（仅展示目录与整合包压缩文件）";

            foreach (var entry in visible)
            {
                var e = entry;
                if (e.Dir)
                {
                    AddQuarkRow(e.Name, "文件夹", "进入", () =>
                        _ = OpenQuarkDirectoryAsync(shareUrl, shareId, xyeUrl, e.Path, presetPackId));
                }
                else
                {
                    var sizeText = e.Size > 0 ? $"{e.Size / 1024d / 1024d:0.1} MB" : "压缩包";
                    AddQuarkRow(e.Name, sizeText, "下载并导入", async () =>
                    {
                        if (_library is null) return;
                        CloseQuark();
                        try
                        {
                            if (!string.IsNullOrEmpty(presetPackId))
                                await _library.DownloadPresetQuarkAsync(presetPackId, shareId, e.Path);
                            else if (_activeDetail is not null)
                                await _library.InstallBrowseQuarkAsync(Math.Max(1, _activeDetail.WikiId), _activeDetail.Name, shareUrl, e.Path);
                        }
                        catch (Exception ex)
                        {
                            HintService.Hint("夸克下载失败：" + ex.Message, HintType.Error);
                        }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            QuarkStatusText.Text = "读取夸克目录失败：" + ex.Message;
            BtnQuarkRetry.Visibility = Visibility.Visible;
        }
    }

    private void AddQuarkRow(string title, string sub, string actionText, Action onClick)
    {
        var row = new Border
        {
            MinHeight = 48,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 7, 12, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };
        row.SetResourceReference(Border.BackgroundProperty, "Browse.Raised2");
        row.SetResourceReference(Border.BorderBrushProperty, "Browse.Line");

        var dock = new DockPanel();
        var btn = new Button
        {
            Content = actionText,
            Style = (Style)FindResource("Browse.Btn"),
            Height = 28,
            Padding = new Thickness(11, 0, 11, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        DockPanel.SetDock(btn, Dock.Right);
        dock.Children.Add(btn);

        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var t = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ink");
        var s = new TextBlock { Text = sub, FontSize = 11, Margin = new Thickness(0, 1, 0, 0) };
        s.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        copy.Children.Add(t);
        copy.Children.Add(s);
        dock.Children.Add(copy);
        row.Child = dock;
        QuarkListPanel.Children.Add(row);
    }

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

    private void CloseQuark() => QuarkOverlay.Visibility = Visibility.Collapsed;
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
        ServicesQuarkAuthStatus.Text = _library.IsQuarkAuthorized ? "夸克网盘：已授权" : "夸克网盘：未授权";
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

    private async void BtnAuthorizeQuark_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _form is null) return;
        await _library.RunAuthorizeQuarkAsync(_form);
        ServicesQuarkAuthStatus.Text = _library.IsQuarkAuthorized ? "夸克网盘：已授权" : "夸克网盘：未授权";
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
