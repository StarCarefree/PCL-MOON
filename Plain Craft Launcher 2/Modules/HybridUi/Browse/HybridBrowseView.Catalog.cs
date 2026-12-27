using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

public partial class HybridBrowseView
{
    private sealed record CardVisualRefs(
        Border Card,
        TextBlock MetaText,
        TextBlock StatText,
        TextBlock DescText,
        Button? TranslateBtn,
        Image ArtImg,
        Rectangle? StripeRect);
    private sealed record RecVisualRefs(
        Border Row,
        Border HoverPlate,
        Border SelectedPlate,
        Border BottomEdge,
        Border Marker,
        ScaleTransform MarkerScale,
        Border ArtBox,
        TextBlock TitleText,
        TextBlock SubText,
        Image ArtImg,
        Rectangle? StripeRect);

    private readonly Dictionary<string, CardVisualRefs> _cardRefsById = new(StringComparer.Ordinal);
    private readonly List<RecVisualRefs> _recRows = [];
    private readonly Dictionary<string, RecVisualRefs> _recRefsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, McmodPack> _mcmodDetailCache = new(StringComparer.Ordinal);
    private bool _pageTranslateEnabled;
    private CancellationTokenSource? _batchTranslateCts;
    private string _lastSummaryFingerprint = "";

    private static string FormatCardDesc(BrowseItem item)
    {
        var summary = item.CardSummaryText;
        if (!string.IsNullOrWhiteSpace(summary)) return summary;
        return string.IsNullOrWhiteSpace(item.EnglishName) ? "点击查看详情、支持版本与下载方式。" : item.EnglishName;
    }

    private void CancelBatchTranslate()
    {
        try { _batchTranslateCts?.Cancel(); _batchTranslateCts?.Dispose(); } catch { }
        _batchTranslateCts = null;
    }
    private void CancelActiveLoad()
    {
        try { _loadCts?.Cancel(); _loadCts?.Dispose(); } catch { }
        _loadCts = null;
    }

    private void CancelAssociationLookup()
    {
        try { _assocCts?.Cancel(); _assocCts?.Dispose(); } catch { }
        _assocCts = null;
    }

    private string CurrentFilterKey()
    {
        var mc = SelectedValue(ComboMcVersion);
        var loader = SelectedValue(ComboLoader);
        var sort = SelectedValue(ComboSort);
        var mcmodSort = SelectedValue(ComboMcmodSort);
        var cat = SelectedValue(ComboCategory);
        return $"{_resourceType}|{_query}|{mc}|{loader}|{sort}|{mcmodSort}|{cat}|{ChkSourceCf.IsChecked}|{ChkSourceMr.IsChecked}|{ChkSourceMcmod.IsChecked}";
    }

    private async Task LoadCurrentAsync(bool resetPage, bool forceRefresh = false)
    {
        if (_service is null || _resourceType == "server") return;

        CancelActiveLoad();
        CancelAssociationLookup();
        _associationStatus = "";
        _associationPaused = false;

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;
        var reqVer = ++_requestVersion;

        if (resetPage)
        {
            foreach (var st in _sourceStates.Values)
            {
                st.Page = 1;
                st.TotalPages = 1;
            }
        }

        var useCf = ChkSourceCf.IsChecked == true;
        var useMr = ChkSourceMr.IsChecked == true;
        var useMcmod = _resourceType is "modpack" or "datapack" && ChkSourceMcmod.IsChecked == true;

        var mc = SelectedValue(ComboMcVersion);
        var loader = BrowseResourceTypes.UsesModLoader(_resourceType) ? SelectedValue(ComboLoader) : "";
        var sort = SelectedValue(ComboSort);
        var mcmodSort = SelectedValue(ComboMcmodSort);
        var catSelection = SelectedValue(ComboCategory);
        var (catSource, catId) = ParseCategorySelection(catSelection);

        var cacheKey = CurrentFilterKey();
        var filterChanged = !string.Equals(cacheKey, _lastLoadedFilterKey, StringComparison.Ordinal);
        _lastLoadedFilterKey = cacheKey;

        var hasQuery = !string.IsNullOrWhiteSpace(_query);
        var mcmodEligible = useMcmod && (catSource.Length == 0 || catSource == "mcmod");
        var cfEligible = useCf && (catSource.Length == 0 || catSource == "curseforge");
        var mrEligible = useMr && (catSource.Length == 0 || catSource == "modrinth");
        var anyPlatformEligible = cfEligible || mrEligible;
        var useMcmodOnlineSearch = hasQuery && mcmodEligible && _resourceType == "modpack";

        _mcmodSearchMode = useMcmodOnlineSearch;

        var mcCat = catSource == "mcmod" && int.TryParse(catId, out var parsedMcCat) ? parsedMcCat : 0;
        var mcmodPageKey = useMcmodOnlineSearch
            ? $"search:{_query}|{_sourceStates["mcmod"].Page}"
            : $"list:{_resourceType}|{mc}|{loader}|{mcCat}|{mcmodSort}|{_sourceStates["mcmod"].Page}";
        var mcmodPageChanged = !string.Equals(mcmodPageKey, _lastMcmodPageKey, StringComparison.Ordinal);
        var needMcmodFetch = mcmodEligible && (forceRefresh || !_sourceStates["mcmod"].HasLoaded || mcmodPageChanged);

        // 重置本次启用源状态；切换筛选/搜索词时清空旧平台条目，防止先到源把旧结果带回屏幕
        foreach (var (src, st) in _sourceStates)
        {
            var enabled = (src == "curseforge" && useCf) || (src == "modrinth" && useMr) || (src == "mcmod" && useMcmod);
            var filteredOut = catSource.Length > 0 && !string.Equals(catSource, src, StringComparison.OrdinalIgnoreCase);
            if (src == "mcmod")
            {
                st.Loading = needMcmodFetch;
                st.Error = "";
                st.Notice = "";
                if (!enabled || filteredOut || needMcmodFetch) st.Items.Clear();
                if (!enabled || filteredOut || mcmodPageChanged) st.RetainedItems.Clear();
            }
            else
            {
                st.Loading = enabled && !filteredOut;
                st.Error = "";
                st.Notice = "";
                st.Items.Clear();
                if (!enabled || filteredOut || filterChanged) st.RetainedItems.Clear();
            }
        }
        if (needMcmodFetch) _lastMcmodPageKey = mcmodPageKey;

        // 0ms 首屏渲染；无匹配本地结果时清空发现区并显示加载骨架屏
        var mcmodMatched = (mcmodEligible && !_sourceStates["mcmod"].Loading)
            ? FilterMcmodItems()
            : [];
        if (!forceRefresh && _retainedByKey.TryGetValue(cacheKey, out var retained) && retained.Count > 0)
        {
            _mergedItems = retained.ToList();
            RebuildDiscoveryPool();
            RenderItemCards(retained);
            CatalogCountText.Text = $"{retained.Count} 个条目（更新中）";
        }
        else if (mcmodMatched.Count > 0)
        {
            RebuildMergedAndRender();
        }
        else if (anyPlatformEligible || needMcmodFetch)
        {
            _mergedItems.Clear();
            RebuildDiscoveryPool();
            RenderSkeletonCards(6);
            CatalogCountText.Text = hasQuery ? $"正在搜索「{_query}」…" : "加载中…";
        }
        else
        {
            RebuildMergedAndRender();
        }

        UpdateSourcesSummary();
        UpdatePagination();

        // 分类异步合流加载（MC百科整合包 0ms 静态常量，不抢锁不阻塞列表）
        _ = LoadCategoriesAsync(force: false);

        // 所有已启用源并发拉取、先到先渲染，避免 MC百科 403/429 或慢响应阻塞平台结果
        var pendingRemote = new List<Task>();
        pendingRemote.AddRange(StartPlatformFetches(reqVer, ct, cfEligible, mrEligible, mc, loader, sort, catSource, catId));
        if (needMcmodFetch)
            pendingRemote.Add(FetchMcmodAsync(reqVer, ct, useMcmodOnlineSearch, mc, loader, mcCat, mcmodSort));

        if (pendingRemote.Count == 0)
        {
            if (mcmodEligible) QueueAssociationLookup(reqVer);
            return;
        }
        try { await Task.WhenAll(pendingRemote); }
        catch { }

        if (reqVer != _requestVersion || ct.IsCancellationRequested) return;
        if (mcmodEligible)
            QueueAssociationLookup(reqVer);
        if (_pageTranslateEnabled)
            StartBatchTranslateCurrentPage();
    }

    private Task FetchMcmodAsync(int reqVer, CancellationToken ct, bool useOnlineSearch, string mc, string loader, int mcCat, string mcmodSort)
        => FetchSourceWithNoticeAsync("mcmod", reqVer, ct, async token =>
        {
            var st = _sourceStates["mcmod"];
            var (pageData, notice) = useOnlineSearch
                ? await _service!.SearchMcmodModpacksWithFallbackAsync(_query, st.Page, token)
                : await _service!.GetMcmodPageWithFallbackAsync(st.Page, mc, loader, mcCat, _resourceType, mcmodSort, token);
            st.TotalPages = pageData.TotalPages;
            if (!useOnlineSearch && _resourceType == "datapack" && pageData.Categories.Count > 0)
                _ = Dispatcher.BeginInvoke(() => RebuildCategoryCombo());
            return (pageData.Items.Select(p => BrowseItem.FromMcmodPack(p)).ToList(), notice);
        });

    private List<Task> StartPlatformFetches(
        int reqVer, CancellationToken ct, bool cfEligible, bool mrEligible,
        string mc, string loader, string sort, string catSource, string catId)
    {
        var tasks = new List<Task>(2);
        if (cfEligible)
            tasks.Add(FetchSourceAsync("curseforge", reqVer, ct, async token =>
            {
                var st = _sourceStates["curseforge"];
                var cfCat = catSource == "curseforge" ? catId : "";
                var pageData = await _service!.GetPlatformPageAsync(
                    "curseforge", st.Page, _query, mc, loader, sort, _resourceType, cfCat, token);
                st.TotalPages = pageData.TotalPages;
                return pageData.Items.Select(p => BrowseItem.FromPlatformPack(p)).ToList();
            }));

        if (mrEligible)
            tasks.Add(FetchSourceAsync("modrinth", reqVer, ct, async token =>
            {
                var st = _sourceStates["modrinth"];
                var mrCat = catSource == "modrinth" ? catId : "";
                var pageData = await _service!.GetPlatformPageAsync(
                    "modrinth", st.Page, _query, mc, loader, sort, _resourceType, mrCat, token);
                st.TotalPages = pageData.TotalPages;
                return pageData.Items.Select(p => BrowseItem.FromPlatformPack(p)).ToList();
            }));
        return tasks;
    }

    private Task FetchSourceAsync(string source, int reqVer, CancellationToken ct, Func<CancellationToken, Task<List<BrowseItem>>> loader)
        => FetchSourceWithNoticeAsync(source, reqVer, ct, async token => (await loader(token), (string?)null));

    private async Task FetchSourceWithNoticeAsync(string source, int reqVer, CancellationToken ct, Func<CancellationToken, Task<(List<BrowseItem> Items, string? Notice)>> loader)
    {
        try
        {
            var (items, notice) = await loader(ct);
            if (reqVer != _requestVersion || ct.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (reqVer != _requestVersion || ct.IsCancellationRequested) return;
                var st = _sourceStates[source];
                st.Loading = false;
                st.Error = "";
                st.Notice = notice ?? "";
                st.HasLoaded = true;
                st.Items = items;
                st.RetainedItems = items.ToList();
                foreach (var it in items)
                {
                    if (it.Source == "mcmod" && it.WikiId > 0 &&
                        _mcmodDetailCache.TryGetValue($"{it.ResourceType}:{it.WikiId}", out var cachedDetail))
                    {
                        it.ApplyMcmodDetail(cachedDetail);
                    }
                    if (it.Source is "curseforge" or "modrinth" && _service is not null &&
                        _service.TryGetCachedTranslation(it.Source, it.ProjectId, out var tr))
                    {
                        it.TranslatedDescription = tr;
                        if (_pageTranslateEnabled) it.ShowTranslated = true;
                    }
                    foreach (var v in it.MinecraftVersions) EnsureMcVersionOption(v);
                }
                OnSourceUpdated();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (reqVer != _requestVersion || ct.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (reqVer != _requestVersion || ct.IsCancellationRequested) return;
                var st = _sourceStates[source];
                st.Loading = false;
                st.Error = ex.Message;
                st.Notice = "";
                if (st.Items.Count == 0 && st.RetainedItems.Count > 0)
                    st.Items = st.RetainedItems.ToList();
                OnSourceUpdated();
            });
        }
    }

    private void OnSourceUpdated()
    {
        RebuildMergedAndRender();
        if (_mergedItems.Count > 0)
            _retainedByKey[CurrentFilterKey()] = _mergedItems.ToList();
        UpdateSourcesSummary();
        UpdatePagination();
    }

    private void RetrySingleSource(string source)
    {
        if (_service is null || _resourceType == "server") return;
        var st = _sourceStates[source];
        st.Loading = true;
        st.Error = "";
        st.Notice = "";
        UpdateSourcesSummary();

        var reqVer = _requestVersion;
        var ct = _loadCts?.Token ?? CancellationToken.None;
        var mc = SelectedValue(ComboMcVersion);
        var loader = BrowseResourceTypes.UsesModLoader(_resourceType) ? SelectedValue(ComboLoader) : "";
        var sort = SelectedValue(ComboSort);
        var mcmodSort = SelectedValue(ComboMcmodSort);
        var (catSource, catId) = ParseCategorySelection(SelectedValue(ComboCategory));

        if (source == "mcmod")
        {
            var mcCat = catSource == "mcmod" && int.TryParse(catId, out var cid) ? cid : 0;
            var useOnlineSearch = _mcmodSearchMode && !string.IsNullOrWhiteSpace(_query) && _resourceType == "modpack";
            _ = FetchSourceWithNoticeAsync("mcmod", reqVer, ct, async token =>
            {
                var (p, notice) = useOnlineSearch
                    ? await _service.SearchMcmodModpacksWithFallbackAsync(_query, st.Page, token)
                    : await _service.GetMcmodPageWithFallbackAsync(st.Page, mc, loader, mcCat, _resourceType, mcmodSort, token);
                st.TotalPages = p.TotalPages;
                return (p.Items.Select(x => BrowseItem.FromMcmodPack(x)).ToList(), notice);
            });
        }
        else
        {
            var pCat = catSource == source ? catId : "";
            _ = FetchSourceAsync(source, reqVer, ct, async token =>
            {
                var p = await _service.GetPlatformPageAsync(source, st.Page, _query, mc, loader, sort, _resourceType, pCat, token);
                st.TotalPages = p.TotalPages;
                return p.Items.Select(x => BrowseItem.FromPlatformPack(x)).ToList();
            });
        }
    }

    private static bool MatchesQuery(BrowseItem item, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.EnglishName.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.TranslatedDescription.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.Version.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.VersionSummary.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.InstalledVersion.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.UpdateVersion.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.MinecraftVersions.Any(v => v.Contains(query, StringComparison.OrdinalIgnoreCase))
               || item.Loaders.Any(l => l.Contains(query, StringComparison.OrdinalIgnoreCase))
               || item.Authors.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase))
               || item.Categories.Any(c => c.Contains(query, StringComparison.OrdinalIgnoreCase)
                                           || CategoryLabelMapper.Format(c).Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private List<BrowseItem> FilterMcmodItems()
    {
        if (ChkSourceMcmod.IsChecked != true || _resourceType is not ("modpack" or "datapack")) return [];
        var items = _sourceStates["mcmod"].Items;
        if (_mcmodSearchMode || string.IsNullOrWhiteSpace(_query))
            return items;
        return items.Where(it => MatchesQuery(it, _query)).ToList();
    }

    private void RebuildMergedAndRender()
    {
        var enc = FilterMcmodItems();
        var plat = new List<BrowseItem>();
        if (ChkSourceCf.IsChecked == true) plat.AddRange(_sourceStates["curseforge"].Items);
        if (ChkSourceMr.IsChecked == true) plat.AddRange(_sourceStates["modrinth"].Items);

        _mergedItems = BrowseIdentity.Merge([], enc, plat);
        RebuildDiscoveryPool();

        if (_mergedItems.Count == 0)
        {
            var anyLoading = _sourceStates.Values.Any(s => s.Loading);
            if (anyLoading)
            {
                RenderSkeletonCards(6);
                CatalogCountText.Text = string.IsNullOrEmpty(_query) ? "加载中…" : $"正在搜索「{_query}」…";
            }
            else
            {
                RenderEmptyState();
                CatalogCountText.Text = "0 个条目";
            }
        }
        else
        {
            RenderItemCards(_mergedItems);
            CatalogCountText.Text = $"{_mergedItems.Count} 个条目";
        }
        UpdateTranslatePageButton(_mergedItems);
    }

    private void RenderSkeletonCards(int count)
    {
        _cardRefsById.Clear();
        CardsPanel.Children.Clear();
        UpdateTranslatePageButton([]);
        var blockStyle = (Style)FindResource("Browse.SkeletonBlock");
        for (var i = 0; i < count; i++)
        {
            var card = new Border
            {
                Style = (Style)FindResource("Browse.CardBorder"),
                IsHitTestVisible = false,
                Cursor = System.Windows.Input.Cursors.Arrow,
                Padding = new Thickness(16),
                Height = 250
            };
            var stack = new StackPanel();
            stack.Children.Add(new Border
            {
                Style = blockStyle,
                Width = 64,
                Height = 64,
                CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 12)
            });
            stack.Children.Add(new Border { Style = blockStyle, Height = 16, Width = 172, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) });
            stack.Children.Add(new Border { Style = blockStyle, Height = 11, Width = 124, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) });
            stack.Children.Add(new Border { Style = blockStyle, Height = 12, Margin = new Thickness(0, 0, 12, 6) });
            stack.Children.Add(new Border { Style = blockStyle, Height = 12, Width = 186, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16) });
            stack.Children.Add(new Border { Style = blockStyle, Height = 20, Width = 96, HorizontalAlignment = HorizontalAlignment.Left });

            card.Child = stack;
            CardsPanel.Children.Add(card);
        }
    }

    private static string ShortErrorTag(string error)
    {
        if (error.Contains("403", StringComparison.Ordinal) || error.Contains("安全验证", StringComparison.Ordinal))
            return "安全验证 403";
        if (error.Contains("429", StringComparison.Ordinal) || error.Contains("限流", StringComparison.Ordinal))
            return "限流 429";
        var line = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 24 ? line[..24] + "…" : line;
    }

    private void RenderEmptyState()
    {
        _cardRefsById.Clear();
        CardsPanel.Children.Clear();
        UpdateTranslatePageButton([]);
        var errors = new List<(string Source, string Label, string Error)>();
        foreach (var (src, label) in new[] { ("curseforge", "CurseForge"), ("modrinth", "Modrinth"), ("mcmod", "MC百科") })
        {
            var enabled = (src == "curseforge" && ChkSourceCf.IsChecked == true)
                          || (src == "modrinth" && ChkSourceMr.IsChecked == true)
                          || (src == "mcmod" && ChkSourceMcmod.IsChecked == true && _resourceType is "modpack" or "datapack");
            if (!enabled) continue;
            var err = _sourceStates[src].Error;
            if (!string.IsNullOrWhiteSpace(err)) errors.Add((src, label, err));
        }

        var box = new Border
        {
            Padding = new Thickness(24, 30, 24, 30),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1)
        };
        box.SetResourceReference(Border.BackgroundProperty, "Browse.Raised");
        box.SetResourceReference(Border.BorderBrushProperty, "Browse.Line");
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var title = new TextBlock
        {
            Text = errors.Count > 0 ? "搜索或拉取遇到异常" : "当前筛选下暂无条目",
            FontSize = 14.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ink");
        var subText = errors.Count > 0
            ? string.Join("；", errors.Select(e => $"{e.Label}：{e.Error}"))
            : "可以切换来源、放宽版本/分类筛选，或清空搜索词后重试。";
        var sub = new TextBlock
        {
            Text = subText, FontSize = 12, Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, MaxWidth = 560
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        stack.Children.Add(title);
        stack.Children.Add(sub);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        if (errors.Count > 0)
        {
            var retryBtn = new Button
            {
                Content = "重试",
                Style = (Style)FindResource("Browse.Btn"),
                Height = 28, Padding = new Thickness(14, 0, 14, 0), FontSize = 12,
                Margin = new Thickness(4, 0, 4, 0)
            };
            retryBtn.Click += (_, _) => _ = LoadCurrentAsync(resetPage: false, forceRefresh: true);
            actions.Children.Add(retryBtn);
        }
        if (!string.IsNullOrWhiteSpace(_query) && ChkSourceMcmod.IsChecked == true && _resourceType == "modpack")
        {
            var openBtn = new Button
            {
                Content = "浏览器搜 MC百科 ↗",
                Style = (Style)FindResource("Browse.Btn"),
                Height = 28, Padding = new Thickness(14, 0, 14, 0), FontSize = 12,
                Margin = new Thickness(4, 0, 4, 0)
            };
            var querySnapshot = _query;
            openBtn.Click += (_, _) =>
            {
                try { ModBase.OpenWebsite(McmodCatalog.SearchAddress(querySnapshot).AbsoluteUri); } catch { }
            };
            actions.Children.Add(openBtn);
        }
        if (actions.Children.Count > 0) stack.Children.Add(actions);

        box.Child = stack;
        CardsPanel.Children.Add(box);
    }

    private void RenderItemCards(IReadOnlyList<BrowseItem> items)
    {
        _cardRefsById.Clear();
        CardsPanel.Children.Clear();
        foreach (var item in items)
            CardsPanel.Children.Add(BuildResourceCard(item));
        UpdateTranslatePageButton(items);
    }

    private Border BuildResourceCard(BrowseItem item)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Browse.CardBorder"),
            Padding = new Thickness(16),
            MinHeight = 250
        };

        var root = new Grid();
        var dock = new DockPanel { LastChildFill = true };

        var artBox = MakeArtBox(64, 8, out var img, out var stripeRect, showStripeOnEmpty: true);
        artBox.HorizontalAlignment = HorizontalAlignment.Left;
        artBox.VerticalAlignment = VerticalAlignment.Top;
        artBox.Margin = new Thickness(0, 2, 0, 10);
        if (item.Id == PackCatalog.StarRailId)
        {
            img.Stretch = Stretch.UniformToFill;
            img.Margin = new Thickness(0);
        }
        DockPanel.SetDock(artBox, Dock.Top);
        dock.Children.Add(artBox);
        if (!string.IsNullOrWhiteSpace(item.IconUrl))
        {
            var stripe = stripeRect;
            BrowseImageLoader.Load(img, item.IconUrl, 96, ok =>
            {
                if (stripe is not null)
                    stripe.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
            });
        }

        var titleText = new TextBlock
        {
            Text = item.Name,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            LineHeight = 22,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 44,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 4)
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ink");
        DockPanel.SetDock(titleText, Dock.Top);
        dock.Children.Add(titleText);

        var metaText = new TextBlock
        {
            Text = item.MetaLine,
            FontSize = 11.5,
            LineHeight = 18,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 36,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 4),
            ToolTip = item.MinecraftVersions.Length > 2 ? string.Join(", ", item.MinecraftVersions) : null
        };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        DockPanel.SetDock(metaText, Dock.Top);
        dock.Children.Add(metaText);

        // 始终占位以支持 MC 百科后台详情原地回填而不抖动卡片高度
        var statText = new TextBlock
        {
            Text = item.StatText,
            FontSize = 12,
            Height = 17,
            LineHeight = 17,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.Normal,
            Margin = new Thickness(0, 0, 0, 4),
            Visibility = string.IsNullOrEmpty(item.StatText) ? Visibility.Hidden : Visibility.Visible
        };
        statText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Gold");
        DockPanel.SetDock(statText, Dock.Top);
        dock.Children.Add(statText);

        var pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 10, 0, 0),
            BorderThickness = new Thickness(1)
        };
        var pillText = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.Medium };
        if (item.Source == "mcl")
        {
            if (item.HasUpdate) ApplyPillColors(pill, pillText, "update", "MCL · 可更新");
            else if (item.IsInstalled) ApplyPillColors(pill, pillText, "installed", "MCL · 已安装");
            else ApplyPillColors(pill, pillText, "idle", "MCL · 未安装");
        }
        else
        {
            ApplyPillColors(pill, pillText, "idle", $"{item.SourceLabel} · 查看详情");
        }
        pill.Child = pillText;
        DockPanel.SetDock(pill, Dock.Bottom);
        dock.Children.Add(pill);

        var descText = new TextBlock
        {
            Text = FormatCardDesc(item),
            VerticalAlignment = VerticalAlignment.Top,
            FontSize = 12,
            LineHeight = 20,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 40,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        descText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        dock.Children.Add(descText);

        root.Children.Add(dock);

        Button? translateBtn = null;
        if (item.Source is "curseforge" or "modrinth")
        {
            translateBtn = new Button
            {
                Content = "译",
                Style = (Style)FindResource("Browse.CardTranslateBtn"),
                Width = 28,
                Height = 28,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -8, -8, 0),
                Opacity = item.ShowTranslated ? 1 : 0,
                Tag = item.ShowTranslated ? "active" : null,
                ToolTip = item.ShowTranslated ? "切回原文" : "翻译简介"
            };
            translateBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                if (_service is null || translateBtn is null) return;
                if (item.ShowTranslated)
                {
                    item.ShowTranslated = false;
                    descText.Text = FormatCardDesc(item);
                    translateBtn.Tag = null;
                    translateBtn.ToolTip = "翻译简介";
                    SyncHeroDescIfCurrent(item);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(item.TranslatedDescription))
                {
                    item.ShowTranslated = true;
                    descText.Text = FormatCardDesc(item);
                    translateBtn.Tag = "active";
                    translateBtn.ToolTip = "切回原文";
                    SyncHeroDescIfCurrent(item);
                    return;
                }
                translateBtn.Tag = "busy";
                translateBtn.IsEnabled = false;
                try
                {
                    var text = await _service.TranslateAsync(item.Source, item.ProjectId);
                    item.TranslatedDescription = text;
                    item.ShowTranslated = true;
                    descText.Text = FormatCardDesc(item);
                    translateBtn.Tag = "active";
                    translateBtn.ToolTip = "切回原文";
                    SyncHeroDescIfCurrent(item);
                }
                catch (Exception ex)
                {
                    translateBtn.Tag = null;
                    translateBtn.ToolTip = "翻译失败：" + ex.Message;
                }
                finally
                {
                    translateBtn.IsEnabled = true;
                }
            };
            root.Children.Add(translateBtn);
        }

        card.MouseLeftButtonUp += (_, _) => OpenDetail(item);
        AttachCardHoverOverlay(card, root, img, translateBtn,
            () => item.ShowTranslated || Equals(translateBtn?.Tag, "busy"));
        _cardRefsById[item.Id] = new CardVisualRefs(card, metaText, statText, descText, translateBtn, img, stripeRect);
        return card;
    }

    private void SyncHeroDescIfCurrent(BrowseItem item)
    {
        if (_discoveryPool.Count > 0 && _discoveryPool[_discoveryIndex % _discoveryPool.Count].Id == item.Id)
            BannerDesc.Text = FormatCardDesc(item);
    }

    private void UpdateTranslatePageButton(IReadOnlyList<BrowseItem> items)
    {
        var hasTranslatable = items.Any(it => it.Source is "curseforge" or "modrinth");
        BtnTranslatePage.Visibility = hasTranslatable ? Visibility.Visible : Visibility.Collapsed;
        BtnTranslatePage.Tag = _pageTranslateEnabled ? "active" : null;
        BtnTranslatePage.ToolTip = _pageTranslateEnabled
            ? "切回本页 CurseForge 与 Modrinth 原文"
            : "翻译本页 CurseForge 与 Modrinth 简介";
    }

    private void BtnTranslatePage_Click(object sender, RoutedEventArgs e)
    {
        _pageTranslateEnabled = !_pageTranslateEnabled;
        UpdateTranslatePageButton(_mergedItems);

        if (!_pageTranslateEnabled)
        {
            CancelBatchTranslate();
            foreach (var it in _mergedItems)
            {
                if (it.Source is not ("curseforge" or "modrinth")) continue;
                it.ShowTranslated = false;
                if (_cardRefsById.TryGetValue(it.Id, out var refs))
                {
                    refs.DescText.Text = FormatCardDesc(it);
                    if (refs.TranslateBtn is not null)
                    {
                        refs.TranslateBtn.Tag = null;
                        AnimateOpacity(refs.TranslateBtn, 0, 120);
                        refs.TranslateBtn.ToolTip = "翻译简介";
                    }
                }
                SyncHeroDescIfCurrent(it);
            }
            return;
        }

        StartBatchTranslateCurrentPage();
    }

    private void StartBatchTranslateCurrentPage()
    {
        if (_service is null || !_pageTranslateEnabled) return;
        CancelBatchTranslate();

        var pending = new List<BrowseItem>();
        foreach (var it in _mergedItems)
        {
            if (it.Source is not ("curseforge" or "modrinth")) continue;
            if (!string.IsNullOrWhiteSpace(it.TranslatedDescription))
            {
                it.ShowTranslated = true;
                if (_cardRefsById.TryGetValue(it.Id, out var refs))
                {
                    refs.DescText.Text = FormatCardDesc(it);
                    if (refs.TranslateBtn is not null)
                    {
                        refs.TranslateBtn.Tag = "active";
                        AnimateOpacity(refs.TranslateBtn, 1, 120);
                        refs.TranslateBtn.ToolTip = "切回原文";
                    }
                }
                SyncHeroDescIfCurrent(it);
            }
            else
            {
                pending.Add(it);
                if (_cardRefsById.TryGetValue(it.Id, out var refs) && refs.TranslateBtn is not null)
                {
                    refs.TranslateBtn.Tag = "busy";
                    AnimateOpacity(refs.TranslateBtn, 1, 120);
                }
            }
        }
        if (pending.Count == 0) return;

        var cts = new CancellationTokenSource();
        _batchTranslateCts = cts;
        var ct = cts.Token;
        var service = _service;

        _ = Task.Run(async () =>
        {
            using var sem = new SemaphoreSlim(3, 3);
            var tasks = pending.Select(async item =>
            {
                try
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var text = await service.TranslateAsync(item.Source, item.ProjectId, ct);
                        if (ct.IsCancellationRequested) return;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested || !_pageTranslateEnabled) return;
                            item.TranslatedDescription = text;
                            item.ShowTranslated = true;
                            if (_cardRefsById.TryGetValue(item.Id, out var refs))
                            {
                                refs.DescText.Text = FormatCardDesc(item);
                                if (refs.TranslateBtn is not null)
                                {
                                    refs.TranslateBtn.Tag = "active";
                                    AnimateOpacity(refs.TranslateBtn, 1, 120);
                                    refs.TranslateBtn.ToolTip = "切回原文";
                                }
                            }
                            SyncHeroDescIfCurrent(item);
                        }, DispatcherPriority.Background);
                    }
                    finally
                    {
                        sem.Release();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (_cardRefsById.TryGetValue(item.Id, out var refs) && refs.TranslateBtn is not null)
                        {
                            refs.TranslateBtn.Tag = item.ShowTranslated ? "active" : null;
                            if (!item.ShowTranslated) AnimateOpacity(refs.TranslateBtn, 0, 120);
                            refs.TranslateBtn.ToolTip = "翻译失败：" + ex.Message;
                        }
                    }, DispatcherPriority.Background);
                }
            });
            try { await Task.WhenAll(tasks); } catch { }
        }, ct);
    }

    private void UpdateSourcesSummary()
    {
        var parts = new List<string>();
        var actions = new List<(string Label, Action Click)>();
        var alertParts = new List<string>();
        var alertActions = new List<(string Label, Action Click)>();
        var anyLoading = false;
        var anyError = false;
        var anyNotice = false;

        foreach (var (src, label) in new[] { ("curseforge", "CurseForge"), ("modrinth", "Modrinth"), ("mcmod", "MC百科") })
        {
            var enabled = (src == "curseforge" && ChkSourceCf.IsChecked == true)
                          || (src == "modrinth" && ChkSourceMr.IsChecked == true)
                          || (src == "mcmod" && ChkSourceMcmod.IsChecked == true && _resourceType is "modpack" or "datapack");
            if (!enabled) continue;
            var st = _sourceStates[src];
            if (st.Loading)
            {
                anyLoading = true;
                parts.Add($"{label} 加载中…");
            }
            else if (!string.IsNullOrEmpty(st.Error))
            {
                anyError = true;
                var reason = ShortErrorTag(st.Error);
                parts.Add(string.IsNullOrEmpty(reason) ? $"{label} 失败" : $"{label} 失败（{reason}）");
                var capture = src;
                Action retryAction = () => RetrySingleSource(capture);
                actions.Add(($"重试 {label}", retryAction));
                alertActions.Add(($"重试 {label}", retryAction));
                alertParts.Add($"{label}：{st.Error}");
                if (src == "mcmod")
                {
                    var querySnapshot = _query;
                    var isPackSearch = !string.IsNullOrWhiteSpace(querySnapshot) && _resourceType == "modpack";
                    var openLabel = isPackSearch ? "浏览器搜 MC百科 ↗" : "打开 MC百科 ↗";
                    Action openAction = () =>
                    {
                        try
                        {
                            var targetUrl = isPackSearch
                                ? McmodCatalog.SearchAddress(querySnapshot).AbsoluteUri
                                : (_resourceType == "datapack" ? "https://www.mcmod.cn/modlist.html?api=5" : "https://www.mcmod.cn/modpack.html");
                            ModBase.OpenWebsite(targetUrl);
                        }
                        catch { }
                    };
                    actions.Add((openLabel, openAction));
                    alertActions.Add((openLabel, openAction));
                }
            }
            else if (!string.IsNullOrEmpty(st.Notice))
            {
                anyNotice = true;
                parts.Add($"{label} {st.Items.Count}（本地缓存）");
                var capture = src;
                Action retryAction = () => RetrySingleSource(capture);
                actions.Add(($"重试 {label}", retryAction));
                alertActions.Add(($"重试 {label}", retryAction));
                alertParts.Add($"{label}：{st.Notice}");
                if (src == "mcmod")
                {
                    var querySnapshot = _query;
                    var isPackSearch = !string.IsNullOrWhiteSpace(querySnapshot) && _resourceType == "modpack";
                    var openLabel = isPackSearch ? "浏览器搜 MC百科 ↗" : "打开 MC百科 ↗";
                    Action openAction = () =>
                    {
                        try
                        {
                            var targetUrl = isPackSearch
                                ? McmodCatalog.SearchAddress(querySnapshot).AbsoluteUri
                                : (_resourceType == "datapack" ? "https://www.mcmod.cn/modlist.html?api=5" : "https://www.mcmod.cn/modpack.html");
                            ModBase.OpenWebsite(targetUrl);
                        }
                        catch { }
                    };
                    actions.Add((openLabel, openAction));
                    alertActions.Add((openLabel, openAction));
                }
            }
            else if (src == "mcmod" && _mcmodSearchMode)
            {
                parts.Add($"{label} {st.Items.Count}（全站搜索）");
            }
            else if (src == "mcmod" && !string.IsNullOrWhiteSpace(_query))
            {
                parts.Add($"{label} {FilterMcmodItems().Count}/{st.Items.Count}（当前页筛选）");
            }
            else
            {
                parts.Add($"{label} {st.Items.Count}");
            }
        }

        if (_associationPaused)
            actions.Add(("重试关联核对", () => QueueAssociationLookup(_requestVersion)));

        var summaryText = parts.Count == 0
            ? "未启用任何资源来源，请在上方勾选至少一个来源。"
            : $"当前页 {_mergedItems.Count} 个{ResourceTypeLabel(_resourceType)}（合并去重后） · " + string.Join(" / ", parts);
        if (parts.Count > 0 && !string.IsNullOrEmpty(_associationStatus))
            summaryText += " · " + _associationStatus;

        var fp = $"{summaryText}|{anyError}|{anyNotice}|{anyLoading}|{string.Join(",", actions.Select(a => a.Label))}";
        if (fp == _lastSummaryFingerprint) return;
        _lastSummaryFingerprint = fp;

        SourcesSummaryText.Text = summaryText;
        SourcesActionsPanel.Children.Clear();
        foreach (var (label, click) in actions)
            AddSummaryAction(label, click);

        if (alertParts.Count > 0)
        {
            SourceAlertText.Text = string.Join("；", alertParts);
            SourceAlertAccent.SetResourceReference(Border.BackgroundProperty, anyError ? "Browse.Danger" : "Browse.Gold");
            SourceAlertActions.Children.Clear();
            foreach (var (label, click) in alertActions)
            {
                var btn = new Button
                {
                    Content = label,
                    Style = (Style)FindResource("Browse.Btn"),
                    Height = 26,
                    Padding = new Thickness(10, 0, 10, 0),
                    FontSize = 11.5,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                btn.Click += (_, _) => click();
                SourceAlertActions.Children.Add(btn);
            }
            SourceAlertBanner.Visibility = Visibility.Visible;
        }
        else
        {
            SourceAlertBanner.Visibility = Visibility.Collapsed;
            SourceAlertActions.Children.Clear();
        }

        if (anyError)
        {
            SourcesAccentBar.SetResourceReference(Border.BackgroundProperty, "Browse.Danger");
            SourcesAccentBar.Visibility = Visibility.Visible;
        }
        else if (anyLoading || anyNotice)
        {
            SourcesAccentBar.SetResourceReference(Border.BackgroundProperty, "Browse.Gold");
            SourcesAccentBar.Visibility = Visibility.Visible;
        }
        else
        {
            SourcesAccentBar.Visibility = Visibility.Collapsed;
        }
    }

    private void AddSummaryAction(string label, Action click)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource("Browse.Btn"),
            Height = 25,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0)
        };
        btn.Click += (_, _) => click();
        SourcesActionsPanel.Children.Add(btn);
    }

    private void UpdatePagination()
    {
        var labels = new List<string>();
        var canPrev = false;
        var canNext = false;

        foreach (var (src, label) in new[] { ("curseforge", "CurseForge"), ("modrinth", "Modrinth"), ("mcmod", "MC百科") })
        {
            var enabled = (src == "curseforge" && ChkSourceCf.IsChecked == true)
                          || (src == "modrinth" && ChkSourceMr.IsChecked == true)
                          || (src == "mcmod" && ChkSourceMcmod.IsChecked == true && _resourceType is "modpack" or "datapack");
            if (!enabled) continue;
            var st = _sourceStates[src];
            if (st.Page > 1) canPrev = true;
            if (st.Page < st.TotalPages) canNext = true;
            labels.Add($"{label} · 第 {st.Page} 页 / {Math.Max(1, st.TotalPages)}");
        }

        PageLabelText.Text = labels.Count > 0 ? string.Join("   ·   ", labels) : "第 1 页";
        BtnPrevPage.IsEnabled = canPrev;
        BtnNextPage.IsEnabled = canNext;
    }

    private void BtnPrevPage_Click(object sender, RoutedEventArgs e)
    {
        var changed = false;
        foreach (var st in _sourceStates.Values)
            if (st.Page > 1) { st.Page--; changed = true; }
        if (changed)
        {
            _mainScroller.JumpTo(0);
            _ = LoadCurrentAsync(resetPage: false);
        }
    }

    private void BtnNextPage_Click(object sender, RoutedEventArgs e)
    {
        var changed = false;
        foreach (var st in _sourceStates.Values)
            if (st.Page < st.TotalPages) { st.Page++; changed = true; }
        if (changed)
        {
            _mainScroller.JumpTo(0);
            _ = LoadCurrentAsync(resetPage: false);
        }
    }

    private static (string Source, string Id) ParseCategorySelection(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return ("", "");
        var idx = raw.IndexOf(':');
        return idx > 0 ? (raw[..idx], raw[(idx + 1)..]) : ("", raw);
    }

    private async Task LoadCategoriesAsync(bool force)
    {
        if (_service is null) return;
        _categoryLoading = true;
        _categoryErrors.Clear();
        RebuildCategoryCombo();

        var useCf = ChkSourceCf.IsChecked == true;
        var useMr = ChkSourceMr.IsChecked == true;
        var tasks = new List<Task>();

        if (useCf)
            tasks.Add(LoadPlatformCategoriesOneAsync("curseforge", force));
        if (useMr)
            tasks.Add(LoadPlatformCategoriesOneAsync("modrinth", force));

        await Task.WhenAll(tasks);
        _categoryLoading = false;
        RebuildCategoryCombo();
    }

    private async Task LoadPlatformCategoriesOneAsync(string source, bool force)
    {
        if (_service is null) return;
        var key = source + ":" + _resourceType;
        if (!force && _platformCats.ContainsKey(key)) return;
        try
        {
            var cats = await _service.GetPlatformCategoriesAsync(source, _resourceType);
            _platformCats[key] = cats;
            _categoryErrors.Remove(source);
        }
        catch (Exception ex)
        {
            _categoryErrors[source] = ex.Message;
        }
    }

    private void RebuildCategoryCombo()
    {
        var prev = _suppressEvents;
        _suppressEvents = true;
        var current = SelectedValue(ComboCategory);
        ComboCategory.Items.Clear();
        ComboCategory.Items.Add(new ComboChoice("", "全部分类"));

        // 多源分类合并共存（不再 if/else if 互斥吞数据）
        if (ChkSourceMcmod.IsChecked == true && _resourceType is "modpack" or "datapack")
        {
            if (_resourceType == "modpack")
            {
                foreach (var c in McmodCatalog.ModpackCategories)
                    ComboCategory.Items.Add(new ComboChoice("mcmod:" + c.Id, "MC百科 · " + c.Name));
            }
            else if (_service is not null && _service.TryGetCachedMcmodCategories("datapack", out var dpCats))
            {
                foreach (var c in dpCats)
                    ComboCategory.Items.Add(new ComboChoice("mcmod:" + c.Id, "MC百科 · " + c.Name));
            }
        }

        if (ChkSourceCf.IsChecked == true && _platformCats.TryGetValue("curseforge:" + _resourceType, out var cfCats))
        {
            foreach (var c in cfCats)
                ComboCategory.Items.Add(new ComboChoice("curseforge:" + c.Id, "CurseForge · " + CategoryLabelMapper.Format(c.Name)));
        }
        if (ChkSourceMr.IsChecked == true && _platformCats.TryGetValue("modrinth:" + _resourceType, out var mrCats))
        {
            foreach (var c in mrCats)
                ComboCategory.Items.Add(new ComboChoice("modrinth:" + c.Id, "Modrinth · " + CategoryLabelMapper.Format(c.Name)));
        }

        SelectComboValue(ComboCategory, current);
        _suppressEvents = prev;

        CategoryHelpRow.Visibility = _resourceType == "server" ? Visibility.Collapsed : Visibility.Visible;
        if (_categoryErrors.Count > 0)
        {
            var errNames = _categoryErrors.Keys.Select(k => k switch
            {
                "curseforge" => "CurseForge",
                "modrinth" => "Modrinth",
                "mcmod" => "MC百科",
                _ => k
            });
            CategoryStatusText.Text = "分类暂不可用：" + string.Join(" / ", errNames);
            BtnRetryCategories.Visibility = Visibility.Visible;
        }
        else if (_categoryLoading)
        {
            var loadingNames = new List<string>(2);
            if (ChkSourceCf.IsChecked == true) loadingNames.Add("CurseForge");
            if (ChkSourceMr.IsChecked == true) loadingNames.Add("Modrinth");
            CategoryStatusText.Text = loadingNames.Count > 0
                ? $"正在加载 {string.Join(" / ", loadingNames)} 分类…"
                : "正在加载分类…";
            BtnRetryCategories.Visibility = Visibility.Collapsed;
        }
        else if (ComboCategory.SelectedItem is ComboChoice chosen && chosen.Value.Length > 0)
        {
            CategoryStatusText.Text = $"{chosen.Label}；仅筛选对应来源";
            BtnRetryCategories.Visibility = Visibility.Collapsed;
        }
        else if (ComboCategory.Items.Count > 1)
        {
            CategoryStatusText.Text = "分类标签按所选来源生成";
            BtnRetryCategories.Visibility = Visibility.Collapsed;
        }
        else
        {
            CategoryStatusText.Text = "当前来源暂无可用分类";
            BtnRetryCategories.Visibility = Visibility.Collapsed;
        }
    }

    private void QueueAssociationLookup(int reqVer)
    {
        if (_service is null || !_isPresented || _resourceType is not ("modpack" or "datapack")) return;
        if (ChkSourceMcmod.IsChecked != true) return;
        CancelAssociationLookup();

        var hasPlatform = ChkSourceCf.IsChecked == true || ChkSourceMr.IsChecked == true;
        var candidates = FilterMcmodItems()
            .Where(it => it.Source == "mcmod" && it.WikiId > 0
                         && !_mcmodDetailCache.ContainsKey($"{it.ResourceType}:{it.WikiId}"))
            .ToList();
        if (candidates.Count == 0)
        {
            if (hasPlatform && _sourceStates["mcmod"].Items.Count > 0)
            {
                _associationPaused = false;
                _associationStatus = "已按已确认的百科项目链接合并显示，各来源轮流排列。";
                UpdateSourcesSummary();
            }
            return;
        }

        var cts = new CancellationTokenSource();
        _assocCts = cts;
        var ct = cts.Token;
        _associationPaused = false;
        _associationStatus = hasPlatform
            ? "正在按限速核对百科项目链接，确认后移除对应的 CF / Modrinth 条目…"
            : "";
        UpdateSourcesSummary();

        _ = Task.Run(async () =>
        {
            var done = 0;
            try
            {
                foreach (var item in candidates)
                {
                    if (ct.IsCancellationRequested || reqVer != _requestVersion) return;
                    await Task.Delay(500, ct);
                    var detail = await _service.GetMcmodDetailAsync(item.WikiId, item.ResourceType, ct);
                    done++;
                    var cacheKey = $"{item.ResourceType}:{item.WikiId}";
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || reqVer != _requestVersion) return;
                        _mcmodDetailCache[cacheKey] = detail;
                        _mcmodDetailChecked[cacheKey] = "ok";
                        var hadIcon = !string.IsNullOrWhiteSpace(item.IconUrl);
                        item.ApplyMcmodDetail(detail);
                        var iconFilled = !hadIcon && !string.IsNullOrWhiteSpace(item.IconUrl);
                        foreach (var v in item.MinecraftVersions) EnsureMcVersionOption(v);

                        if (_cardRefsById.TryGetValue(item.Id, out var cardRefs))
                        {
                            cardRefs.MetaText.Text = item.MetaLine;
                            cardRefs.MetaText.ToolTip = item.MinecraftVersions.Length > 2
                                ? string.Join(", ", item.MinecraftVersions)
                                : null;
                            cardRefs.StatText.Text = item.StatText;
                            cardRefs.StatText.Visibility = string.IsNullOrEmpty(item.StatText)
                                ? Visibility.Hidden
                                : Visibility.Visible;
                            cardRefs.DescText.Text = FormatCardDesc(item);
                            if (iconFilled)
                            {
                                var cardStripe = cardRefs.StripeRect;
                                BrowseImageLoader.Load(cardRefs.ArtImg, item.IconUrl, 96, ok =>
                                {
                                    if (cardStripe is not null)
                                        cardStripe.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
                                });
                            }
                        }
                        if (_recRefsById.TryGetValue(item.Id, out var recRefs))
                        {
                            recRefs.SubText.Text = item.MetaLine;
                            if (iconFilled)
                            {
                                var recStripe = recRefs.StripeRect;
                                BrowseImageLoader.Load(recRefs.ArtImg, item.IconUrl, 96, ok =>
                                {
                                    if (recStripe is not null)
                                        recStripe.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
                                });
                            }
                        }
                        if (_discoveryPool.Count > 0 && _discoveryPool[_discoveryIndex % _discoveryPool.Count].Id == item.Id)
                        {
                            BannerDesc.Text = FormatCardDesc(item);
                            BannerMcVer.Text = item.MinecraftVersions.Length > 0 ? item.VersionSummary.Replace("MC ", "") : "未提供";
                            BannerMcVer.ToolTip = item.MinecraftVersions.Length > 0 ? string.Join(", ", item.MinecraftVersions) : null;
                            UpdateBannerSecondMeta(item);
                            if (iconFilled)
                            {
                                _lastBannerKey = $"{item.Id}|{item.BackgroundUrl}|{item.IconUrl}";
                                BrowseImageLoader.Load(BannerImage, item.IconUrl, 480);
                            }
                        }

                        // 原地移除被百科关联确认去重的 CF/Modrinth 卡片，绝不触发全量重建
                        var removedAny = false;
                        if (hasPlatform)
                        {
                            var newKeys = BrowseIdentity.Keys(item);
                            if (newKeys.Count > 0)
                            {
                                var dups = _mergedItems
                                    .Where(other => other.Source is "curseforge" or "modrinth"
                                                    && BrowseIdentity.Keys(other).Any(newKeys.Contains))
                                    .ToList();
                                foreach (var dup in dups)
                                {
                                    _mergedItems.Remove(dup);
                                    if (_cardRefsById.Remove(dup.Id, out var dupRefs))
                                        CardsPanel.Children.Remove(dupRefs.Card);
                                    removedAny = true;
                                }
                                if (removedAny)
                                {
                                    CatalogCountText.Text = $"{_mergedItems.Count} 个条目";
                                    UpdateTranslatePageButton(_mergedItems);
                                }
                            }
                        }

                        if (done >= candidates.Count)
                        {
                            _associationStatus = hasPlatform
                                ? "已按已确认的百科项目链接合并显示，各来源轮流排列。"
                                : "";
                            UpdateSourcesSummary();
                        }
                        else if (removedAny)
                        {
                            UpdateSourcesSummary();
                        }
                    }, DispatcherPriority.Background);
                }
            }
            catch (OperationCanceledException) { }
            catch
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (reqVer != _requestVersion) return;
                    _associationStatus = "百科关联尚未核对完成；未确认的关联不会按名称猜测。";
                    _associationPaused = true;
                    UpdateSourcesSummary();
                }, DispatcherPriority.Background);
            }
        }, ct);
    }
}
