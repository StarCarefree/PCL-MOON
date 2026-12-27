using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using PCL.Core.App.Localization;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

[ContentProperty("SearchTags")]
public partial class PageComp
{
    /// <summary>
    ///     每页展示的结果数量。
    /// </summary>
    public const int pageSize = 40;

    public int page;

    public ModComp.CompProjectStorage storage = new();
    private CancellationTokenSource? _mcmodVerifyCts;
    private List<object>? _defaultSearchTags;
    private bool _isMcmodSourceActive;
    private bool _suppressSourceAutoSearch;

    // 结果 UI 化
    private void Load_OnFinish()
    {
        try
        {
            CancelMcmodBackgroundVerify();
            if (loader.input.source == ModComp.CompSourceType.McMod)
            {
                RenderMcmodResults();
                return;
            }

            HintError.Theme = MyHint.Themes.Yellow;
            ModBase.Log($"[Comp] 开始可视化{TypeNameSpaced}列表，已储藏 {storage.results.Count} 个结果，当前在第 {page + 1} 页");
            // 列表项
            PanProjects.Children.Clear();
            var index = Math.Min(page * pageSize, storage.results.Count - 1);
            foreach (var result in storage.results.GetRange(index, Math.Min(storage.results.Count - index, pageSize)))
            {
                var showQuickDownload = result.Type != ModComp.CompType.ModPack &&
                                        result.Type != ModComp.CompType.DataPack;
                PanProjects.Children.Add(result.ToCompItem(loader.input.gameVersion is null,
                    loader.input.modLoader == ModComp.CompLoaderType.Any &&
                    (PageType == ModComp.CompType.Mod || PageType == ModComp.CompType.ModPack),
                    showQuickDownload));
            }
            // 页码
            CardPages.Visibility =
                storage.results.Count > 40 || storage.curseForgeOffset < storage.curseForgeTotal ||
                storage.modrinthOffset < storage.modrinthTotal
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            LabPage.Text = Lang.Number(page + 1, "N0");
            BtnPageFirst.IsEnabled = page > 1;
            BtnPageFirst.Opacity = page > 1 ? 1d : 0.2d;
            BtnPageLeft.IsEnabled = page > 0;
            BtnPageLeft.Opacity = page > 0 ? 1d : 0.2d;
            var isRightEnabled = storage.results.Count > pageSize * (page + 1) ||
                                 storage.curseForgeOffset < storage.curseForgeTotal ||
                                 storage.modrinthOffset <
                                 storage.modrinthTotal; // 由于 WPF 的未知 bug，读取到的 IsEnabled 可能是错误的值（#3319）
            BtnPageRight.IsEnabled = isRightEnabled;
            BtnPageRight.Opacity = isRightEnabled ? 1d : 0.2d;
            // 错误信息
            if (storage.errorMessage is null)
            {
                HintError.Visibility = Visibility.Collapsed;
            }
            else
            {
                HintError.Visibility = Visibility.Visible;
                HintError.Text = storage.errorMessage;
            }

            // 强制返回顶部
            ScrollToTop();
        }
        catch (Exception ex)
        {
            ModBase.Log(
                ex,
                $"可视化{TypeNameSpaced}列表出错",
                ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Download.Comp.Error.OperationFailed"));
        }
    }

    private void RenderMcmodResults()
    {
        PanProjects.Children.Clear();
        var items = storage.mcmodPages.TryGetValue(page, out var list) ? list : new List<ModComp.CompProject>();
        foreach (var result in items)
            PanProjects.Children.Add(result.ToCompItem(loader.input.gameVersion is null,
                loader.input.modLoader == ModComp.CompLoaderType.Any, false));

        var totalPages = Math.Max(1, storage.mcmodTotalPages);
        CardPages.Visibility = totalPages > 1 ? Visibility.Visible : Visibility.Collapsed;
        LabPage.Text = Lang.Number(page + 1, "N0");
        BtnPageFirst.IsEnabled = page > 1;
        BtnPageFirst.Opacity = page > 1 ? 1d : 0.2d;
        BtnPageLeft.IsEnabled = page > 0;
        BtnPageLeft.Opacity = page > 0 ? 1d : 0.2d;
        var isRightEnabled = page + 1 < totalPages;
        BtnPageRight.IsEnabled = isRightEnabled;
        BtnPageRight.Opacity = isRightEnabled ? 1d : 0.2d;

        var hasPending = storage.mcmodPendingCandidates.TryGetValue(page, out var pending) && pending.Count > 0;
        if (storage.mcmodRateLimited)
        {
            HintError.Theme = MyHint.Themes.Yellow;
            HintError.Visibility = Visibility.Visible;
            HintError.Text = "MC 百科暂时限流，当前仅展示已核验完成的整合包，可稍后重试。";
        }
        else if (hasPending)
        {
            UpdateMcmodVerifyHint();
            StartMcmodBackgroundVerifyAsync(page, loader.input, storage);
        }
        else if (items.Count == 0)
        {
            HintError.Theme = MyHint.Themes.Yellow;
            HintError.Visibility = Visibility.Visible;
            HintError.Text = "本页 MC 百科整合包均仅含引流第三方链接或无可用下载，可翻到下一页继续查看。";
        }
        else
        {
            HintError.Visibility = Visibility.Collapsed;
        }

        ScrollToTop();
    }

    private void UpdateMcmodVerifyHint()
    {
        HintError.Theme = MyHint.Themes.Blue;
        HintError.Visibility = Visibility.Visible;
        HintError.Text = "正在检验整合包资源...";
    }

    private void CancelMcmodBackgroundVerify()
    {
        var cts = _mcmodVerifyCts;
        _mcmodVerifyCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void StartMcmodBackgroundVerifyAsync(int targetPage, ModComp.CompProjectRequest req, ModComp.CompProjectStorage targetStorage)
    {
        if (!targetStorage.mcmodPendingCandidates.TryGetValue(targetPage, out var pendingList) || pendingList.Count == 0)
            return;

        CancelMcmodBackgroundVerify();
        var cts = new CancellationTokenSource();
        _mcmodVerifyCts = cts;
        var ct = cts.Token;

        var queue = new ConcurrentQueue<McmodPack>(pendingList);
        var workerCount = Math.Min(2, pendingList.Count);
        var isSearch = !string.IsNullOrWhiteSpace(req.searchText);
        var gameVersion = string.IsNullOrWhiteSpace(req.gameVersion) ? "" : req.gameVersion.Trim();
        var loaderName = req.modLoader switch
        {
            ModComp.CompLoaderType.Forge => "Forge",
            ModComp.CompLoaderType.NeoForge => "NeoForge",
            ModComp.CompLoaderType.Fabric => "Fabric",
            ModComp.CompLoaderType.Quilt => "Quilt",
            _ => ""
        };
        var categoryId = int.TryParse(req.tag, out var parsedCat) && parsedCat > 0 ? parsedCat : 0;

        _ = Task.Run(async () =>
        {
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var rateLimited = 0;
            var workers = Enumerable.Range(0, workerCount).Select(async _ =>
            {
                while (queue.TryDequeue(out var candidate))
                {
                    if (batchCts.IsCancellationRequested) return;

                    ModComp.CompProject? qualifiedProject = null;
                    try
                    {
                        var detail = await McmodModpackService.GetDetailAsync(candidate.WikiId, batchCts.Token).ConfigureAwait(false);
                        var merged = McmodModpackService.MergeCandidateWithDetail(candidate, detail);
                        var qualified = McmodDownloadFilter.GetQualifiedLinks(merged);
                        if (qualified.Count > 0 && (!isSearch || McmodDownloadFilter.MatchesFilters(merged, gameVersion, loaderName, categoryId)))
                            qualifiedProject = new ModComp.CompProject(merged, qualified);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        if (Interlocked.Exchange(ref rateLimited, 1) == 0)
                        {
                            try { batchCts.Cancel(); } catch { }
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (ct.IsCancellationRequested || !ReferenceEquals(storage, targetStorage) || page != targetPage) return;
                                targetStorage.mcmodRateLimited = true;
                                HintError.Theme = MyHint.Themes.Yellow;
                                HintError.Visibility = Visibility.Visible;
                                HintError.Text = "MC 百科暂时限流，当前仅展示已核验完成的整合包，可稍后重试。";
                            });
                        }
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        ModBase.Log(ex, $"[MCMod] 后台核验整合包 {candidate.WikiId} 失败，已跳过", ModBase.LogLevel.Debug);
                    }

                    if (batchCts.IsCancellationRequested) return;
                    var capturedCandidate = candidate;
                    var capturedProject = qualifiedProject;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || !ReferenceEquals(storage, targetStorage) || page != targetPage) return;
                        pendingList.Remove(capturedCandidate);
                        targetStorage.mcmodPageCheckedCount[targetPage] =
                            (targetStorage.mcmodPageCheckedCount.TryGetValue(targetPage, out var c) ? c : 0) + 1;

                        if (capturedProject is not null)
                        {
                            if (!targetStorage.mcmodPages.TryGetValue(targetPage, out var pageList))
                                targetStorage.mcmodPages[targetPage] = pageList = new List<ModComp.CompProject>();
                            if (pageList.All(p => p.Id != capturedProject.Id))
                            {
                                pageList.Add(capturedProject);
                                PanProjects.Children.Add(capturedProject.ToCompItem(
                                    req.gameVersion is null,
                                    req.modLoader == ModComp.CompLoaderType.Any,
                                    false));
                            }
                        }
                    }, DispatcherPriority.Background);
                }
            }).ToArray();

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            finally
            {
                McmodModpackService.FlushDiskCache();
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }

            if (Volatile.Read(ref rateLimited) == 0 && !ct.IsCancellationRequested)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(storage, targetStorage) || page != targetPage) return;
                    var count = targetStorage.mcmodPages.TryGetValue(targetPage, out var pageList) ? pageList.Count : 0;
                    if (count == 0)
                    {
                        HintError.Theme = MyHint.Themes.Yellow;
                        HintError.Visibility = Visibility.Visible;
                        HintError.Text = "本页 MC 百科整合包均仅含引流第三方链接或无可用下载，可翻到下一页继续查看。";
                    }
                    else
                    {
                        HintError.Visibility = Visibility.Collapsed;
                    }
                });
            }
        }, ct);
    }

    // 自动重试
    private void Load_State(object sender, MyLoading.MyLoadingState state, MyLoading.MyLoadingState oldState)
    {
        switch (loader.State)
        {
            case ModBase.LoadState.Failed:
            {
                var errorMessage = "";
                if (loader.Error is not null)
                    errorMessage = loader.Error.Message;
                if (errorMessage.Contains(Lang.Text("Common.Error.InvalidJson")))
                {
                    ModBase.Log($"[Download] 下载的{TypeNameSpaced}列表 json 文件损坏，已自动重试", ModBase.LogLevel.Debug);
                    ((MyPageRight)Parent).PageLoaderRestart();
                }

                break;
            }
        }
    }

    // 切换页码
    private void BtnPageFirst_Click(object sender, EventArgs e)
    {
        ChangePage(0);
    }

    private void BtnPageLeft_Click(object sender, EventArgs e)
    {
        ChangePage(page - 1);
    }

    private void BtnPageRight_Click(object sender, EventArgs e)
    {
        ChangePage(page + 1);
    }

    private void ChangePage(int newPage)
    {
        CancelMcmodBackgroundVerify();
        CardPages.IsEnabled = false;
        page = newPage;
        ModMain.frmMain.BackToTop();
        ModBase.Log($"[Download] {TypeName}：切换到第 {page + 1} 页");
        ModBase.RunInThread(() =>
        {
            Thread.Sleep(100); // 等待向上滚的动画结束
            ModBase.RunInUi(() => CardPages.IsEnabled = true);
            loader.Start();
        });
    }

    // 安装已有整合包按钮
    private void BtnSearchInstallModPack_Click(object sender, EventArgs e)
    {
        ModModpack.ModpackInstall();
    }

    /// <summary>
    ///     刷新所有已显示项目的收藏状态
    /// </summary>
    public void RefreshAllFavoriteStatus()
    {
        try
        {
            foreach (var item in PanProjects.Children)
                if (item is MyCompItem)
                    ((MyCompItem)item).RefreshFavoriteStatus();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "刷新收藏状态时出错");
        }
    }

    #region 属性

    /// <summary>
    ///     用于 XAML 快速设置的 Tag 下拉框列表。
    /// </summary>
    public ItemCollection SearchTags => ComboSearchTag.Items;

    public static readonly DependencyProperty SupportCurseForgeProperty =
        DependencyProperty.Register("SupportCurseForge", typeof(bool), typeof(PageComp), new PropertyMetadata(true));

    public bool SupportCurseForge
    {
        get => (bool)GetValue(SupportCurseForgeProperty);
        set => SetValue(SupportCurseForgeProperty, value);
    }

    public static readonly DependencyProperty SupportModrinthProperty =
        DependencyProperty.Register("SupportModrinth", typeof(bool), typeof(PageComp), new PropertyMetadata(true));

    public bool SupportModrinth
    {
        get => (bool)GetValue(SupportModrinthProperty);
        set => SetValue(SupportModrinthProperty, value);
    }

    public static readonly DependencyProperty SupportMcmodProperty =
        DependencyProperty.Register("SupportMcmod", typeof(bool), typeof(PageComp), new PropertyMetadata(false));

    public bool SupportMcmod
    {
        get => (bool)GetValue(SupportMcmodProperty);
        set => SetValue(SupportMcmodProperty, value);
    }

    /// <summary>
    ///     英文前后不含空格的可读资源类型名，例如 "Mod"、"整合包"。
    /// </summary>
    public string TypeName => ModComp.GetCompTypeName(PageType);

    /// <summary>
    ///     英文前后含一个空格的可读资源类型名，例如 " Mod "、"整合包"。
    /// </summary>
    public string TypeNameSpaced => TypeName;

    /// <summary>
    ///     该页面对应的资源类型。
    /// </summary>
    public ModComp.CompType PageType
    {
        get => field;
        set
        {
            if (field == value)
                return;
            field = value;
            BtnSearchInstallModPack.Visibility =
                value == ModComp.CompType.ModPack ? Visibility.Visible : Visibility.Collapsed;
            loader.name = Lang.Text("Download.Comp.List.Source.ResourceFetch", TypeName);
            PanSearchBox.HintText = ModComp.GetCompSearchName(value);
            Load.Text = ModComp.GetCompLoadingName(value);
        }
    } = (ModComp.CompType)(-1);

    #endregion

    #region 加载

    /// <summary>
    ///     在切换到页面时，应自动将筛选项设置为与该目标 MC 版本和加载器相同。
    /// </summary>
    public static McInstance targetVersion;

    // 在点击 MyCompItem 时会获取 Loader 的输入，以使资源详情页面可以应用相同的筛选项
    public ModLoader.LoaderTask<ModComp.CompProjectRequest, int> loader;

    private bool isLoaderInited;

    public PageComp()
    {
        loader = new ModLoader.LoaderTask<ModComp.CompProjectRequest, int>(Lang.Text("Download.Comp.List.Source.ResourceFetch", "XXX"), ModComp.CompProjectsGet,
            LoaderInput) { reloadTimeout = 60 * 1000 };
        Loaded += PageCompControls_Inited;
        IsVisibleChanged += PageComp_IsVisibleChanged;
        InitializeComponent();
        Load.StateChanged += Load_State;
        BtnPageFirst.Click += BtnPageFirst_Click;
        BtnPageLeft.Click += BtnPageLeft_Click;
        BtnPageRight.Click += BtnPageRight_Click;
        PanSearchBox.Search += (_, _) => StartNewSearch();
        PanSearchBox.KeyDown += EnterTrigger;
        TextSearchVersion.KeyDown += EnterTrigger;
        BtnSearchReset.Click += (_, _) => ResetFilter();
        BtnSearchInstallModPack.Click += BtnSearchInstallModPack_Click;
        ComboSearchSource.SelectionChanged += ComboSearchSource_SelectionChanged;
    }

    private void ComboSearchSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SupportMcmod)
            UpdateControlsForSource();
        if (isLoaderInited && !_suppressSourceAutoSearch && ComboSearchSource.SelectedItem is not null)
            StartNewSearch();
    }

    private void UpdateControlsForSource()
    {
        var selectedTag = (ComboSearchSource.SelectedItem as FrameworkElement)?.Tag?.ToString();
        var isMcmod = selectedTag == "4";
        if (isMcmod == _isMcmodSourceActive) return;
        _isMcmodSourceActive = isMcmod;

        if (_defaultSearchTags is null && ComboSearchTag.Items.Count > 0)
            _defaultSearchTags = ComboSearchTag.Items.Cast<object>().ToList();

        ComboSearchTag.Items.Clear();
        if (isMcmod)
        {
            ComboSearchTag.Items.Add(new MyComboBoxItem { Tag = "", Content = Lang.Text("Common.Option.All"), IsSelected = true });
            foreach (var cat in McmodCatalog.ModpackCategories)
                ComboSearchTag.Items.Add(new MyComboBoxItem { Tag = cat.Id, Content = cat.Name });
            ComboSearchTag.SelectedIndex = 0;

            foreach (var item in ComboSearchSort.Items.OfType<MyComboBoxItem>())
            {
                var tag = item.Tag?.ToString();
                item.Visibility = tag is "2" or "3" or "4" ? Visibility.Collapsed : Visibility.Visible;
            }
            if ((ComboSearchSort.SelectedItem as MyComboBoxItem)?.Visibility == Visibility.Collapsed)
                ComboSearchSort.SelectedIndex = 0;
        }
        else
        {
            if (_defaultSearchTags is not null)
            {
                foreach (var item in _defaultSearchTags)
                    ComboSearchTag.Items.Add(item);
                if (ComboSearchTag.Items.Count > 0)
                    ComboSearchTag.SelectedIndex = 0;
            }
            foreach (var item in ComboSearchSort.Items.OfType<MyComboBoxItem>())
                item.Visibility = Visibility.Visible;
        }
    }

    private void PageCompControls_Inited(object sender, EventArgs e)
    {
        // 不知道从 Initialized 改成 Loaded 会不会有问题，但用 Initialized 会导致初始的筛选器修改被覆盖回默认值
        if (targetVersion is not null)
        {
            // 设置目标
            ResetFilter(); // 重置筛选器
            TextSearchVersion.Text = targetVersion.Info.VanillaName;

            MyComboBoxItem GetTargetItemByName(string name)
            {
                foreach (MyComboBoxItem Item in ComboSearchLoader.Items)
                    if (string.Equals(Item.Content?.ToString(), name, StringComparison.OrdinalIgnoreCase))
                        return Item;
                return (MyComboBoxItem)ComboSearchLoader.Items[0];
            }

            ;
            if (targetVersion.Info.HasForge)
                ComboSearchLoader.SelectedItem = GetTargetItemByName("Forge");
            else if (targetVersion.Info.HasFabric)
                ComboSearchLoader.SelectedItem = GetTargetItemByName("Fabric");
            else if (targetVersion.Info.HasNeoForge)
                ComboSearchLoader.SelectedItem = GetTargetItemByName("NeoForge");
            else if (targetVersion.Info.HasQuilt) ComboSearchLoader.SelectedItem = GetTargetItemByName("Quilt");
            targetVersion = null;
            // 如果已经完成请求，则重新开始
            if (isLoaderInited)
                StartNewSearch();
            ScrollToHome();
        }

        // 加载器初始化
        if (isLoaderInited)
            return;
        isLoaderInited = true;
        if (_defaultSearchTags is null && ComboSearchTag.Items.Count > 0)
            _defaultSearchTags = ComboSearchTag.Items.Cast<object>().ToList();
        ((MyPageRight)Parent).PageLoaderInit(Load, PanLoad, PanContent, PanAlways, loader, _ => Load_OnFinish(),
            LoaderInput);
        // 将最高 Drop 加入筛选
        if (ModDownload.AllDrops is not null && ModDownload.AllDrops.Count != 0 && ModDownload.AllDrops.First() > 250)
        {
            var highestVersion = McInstanceInfo.DropToVersion(ModDownload.AllDrops.First());
            if ((((MyComboBoxItem)TextSearchVersion.Items[1]).Content.ToString() ?? "") !=
                (highestVersion ?? "")) // 0 是全部
                TextSearchVersion.Items.Insert(1, new MyComboBoxItem { Content = highestVersion });
        }

        // 根据页面类型控制加载器选择的显示
        if (PageType == ModComp.CompType.Shader)
        {
            LabLoader.Visibility = Visibility.Visible;
            ComboSearchLoader.Visibility = Visibility.Collapsed;
            ComboSearchShaderLoader.Visibility = Visibility.Visible;
        }
        else if (PageType == ModComp.CompType.Mod || PageType == ModComp.CompType.ModPack)
        {
            LabLoader.Visibility = Visibility.Visible;
            ComboSearchLoader.Visibility = Visibility.Visible;
            ComboSearchShaderLoader.Visibility = Visibility.Collapsed;
        }
        else
        {
            LabLoader.Visibility = Visibility.Collapsed;
            ComboSearchLoader.Visibility = Visibility.Collapsed;
            ComboSearchShaderLoader.Visibility = Visibility.Collapsed;
        }
    }

    private void PageComp_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            RefreshAllFavoriteStatus();
            if (isLoaderInited &&
                loader.State == ModBase.LoadState.Finished &&
                loader.input.source == ModComp.CompSourceType.McMod &&
                !storage.mcmodRateLimited &&
                storage.mcmodPendingCandidates.TryGetValue(page, out var pending) &&
                pending.Count > 0)
            {
                StartMcmodBackgroundVerifyAsync(page, loader.input, storage);
            }
        }
        else
        {
            CancelMcmodBackgroundVerify();
        }
    }

    private ModComp.CompProjectRequest LoaderInput()
    {
        var request = new ModComp.CompProjectRequest(PageType, storage, (page + 1) * pageSize);
        var gameVersion = TextSearchVersion.Text == Lang.Text("Download.Comp.Filter.Version.AllInputAvailable") ? null :
            TextSearchVersion.Text.Contains(".") || TextSearchVersion.Text.Contains("w") ? TextSearchVersion.Text :
            null;
        var modLoader = ModComp.CompLoaderType.Any;
        if (PageType == ModComp.CompType.Mod || PageType == ModComp.CompType.ModPack) // 只有 Mod 考虑加载器
        {
            modLoader = (ModComp.CompLoaderType)ModBase.Val(((MyComboBoxItem)ComboSearchLoader.SelectedItem).Tag);
            if (gameVersion is not null && gameVersion.Contains(".") && ModBase.Val(gameVersion.Split(".")[1]) < 14d &&
                modLoader == ModComp.CompLoaderType.Forge) // 1.14-
                                                           // 选择了 Forge
                modLoader = ModComp.CompLoaderType.Any; // 此时，视作没有筛选 Mod Loader（因为部分老 Mod 没有设置自己支持的加载器）
        }

        request.searchText = PanSearchBox.Text;
        request.gameVersion = gameVersion;
        var selectedTag = (ComboSearchTag.SelectedItem as FrameworkElement)?.Tag?.ToString();
        var loaderTag = (ComboSearchShaderLoader.SelectedItem as FrameworkElement)?.Tag?.ToString();

        request.tag = PageType == ModComp.CompType.Shader
            ? string.IsNullOrEmpty(loaderTag)
                ? selectedTag
                : selectedTag + loaderTag
            : selectedTag;
        request.modLoader =
            (ModComp.CompLoaderType)(PageType == ModComp.CompType.Mod || PageType == ModComp.CompType.ModPack
                ? ModBase.Val(((MyComboBoxItem)ComboSearchLoader.SelectedItem).Tag)
                : (double)ModComp.CompLoaderType.Any);
        request.source = (ModComp.CompSourceType)ModBase.Val(((MyComboBoxItem)ComboSearchSource.SelectedItem).Tag);
        request.mcmodPage = page + 1;
        request.sort = (ModComp.CompSortType)ModBase.Val(((MyComboBoxItem)ComboSearchSort.SelectedItem).Tag);
        return request;
    }

    #endregion

    #region 搜索

    // 搜索按钮
    private void StartNewSearch()
    {
        CancelMcmodBackgroundVerify();
        page = 0;
        object argInput = LoaderInput();
        if (loader.ShouldStart(ref argInput))
            storage = new ModComp.CompProjectStorage(); // 避免连续搜索两次使得 CompProjectStorage 引用丢失（#1311）
        loader.Start();
    }

    private void EnterTrigger(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            StartNewSearch();
    }

    public void SearchFor(string name, string? minecraft, ModComp.CompLoaderType loaderType)
    {
        PanSearchBox.Text = name ?? "";
        TextSearchVersion.Text = string.IsNullOrWhiteSpace(minecraft)
            ? Lang.Text("Download.Comp.Filter.Version.AllInputAvailable")
            : minecraft;
        var tag = ((int)loaderType).ToString();
        foreach (MyComboBoxItem item in ComboSearchLoader.Items)
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
                ComboSearchLoader.SelectedItem = item;
        loader.lastFinishedTime = 0L;
        StartNewSearch();
    }

    // 重置按钮
    private void ResetFilter()
    {
        CancelMcmodBackgroundVerify();
        _suppressSourceAutoSearch = true;
        try
        {
            PanSearchBox.Text = "";
            TextSearchVersion.Text = Lang.Text("Download.Comp.Filter.Version.AllInputAvailable");
            TextSearchVersion.SelectedIndex = 0;
            ComboSearchSource.SelectedIndex = 0;
            ComboSearchTag.SelectedIndex = 0;
            ComboSearchLoader.SelectedIndex = 0;
            ComboSearchShaderLoader.SelectedIndex = 0;
            ComboSearchSort.SelectedIndex = 0;
            loader.lastFinishedTime = 0L; // 要求强制重新开始
        }
        finally
        {
            _suppressSourceAutoSearch = false;
        }
    }

    private void BtnSearchReset_Click(object sender, EventArgs e)
    {
        ResetFilter();
    }

    public void DetachForUnload()
    {
        CancelMcmodBackgroundVerify();
        PanProjects.Children.Clear();
        storage = new ModComp.CompProjectStorage();
    }

    #endregion
}