using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.IO;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

public partial class HybridBrowseView : UserControl
{
    private sealed record ComboChoice(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SponsorSlide(
        bool IsImage, string LinkUrl, string ImageUrl, string Title,
        string Brand, string BrandSub, string Eyebrow, string Points,
        string OfferMain, string OfferSub);

    private static readonly SponsorSlide DefaultSponsor = new(
        IsImage: false,
        LinkUrl: "https://started.ink/",
        ImageUrl: "",
        Title: "我的世界联机服务器推荐",
        Brand: "星遥游戏",
        BrandSub: "StarCarefree Game",
        Eyebrow: "自营 · MINECRAFT 联机",
        Points: "超快售后 · 专业技术支持 · 无需基础 · 顷刻开服",
        OfferMain: "12%+",
        OfferSub: "开服折扣");

    private static readonly string[] BaseMcVersions = ["1.21.1", "1.20.1", "1.19.2", "1.18.2", "1.16.5", "1.12.2"];
    private static readonly string[] SiteLoaders = ["Forge", "Fabric", "Quilt", "NeoForge", "LiteLoader", "Rift", "数据包", "行为包"];
    private static readonly string[] PlatformLoaders = ["Forge", "Fabric", "Quilt", "NeoForge"];

    private FormMain? _form;
    private LauncherLibrary? _library;
    private BrowseDataService? _service;
    private bool _isPresented;
    private bool _suppressEvents = true;
    private bool _isComposing;
    private string _resourceType = "modpack";
    private string _query = "";
    private string _lastLoadedFilterKey = "";
    private string _lastMcmodPageKey = "";
    private bool _mcmodSearchMode;
    private bool _platformsSkippedByRule;
    private string _platformsSkippedReason = "";
    private string _forcePlatformFilterKey = "";
    private int _requestVersion;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _assocCts;

    private List<BrowseItem> _presetItems = [];
    private List<BrowseItem> _mergedItems = [];
    private List<BrowseItem> _discoveryPool = [];
    private int _discoveryIndex;
    private bool _stageHovered;
    private readonly DispatcherTimer _discoveryTimer;

    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _sponsorTimer;
    private bool _sponsorHovered;
    private List<SponsorSlide> _sponsorSlides = [DefaultSponsor];
    private int _sponsorIndex;
    private string _lastSponsorFingerprint = "";
    private string _lastBannerKey = "";

    private readonly HashSet<string> _dynamicMcVersions = new(BaseMcVersions, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SourceLoadState> _sourceStates = new(StringComparer.Ordinal)
    {
        ["curseforge"] = new(),
        ["modrinth"] = new(),
        ["mcmod"] = new()
    };
    private readonly Dictionary<string, List<BrowseItem>> _retainedByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _mcmodDetailChecked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<BrowseCategory>> _platformCats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _categoryErrors = new(StringComparer.Ordinal);
    private bool _categoryLoading;
    private string _associationStatus = "";
    private bool _associationPaused;

    private List<BrowseServerItem> _mcListsServers = [];
    private bool _mcListsLoaded;
    private bool _mcListsLoading;
    private bool _initialLoaded;
    private bool _needsRebuildAfterTrim;

    private SmoothScrollController _mainScroller = null!;
    private SmoothScrollController _recScroller = null!;
    private long _recOverscrollLockUntil;
    private string _lastHostTaskFp = "";
    private string _lastHostDataFp = "";

    private static readonly CubicEase BrowseEaseOut = CreateBrowseEaseOut();

    private static CubicEase CreateBrowseEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private readonly ContextMenu _bannerMoreMenu = new();

    public HybridBrowseView()
    {
        InitializeComponent();
        _mainScroller = new SmoothScrollController(MainScroll, scale: 1.0, durationSeconds: 0.26);
        _recScroller = new SmoothScrollController(RecommendScroll, scale: 0.72, durationSeconds: 0.22);
        _suppressEvents = true;
        PopulateFilterStaticItems();
        UpdateFilterVisibility();
        SyncQuarkCleanupUi();
        _suppressEvents = false;

        _bannerMoreMenu.Style = (Style)FindResource("Browse.ContextMenu");
        TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, SearchBox_CompositionStart);
        TextCompositionManager.AddPreviewTextInputHandler(SearchBox, SearchBox_CompositionEnd);
        SearchBox.LostKeyboardFocus += SearchBox_LostKeyboardFocus;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            CommitSearchFromBox();
        };

        _sponsorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _sponsorTimer.Tick += (_, _) =>
        {
            if (!_isPresented || _sponsorHovered || _sponsorSlides.Count < 2) return;
            _sponsorIndex = (_sponsorIndex + 1) % _sponsorSlides.Count;
            RenderSponsorSlide();
        };

        _discoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _discoveryTimer.Tick += (_, _) =>
        {
            if (!_isPresented || _stageHovered || AnyOverlayOpen() || _discoveryPool.Count < 2) return;
            _discoveryIndex = (_discoveryIndex + 1) % _discoveryPool.Count;
            UpdateRecommendSelectionVisuals();
            RenderHeroStage(animated: true);
        };
    }

    internal void Bind(FormMain form, LauncherLibrary library, BrowseDataService service)
    {
        if (_library is not null) _library.CatalogChanged -= OnLibraryCatalogChanged;
        _form = form;
        _library = library;
        _service = service;
        _library.CatalogChanged += OnLibraryCatalogChanged;
        FooterInfoText.Text = "PCL-MOON 原生浏览引擎 · 零浏览器进程";
        RefreshFooterInfo();
        RefreshSponsors();
    }

    internal void OnPresented()
    {
        if (_quarkOverlayOnlyMode)
        {
            _quarkOverlayOnlyMode = false;
            SetResourceReference(BackgroundProperty, "Browse.Canvas");
            MainScroll.Visibility = Visibility.Visible;
        }
        _isPresented = true;
        SyncTheme();
        RefreshFromHost();
        if (_library is not null && _form is not null)
            _ = _library.EnsureCatalogRequestedAsync(_form);
        StartAmbientTimers();

        if (!_initialLoaded)
        {
            _initialLoaded = true;
            _ = LoadCurrentAsync(resetPage: true);
        }
        else if (_needsRebuildAfterTrim)
        {
            _needsRebuildAfterTrim = false;
            if (_resourceType == "server") RenderServers();
            else
            {
                RebuildMergedAndRender();
                UpdateSourcesSummary();
                UpdatePagination();
            }
        }
    }

    internal void OnHidden()
    {
        _isPresented = false;
        StopSmoothScroll();
        StopAmbientTimers();
        CancelAssociationLookup();
    }

    internal void SyncTheme()
    {
        // 所有颜色均通过 DynamicResource/SetResourceReference 自动响应 HybridPaletteDictionary，
        // 此处仅刷新依赖当前状态动态切换的少量控件。
        _lastHeroIsPreset = null;
        _lastSummaryFingerprint = "";
        RenderSponsorSlide();
        UpdateHeroModeVisuals();
        UpdateSourcesSummary();
    }

    internal void RefreshFromHost()
    {
        if (_library is null) return;
        var dir = ModFolder.mcFolderSelected ?? "";
        var taskFp = $"{_library.IsTaskBusy}|{_library.CurrentPhase}|{(int)Math.Round(_library.CurrentProgress * 100)}|{_library.CurrentError}|{_library.CatalogSource}|{dir}";
        var packsFp = string.Join(";", _library.CatalogPacks.Select(p =>
        {
            var inst = _library.TryGetInstalled(p.Id, out _, out var iv) ? iv : "";
            var upd = _library.TryGetUpdate(p.Id, out _) ? "1" : "0";
            return $"{p.Id}:{p.Version}:{inst}:{upd}";
        }));
        var ad = _library.ResolveCustomAd();
        var adFp = ad is null
            ? ""
            : $"{ad.Rotate}|{ad.IncludeDefault}|{ad.IntervalSeconds}|{string.Join(",", ad.Items.Select(x => x.Title + "|" + x.Url + "|" + x.Image))}";
        var dataFp = $"{packsFp}||{adFp}||{dir}";

        if (taskFp == _lastHostTaskFp && dataFp == _lastHostDataFp) return;
        var dataChanged = dataFp != _lastHostDataFp;
        _lastHostTaskFp = taskFp;
        _lastHostDataFp = dataFp;

        RefreshStatusChrome();
        if (!dataChanged)
        {
            if (_resourceType != "server") RenderHeroStage(animated: false);
            return;
        }

        RefreshFooterInfo();
        RefreshSponsors();
        RebuildPresets();

        if (_resourceType == "server")
        {
            RenderServers();
            return;
        }

        if (ChkSourceMcl.IsChecked == true)
            RebuildMergedAndRender();
        else
            RenderHeroStage(animated: false);
    }

    private void OnLibraryCatalogChanged()
    {
        if (!_isPresented) return;
        RefreshFromHost();
    }

    internal void OpenPluginBrowse(string minecraftVersion)
    {
        _suppressEvents = true;
        TabPlugin.IsChecked = true;
        _resourceType = "plugin";
        ChkSourceCf.IsChecked = true;
        ChkSourceMr.IsChecked = true;
        ChkSourceMcmod.IsChecked = false;
        ChkSourceMcl.IsChecked = false;
        PopulateLoaderItems();
        if (!string.IsNullOrWhiteSpace(minecraftVersion))
        {
            EnsureMcVersionOption(minecraftVersion);
            SelectComboValue(ComboMcVersion, minecraftVersion);
        }
        UpdateFilterVisibility();
        _suppressEvents = false;
        _ = LoadCurrentAsync(resetPage: true);
    }

    /// <summary>浅回收仅释放视觉树与位图，深回收连同内存数据快照一并清空。</summary>
    internal void TrimVisualTrees(bool clearDataSnapshot = false)
    {
        StopSmoothScroll();
        CloseAllOverlays();
        CancelAssociationLookup();
        CardsPanel.Children.Clear();
        ServerCardsPanel.Children.Clear();
        RecommendList.Children.Clear();
        _cardRefsById.Clear();
        _recRows.Clear();
        _recRefsById.Clear();
        _lastSummaryFingerprint = "";
        BrowseImageLoader.Clear(BannerImage);
        BrowseImageLoader.Clear(DetailIcon);
        BrowseImageLoader.Clear(SponsorImage);
        DetailMarkdownViewer.Markdown = "";
        _needsRebuildAfterTrim = true;
        if (clearDataSnapshot)
        {
            CancelActiveLoad();
            CancelBatchTranslate();
            _retainedByKey.Clear();
            _mergedItems.Clear();
            _discoveryPool.Clear();
            foreach (var st in _sourceStates.Values)
            {
                st.Items.Clear();
                st.RetainedItems.Clear();
                st.HasLoaded = false;
            }
            _mcmodDetailChecked.Clear();
            _mcmodDetailCache.Clear();
            _platformCats.Clear();
            _lastLoadedFilterKey = "";
            _lastMcmodPageKey = "";
            _mcmodSearchMode = false;
            _platformsSkippedByRule = false;
            _platformsSkippedReason = "";
            _forcePlatformFilterKey = "";
            _lastHostTaskFp = "";
            _lastHostDataFp = "";
            _initialLoaded = false;
            _needsRebuildAfterTrim = false;
        }
    }

    internal void DisposeResources()
    {
        StopSmoothScroll();
        StopAmbientTimers();
        CancelActiveLoad();
        CancelAssociationLookup();
        CancelBatchTranslate();
        CancelQuarkAuth();
        _searchDebounceTimer.Stop();
        _mainScroller?.Dispose();
        _recScroller?.Dispose();
        if (_library is not null) _library.CatalogChanged -= OnLibraryCatalogChanged;
        TextCompositionManager.RemovePreviewTextInputStartHandler(SearchBox, SearchBox_CompositionStart);
        TextCompositionManager.RemovePreviewTextInputHandler(SearchBox, SearchBox_CompositionEnd);
        SearchBox.LostKeyboardFocus -= SearchBox_LostKeyboardFocus;
        TrimVisualTrees(clearDataSnapshot: true);
    }

    internal bool TryHandleEscape()
    {
        if (VersionWaitOverlay.Visibility == Visibility.Visible) return true;
        if (QuarkAuthOverlay.Visibility == Visibility.Visible) { CancelQuarkAuth(); return true; }
        if (QuarkFallbackOverlay.Visibility == Visibility.Visible) { CloseQuarkFallback(); return true; }
        if (QuarkRenameOverlay.Visibility == Visibility.Visible) { CloseQuarkRename(); return true; }
        if (QuarkOverlay.Visibility == Visibility.Visible) { CloseQuark(); return true; }
        if (ServerJoinOverlay.Visibility == Visibility.Visible) { CloseServerJoin(); return true; }
        if (ServicesOverlay.Visibility == Visibility.Visible) { ServicesOverlay.Visibility = Visibility.Collapsed; return true; }
        if (AddServerOverlay.Visibility == Visibility.Visible) { AddServerOverlay.Visibility = Visibility.Collapsed; return true; }
        if (DetailOverlay.Visibility == Visibility.Visible) { CloseDetail(); return true; }
        if (SearchBox.IsKeyboardFocused && SearchBox.Text.Length > 0)
        {
            ClearSearchAndReload();
            return true;
        }
        return false;
    }

    private bool AnyOverlayOpen() =>
        DetailOverlay.Visibility == Visibility.Visible ||
        ServerJoinOverlay.Visibility == Visibility.Visible ||
        VersionWaitOverlay.Visibility == Visibility.Visible ||
        QuarkOverlay.Visibility == Visibility.Visible ||
        QuarkRenameOverlay.Visibility == Visibility.Visible ||
        QuarkAuthOverlay.Visibility == Visibility.Visible ||
        QuarkFallbackOverlay.Visibility == Visibility.Visible ||
        ServicesOverlay.Visibility == Visibility.Visible ||
        AddServerOverlay.Visibility == Visibility.Visible;

    private void CloseAllOverlays()
    {
        CancelQuarkAuth();
        DetailOverlay.Visibility = Visibility.Collapsed;
        ServerJoinOverlay.Visibility = Visibility.Collapsed;
        VersionWaitOverlay.Visibility = Visibility.Collapsed;
        QuarkOverlay.Visibility = Visibility.Collapsed;
        QuarkRenameOverlay.Visibility = Visibility.Collapsed;
        QuarkAuthOverlay.Visibility = Visibility.Collapsed;
        QuarkFallbackOverlay.Visibility = Visibility.Collapsed;
        ServicesOverlay.Visibility = Visibility.Collapsed;
        AddServerOverlay.Visibility = Visibility.Collapsed;
    }

    private void StartAmbientTimers()
    {
        if (_sponsorSlides.Count >= 2 && !_sponsorTimer.IsEnabled) _sponsorTimer.Start();
        if (_discoveryPool.Count >= 2 && !_discoveryTimer.IsEnabled) _discoveryTimer.Start();
    }

    private void StopAmbientTimers()
    {
        _sponsorTimer.Stop();
        _discoveryTimer.Stop();
    }

    private void RefreshStatusChrome()
    {
        if (_library is null) return;
        var busy = _library.IsTaskBusy;
        BtnRefresh.IsEnabled = !busy;
        StatusDot.SetResourceReference(Border.BackgroundProperty,
            busy ? "Browse.StatusDotBusy" : "Browse.StatusDotLive");
        ConnectionText.Text = busy ? _library.CurrentPhase : "已连接本地启动器";

        var dir = ModFolder.mcFolderSelected ?? "";
        if (Directories.IsSystemTempPath(dir) ||
            (string.IsNullOrWhiteSpace(dir) && Directories.IsSystemTempPath(ModBase.exePath)))
        {
            NoticeBannerText.Text = ModFolder.GetSystemTempBlockedMessage();
            BtnNoticeConfig.Visibility = Visibility.Visible;
            NoticeBanner.Visibility = Visibility.Visible;
        }
        else if (string.IsNullOrWhiteSpace(dir))
        {
            NoticeBannerText.Text = "尚未选择 Minecraft 游戏目录，浏览可用，下载前请先配置目录。";
            BtnNoticeConfig.Visibility = Visibility.Visible;
            NoticeBanner.Visibility = Visibility.Visible;
        }
        else if (string.IsNullOrEmpty(_library.CatalogSource) && _library.CatalogUrls.Length > 0)
        {
            NoticeBannerText.Text = "自定义预设目录暂未响应，当前显示内置预设。";
            BtnNoticeConfig.Visibility = Visibility.Visible;
            NoticeBanner.Visibility = Visibility.Visible;
        }
        else
        {
            NoticeBanner.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_library.CurrentError))
        {
            ErrorBannerText.Text = _library.CurrentError;
            ErrorBanner.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshFooterInfo()
    {
        var dir = ModFolder.mcFolderSelected ?? "";
        var name = string.IsNullOrWhiteSpace(dir) ? "未选择" : System.IO.Path.GetFileName(dir.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = dir;
        FooterInfoText.Text = $"PCL-MOON 原生浏览引擎 · 当前目录 {name}";
    }

    private void PopulateFilterStaticItems()
    {
        ComboMcVersion.Items.Clear();
        ComboMcVersion.Items.Add(new ComboChoice("", "全部版本"));
        foreach (var v in BaseMcVersions) ComboMcVersion.Items.Add(new ComboChoice(v, v));
        ComboMcVersion.SelectedIndex = 0;

        PopulateLoaderItems();

        ComboSort.Items.Clear();
        ComboSort.Items.Add(new ComboChoice("relevance", "综合"));
        ComboSort.Items.Add(new ComboChoice("downloads", "下载量"));
        ComboSort.Items.Add(new ComboChoice("newest", "最新"));
        ComboSort.Items.Add(new ComboChoice("updated", "最近更新"));
        ComboSort.SelectedIndex = 0;

        ComboMcmodSort.Items.Clear();
        ComboMcmodSort.Items.Add(new ComboChoice("default", "默认排序"));
        ComboMcmodSort.Items.Add(new ComboChoice("createtime", "收录时间"));
        ComboMcmodSort.Items.Add(new ComboChoice("lastedittime", "最后编辑"));
        ComboMcmodSort.SelectedIndex = 0;

        ComboCategory.Items.Clear();
        ComboCategory.Items.Add(new ComboChoice("", "全部分类"));
        ComboCategory.SelectedIndex = 0;
    }

    private void PopulateLoaderItems()
    {
        var prev = SelectedValue(ComboLoader);
        ComboLoader.Items.Clear();
        ComboLoader.Items.Add(new ComboChoice("", "全部加载器"));
        var useSite = ChkSourceMcmod.IsChecked == true && ChkSourceCf.IsChecked != true && ChkSourceMr.IsChecked != true;
        foreach (var l in useSite ? SiteLoaders : PlatformLoaders)
            ComboLoader.Items.Add(new ComboChoice(l.ToLowerInvariant(), l));
        SelectComboValue(ComboLoader, prev);
    }

    private void EnsureMcVersionOption(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || !_dynamicMcVersions.Add(version)) return;
        var prev = _suppressEvents;
        _suppressEvents = true;
        var current = SelectedValue(ComboMcVersion);
        var sorted = _dynamicMcVersions.OrderByDescending(ParseVersionKey).ToArray();
        ComboMcVersion.Items.Clear();
        ComboMcVersion.Items.Add(new ComboChoice("", "全部版本"));
        foreach (var v in sorted) ComboMcVersion.Items.Add(new ComboChoice(v, v));
        SelectComboValue(ComboMcVersion, current);
        _suppressEvents = prev;
    }

    private static Version ParseVersionKey(string v)
    {
        var clean = new string(v.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray());
        return Version.TryParse(clean, out var parsed) ? parsed : new Version(0, 0);
    }

    private void UpdateFilterVisibility()
    {
        var isServer = _resourceType == "server";
        var canMcl = _resourceType == "modpack";
        var canMcmod = _resourceType is "modpack" or "datapack";
        var canLoader = BrowseResourceTypes.UsesModLoader(_resourceType);
        var hasPlatform = ChkSourceCf.IsChecked == true || ChkSourceMr.IsChecked == true;
        var hasMcmod = canMcmod && ChkSourceMcmod.IsChecked == true;

        ChkSourceMcl.Visibility = canMcl ? Visibility.Visible : Visibility.Collapsed;
        ChkSourceMcmod.Visibility = canMcmod ? Visibility.Visible : Visibility.Collapsed;
        ChkSourceCf.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        ChkSourceMr.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        ChkSourceMclists.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;

        SetFilterColVisible(ColFilterLoader, FilterLoaderWrap, !isServer && canLoader, 1);
        SetFilterColVisible(ColFilterSort, FilterSortWrap, !isServer && hasPlatform, 1);
        SetFilterColVisible(ColFilterMcmodSort, FilterMcmodSortWrap, !isServer && hasMcmod, 1);
        SetFilterColVisible(ColFilterCategory, FilterCategoryWrap, !isServer && (hasPlatform || hasMcmod), 1);

        FilterRow.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        CategoryHelpRow.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        StageSection.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        CatalogSection.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
        ServersSection.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;

        CatalogSectionTitle.Text = _resourceType switch
        {
            "datapack" => "数据包列表",
            "world" => "地图列表",
            "shader" => "光影包列表",
            "resourcepack" => "材质包列表",
            "plugin" => "服务器插件列表",
            _ => "整合包列表"
        };
    }

    private static void SetFilterColVisible(ColumnDefinition col, FrameworkElement wrap, bool visible, double starWeight)
    {
        wrap.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        col.Width = visible ? new GridLength(starWeight, GridUnitType.Star) : new GridLength(0);
    }

    private static string SelectedValue(ComboBox box) =>
        box.SelectedItem is ComboChoice c ? c.Value : "";

    private static void SelectComboValue(ComboBox box, string value)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboChoice c && string.Equals(c.Value, value, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private void RefreshSponsors()
    {
        if (_library is null) return;
        var resolved = _library.ResolveCustomAd();
        var slides = new List<SponsorSlide>();
        var intervalSec = 6;
        if (resolved is not null && resolved.Items.Count > 0)
        {
            intervalSec = Math.Clamp(resolved.IntervalSeconds, 3, 60);
            foreach (var item in resolved.Items)
            {
                var isImage = string.Equals(item.Mode, "image", StringComparison.OrdinalIgnoreCase)
                              && !string.IsNullOrWhiteSpace(item.Image);
                slides.Add(new SponsorSlide(
                    IsImage: isImage,
                    LinkUrl: item.Url ?? "",
                    ImageUrl: item.Image ?? "",
                    Title: string.IsNullOrWhiteSpace(item.Title) ? "推广推荐" : item.Title,
                    Brand: string.IsNullOrWhiteSpace(item.Brand) ? "推广" : item.Brand,
                    BrandSub: item.BrandSub ?? "",
                    Eyebrow: item.Eyebrow ?? "",
                    Points: item.Points ?? "",
                    OfferMain: item.OfferMain ?? "",
                    OfferSub: item.OfferSub ?? ""));
            }
            if (!resolved.Rotate)
            {
                slides = [slides[0]];
            }
            else if (resolved.IncludeDefault)
            {
                slides.Add(DefaultSponsor);
            }
        }
        else
        {
            slides.Add(DefaultSponsor);
        }

        var fp = $"{intervalSec}|{string.Join(";", slides.Select(s => s.Title + "|" + s.LinkUrl + "|" + s.ImageUrl))}";
        if (fp == _lastSponsorFingerprint) return;
        _lastSponsorFingerprint = fp;
        _sponsorSlides = slides;
        _sponsorIndex = 0;
        _sponsorTimer.Interval = TimeSpan.FromSeconds(intervalSec);
        RenderSponsorSlide();
        if (_isPresented && _sponsorSlides.Count >= 2 && !_sponsorTimer.IsEnabled) _sponsorTimer.Start();
    }

    private void RenderSponsorSlide()
    {
        if (_sponsorSlides.Count == 0) { SponsorPanel.Visibility = Visibility.Collapsed; return; }
        SponsorPanel.Visibility = Visibility.Visible;
        var slide = _sponsorSlides[_sponsorIndex % _sponsorSlides.Count];
        SponsorCard.ToolTip = slide.Title;

        if (slide.IsImage && !string.IsNullOrWhiteSpace(slide.ImageUrl))
        {
            SponsorGlowLayer.Visibility = Visibility.Collapsed;
            SponsorAccentBar.Visibility = Visibility.Collapsed;
            SponsorTextLayout.Visibility = Visibility.Collapsed;
            SponsorImage.Visibility = Visibility.Visible;
            BrowseImageLoader.Load(SponsorImage, slide.ImageUrl, 480);
        }
        else
        {
            BrowseImageLoader.Clear(SponsorImage);
            SponsorImage.Visibility = Visibility.Collapsed;
            SponsorGlowLayer.Visibility = Visibility.Visible;
            SponsorAccentBar.Visibility = Visibility.Visible;
            SponsorTextLayout.Visibility = Visibility.Visible;

            SponsorBrandText.Text = slide.Brand;
            SponsorBrandSubText.Text = slide.BrandSub;
            SponsorBrandSubText.Visibility = string.IsNullOrWhiteSpace(slide.BrandSub) ? Visibility.Collapsed : Visibility.Visible;
            SponsorEyebrowText.Text = slide.Eyebrow;
            SponsorEyebrowText.Visibility = string.IsNullOrWhiteSpace(slide.Eyebrow) ? Visibility.Collapsed : Visibility.Visible;
            SponsorTitleText.Text = slide.Title;
            SponsorPointsText.Text = slide.Points;
            SponsorPointsText.Visibility = string.IsNullOrWhiteSpace(slide.Points) ? Visibility.Collapsed : Visibility.Visible;
            SponsorOfferMainText.Text = slide.OfferMain;
            SponsorOfferSubText.Text = slide.OfferSub;
            SponsorOfferBadge.Visibility = string.IsNullOrWhiteSpace(slide.OfferMain) ? Visibility.Collapsed : Visibility.Visible;
        }

        SponsorDots.Children.Clear();
        if (_sponsorSlides.Count >= 2)
        {
            SponsorDotsPlate.Visibility = Visibility.Visible;
            for (var i = 0; i < _sponsorSlides.Count; i++)
            {
                var idx = i;
                var active = i == _sponsorIndex;
                var dot = new Border
                {
                    Width = active ? 14 : 5,
                    Height = 5,
                    CornerRadius = new CornerRadius(99),
                    Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0),
                    Cursor = Cursors.Hand
                };
                dot.SetResourceReference(Border.BackgroundProperty, active ? "Browse.Gold" : "Browse.SponsorDotIdle");
                dot.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _sponsorIndex = idx;
                    RenderSponsorSlide();
                };
                SponsorDots.Children.Add(dot);
            }
        }
        else
        {
            SponsorDotsPlate.Visibility = Visibility.Collapsed;
        }
    }

    private void Sponsor_MouseEnter(object sender, MouseEventArgs e) => _sponsorHovered = true;
    private void Sponsor_MouseLeave(object sender, MouseEventArgs e) => _sponsorHovered = false;

    private void Sponsor_Click(object sender, MouseButtonEventArgs e)
    {
        if (_sponsorSlides.Count == 0) return;
        var url = _sponsorSlides[_sponsorIndex % _sponsorSlides.Count].LinkUrl;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            ModBase.OpenWebsite(uri.AbsoluteUri);
    }

    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.OemQuestion && Keyboard.Modifiers == ModifierKeys.None && !AnyOverlayOpen())
        {
            if (Keyboard.FocusedElement is not TextBoxBase)
            {
                e.Handled = true;
                SearchBox.Focus();
                SearchBox.SelectAll();
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (TryHandleEscape()) e.Handled = true;
        }
    }

    private void SearchBox_CompositionStart(object sender, TextCompositionEventArgs e)
    {
        _isComposing = true;
        _searchDebounceTimer.Stop();
    }

    private void SearchBox_CompositionEnd(object sender, TextCompositionEventArgs e)
    {
        _isComposing = false;
    }

    private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _isComposing = false;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        BtnClearSearch.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded || _suppressEvents || _isComposing) return;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            TriggerSearchNow();
        }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            e.Handled = true;
            ClearSearchAndReload();
        }
    }

    private void TriggerSearchNow()
    {
        _searchDebounceTimer.Stop();
        _isComposing = false;
        var next = SearchBox.Text.Trim();
        var sameQuery = string.Equals(next, _query, StringComparison.Ordinal);
        if (!sameQuery) _forcePlatformFilterKey = "";
        _query = next;
        if (_resourceType == "server") RenderServers();
        else _ = LoadCurrentAsync(resetPage: true, forceRefresh: sameQuery);
    }

    private void CommitSearchFromBox()
    {
        var next = SearchBox.Text.Trim();
        if (string.Equals(next, _query, StringComparison.Ordinal)) return;
        _forcePlatformFilterKey = "";
        _query = next;
        if (_resourceType == "server") RenderServers();
        else _ = LoadCurrentAsync(resetPage: true);
    }

    private void ClearSearchAndReload()
    {
        _searchDebounceTimer.Stop();
        _isComposing = false;
        _forcePlatformFilterKey = "";
        _suppressEvents = true;
        SearchBox.Text = "";
        _suppressEvents = false;
        _query = "";
        if (_resourceType == "server") RenderServers();
        else _ = LoadCurrentAsync(resetPage: true);
    }

    private void BtnClearSearch_Click(object sender, RoutedEventArgs e) => ClearSearchAndReload();

    private void BtnSearch_Click(object sender, RoutedEventArgs e) => TriggerSearchNow();

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_library is not null && _form is not null)
            _ = _library.RunRefreshCatalogAsync(_form);
        await LoadCurrentAsync(resetPage: false, forceRefresh: true);
    }

    private void BtnNoticeConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_form is not null) _form.PageChange(FormMain.PageType.InstanceSelect);
    }

    private void ResourceTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents || sender is not RadioButton rb || rb.Tag is not string type) return;
        _resourceType = type;
        _searchDebounceTimer.Stop();
        CancelAssociationLookup();
        UpdateFilterVisibility();
        PopulateLoaderItems();

        if (type == "server")
        {
            RenderServers();
            if (!_mcListsLoaded && ChkSourceMclists.IsChecked == true) _ = LoadMcListsAsync();
            return;
        }
        _ = LoadCurrentAsync(resetPage: true);
    }

    private void SourceFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        if (_resourceType == "server")
        {
            RenderServers();
            if (ChkSourceMclists.IsChecked == true && !_mcListsLoaded) _ = LoadMcListsAsync();
            return;
        }
        if (sender == ChkSourceMcl && ChkSourceMcl.IsChecked == true && _library is not null && _form is not null)
            _ = _library.EnsureCatalogRequestedAsync(_form);
        PopulateLoaderItems();
        UpdateFilterVisibility();
        _ = LoadCurrentAsync(resetPage: true);
    }

    private void FilterCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _ = LoadCurrentAsync(resetPage: true);
    }

    private void BtnResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        _searchDebounceTimer.Stop();
        _isComposing = false;
        _forcePlatformFilterKey = "";
        SearchBox.Text = "";
        _query = "";
        ComboMcVersion.SelectedIndex = 0;
        ComboLoader.SelectedIndex = 0;
        ComboSort.SelectedIndex = 0;
        ComboMcmodSort.SelectedIndex = 0;
        ComboCategory.SelectedIndex = 0;
        _suppressEvents = false;
        _ = LoadCurrentAsync(resetPage: true);
    }

    private void BtnRetryCategories_Click(object sender, RoutedEventArgs e) =>
        _ = LoadCategoriesAsync(force: true);

    private static Border MakeArtBox(double size, double cornerRadius, out Image img, out Rectangle? stripeRect, bool showStripeOnEmpty = false)
    {
        var box = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(cornerRadius),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        box.SetResourceReference(Border.BackgroundProperty, "Browse.CardArtBg");
        box.SetResourceReference(Border.BorderBrushProperty, "Browse.ThumbBorder");
        RoundedClip.SetRadius(box, cornerRadius);

        img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(size >= 60 ? 4 : 3),
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);

        if (showStripeOnEmpty)
        {
            var grid = new Grid();
            stripeRect = new Rectangle { IsHitTestVisible = false };
            stripeRect.SetResourceReference(Shape.FillProperty, "Browse.ArtStripeBrush");
            grid.Children.Add(stripeRect);
            grid.Children.Add(img);
            box.Child = grid;
        }
        else
        {
            stripeRect = null;
            box.Child = img;
        }
        return box;
    }

    private void MainScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || AnyOverlayOpen()) return;
        // PreviewMouseWheel 从外向内隧道，命中 Popup 或嵌套 ScrollViewer（含 RecommendScroll）时放行给内层处理
        if (ShouldBypassMainWheel(e.OriginalSource as DependencyObject)) return;
        _mainScroller.AddWheelDelta(e.Delta);
        e.Handled = true;
    }

    private void RecommendScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || AnyOverlayOpen()) return;
        var scrollable = RecommendScroll.ScrollableHeight;
        var offset = RecommendScroll.VerticalOffset;
        var canScrollInner = scrollable > 1.0 && ((e.Delta > 0 && offset > 1.0) || (e.Delta < 0 && offset < scrollable - 1.0));
        var now = Stopwatch.GetTimestamp();
        if (canScrollInner)
        {
            _recScroller.AddWheelDelta(e.Delta);
            _recOverscrollLockUntil = now + (long)(Stopwatch.Frequency * 0.28);
            e.Handled = true;
            return;
        }
        // 刚触顶/底 280ms 内吞掉滚轮，复刻 overscroll-behavior: contain
        if (now < _recOverscrollLockUntil)
        {
            e.Handled = true;
            return;
        }
        _mainScroller.AddWheelDelta(e.Delta);
        e.Handled = true;
    }

    private bool ShouldBypassMainWheel(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null && !ReferenceEquals(cur, MainScroll))
        {
            if (cur is Popup) return true;
            if (cur is ScrollViewer sv && (ReferenceEquals(sv, RecommendScroll) || sv.ScrollableHeight > 0.5))
                return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void StopSmoothScroll()
    {
        _mainScroller?.Stop();
        _recScroller?.Stop();
    }

    private static void AnimateOpacity(UIElement el, double to, int ms, double? from = null)
    {
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = BrowseEaseOut
        };
        el.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private static void AnimateScale(ScaleTransform st, double to, int ms)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = BrowseEaseOut
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private static void AnimateScaleY(ScaleTransform st, double to, int ms)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = BrowseEaseOut
        };
        st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private static void AnimateTranslateX(TranslateTransform tt, double from, double to, int ms)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = BrowseEaseOut
        };
        tt.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private void AttachCardHoverOverlay(Border card, UIElement content, Image? artImg, Button? translateBtn, Func<bool>? keepTranslateVisible)
    {
        card.Padding = new Thickness(0);
        var host = new Grid();

        var hoverRing = new Border
        {
            Margin = new Thickness(-2),
            CornerRadius = new CornerRadius(9.5),
            BorderThickness = new Thickness(1.5),
            Opacity = 0,
            IsHitTestVisible = false
        };
        hoverRing.SetResourceReference(Border.BorderBrushProperty, "Browse.CardHoverRing");
        host.Children.Add(hoverRing);

        var hoverPlate = new Border
        {
            Margin = new Thickness(-1),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            IsHitTestVisible = false
        };
        hoverPlate.SetResourceReference(Border.BackgroundProperty, "Browse.CardHoverBg");
        hoverPlate.SetResourceReference(Border.BorderBrushProperty, "Browse.CardHoverBorder");
        host.Children.Add(hoverPlate);

        var contentHost = new Border { Margin = new Thickness(16), Child = content };
        host.Children.Add(contentHost);
        card.Child = host;

        ScaleTransform? artScale = null;
        if (artImg is not null)
        {
            artImg.RenderTransformOrigin = new Point(0.5, 0.5);
            artScale = new ScaleTransform(1, 1);
            artImg.RenderTransform = artScale;
        }

        card.MouseEnter += (_, _) =>
        {
            if (_mainScroller.IsScrollingFast) return;
            AnimateOpacity(hoverPlate, 1, 120);
            AnimateOpacity(hoverRing, 1, 120);
            if (artScale is not null) AnimateScale(artScale, 1.04, 160);
            if (translateBtn is not null) AnimateOpacity(translateBtn, 1, 120);
        };
        card.MouseLeave += (_, _) =>
        {
            AnimateOpacity(hoverPlate, 0, 120);
            AnimateOpacity(hoverRing, 0, 120);
            if (artScale is not null) AnimateScale(artScale, 1.0, 160);
            if (translateBtn is not null && !(keepTranslateVisible?.Invoke() ?? false))
                AnimateOpacity(translateBtn, 0, 120);
        };
    }

    private void Modal_ConsumeClick(object sender, MouseButtonEventArgs e) => e.Handled = true;
}
