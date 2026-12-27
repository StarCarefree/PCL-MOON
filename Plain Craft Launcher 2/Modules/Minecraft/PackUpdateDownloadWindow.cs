using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

/// <summary>Modal client-pack picker: downloading does not install or alter the old instance.</summary>
internal sealed partial class PackUpdateDownloadWindow : Window
{
    private readonly McInstance _instance;
    private readonly Button _btnModePlatform, _btnModeNetdisk;
    private readonly StackPanel _platformPanel, _netdiskPanel;
    private readonly WrapPanel _metaBar, _netdiskShortcuts;
    private readonly Border _netdiskStatusDot, _netdiskBaiduBanner;
    private readonly ComboBox _sources, _packQuerySource, _sort;
    private readonly TextBox _packQuery, _search, _netdiskUrl, _netdiskPasscode;
    private readonly TreeView _versions;
    private readonly ListBox _netdiskList;
    private readonly CheckBox _onlyCurrent;
    private readonly TextBlock _project, _summary, _details, _status, _netdiskAccountText, _netdiskBaiduHint;
    private readonly ProgressBar _progress;
    private readonly Button _refresh, _btnPackSearch, _btnNetdiskLoad, _btnNetdiskUp, _btnNetdiskAuth, _more, _download, _update, _cancel, _website;
    private readonly List<PackDownloadVersion> _allVersions = [];
    private readonly Dictionary<string, bool> _expandedGroups = new(StringComparer.Ordinal);
    private PackDownloadVersion? SelectedVersion => (_versions.SelectedItem as TreeViewItem)?.Tag as PackDownloadVersion;
    private SourceChoice? SelectedSource => _sources.SelectedItem as SourceChoice;
    private CancellationTokenSource? _work;
    private PackIdentity? _identity;
    private PackDownloadVersion? _downloadedVersion;
    private int _page;
    private bool _hasMore, _initializing, _closeRequested;
    private string _lastSearchWebsiteUrl = "";
    private string _lastSearchWarning = "";
    internal string? SelectedArchive { get; private set; }
    internal PackIdentity? DownloadedIdentity { get; private set; }

    internal PackUpdateDownloadWindow(McInstance instance)
    {
        _instance = instance;
        ServerUi.ApplyTheme(this);
        Title = "PCL-MOON · 下载整合包更新";
        Width = 860; Height = Math.Min(800, SystemParameters.WorkArea.Height - 50);
        MinWidth = 640; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(24, 18, 24, 20) };
        var header = new StackPanel();
        var titleBlock = ServerUi.Text("下载新的客户端整合包", 22);
        titleBlock.FontWeight = FontWeights.SemiBold;
        titleBlock.Margin = new Thickness(0, 0, 0, 6);
        header.Children.Add(titleBlock);

        _metaBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        _metaBar.Children.Add(MakePill(instance.Name, strong: true));
        _project = ServerUi.Text("正在查找对应项目……", 12, muted: true);
        _project.Margin = new Thickness(4, 0, 0, 0);
        _project.VerticalAlignment = VerticalAlignment.Center;
        _metaBar.Children.Add(_project);
        header.Children.Add(_metaBar);

        var modeHost = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 12)
        };
        modeHost.SetResourceReference(Border.BackgroundProperty, "Hybrid.Surface");
        modeHost.SetResourceReference(Border.BorderBrushProperty, "Hybrid.Line");
        var modeRow = new StackPanel { Orientation = Orientation.Horizontal };
        _btnModePlatform = new Button { Content = "平台版本 / 搜索整合包", Margin = new Thickness(0) };
        _btnModePlatform.SetResourceReference(FrameworkElement.StyleProperty, "Server.SegmentButtonActive");
        _btnModePlatform.Click += (_, _) => SetMode(false);
        _btnModeNetdisk = new Button { Content = "从网盘获取（夸克 / 123 / 百度）", Margin = new Thickness(4, 0, 0, 0) };
        _btnModeNetdisk.SetResourceReference(FrameworkElement.StyleProperty, "Server.SegmentButton");
        _btnModeNetdisk.Click += (_, _) => SetMode(true);
        modeRow.Children.Add(_btnModePlatform);
        modeRow.Children.Add(_btnModeNetdisk);
        modeHost.Child = modeRow;
        header.Children.Add(modeHost);

        _platformPanel = new StackPanel();
        var packSearchRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        packSearchRow.ColumnDefinitions.Add(new ColumnDefinition());
        packSearchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
        packSearchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _packQuery = new TextBox
        {
            MaxLength = 200, Margin = new Thickness(0, 0, 8, 0),
            Tag = "输入整合包名搜索，或粘贴 MC百科 / CurseForge / Modrinth / 网盘分享链接回车",
            ToolTip = "输入整合包名搜索，或直接粘贴 MC百科 / CurseForge / Modrinth / 夸克 / 123 / 百度分享链接并回车"
        };
        _packQuerySource = new ComboBox { Margin = new Thickness(0, 0, 8, 0) };
        foreach (var label in new[] { "全部来源", "CurseForge", "Modrinth", "MC百科" }) _packQuerySource.Items.Add(label);
        _packQuerySource.SelectedIndex = 0;
        _btnPackSearch = ServerUi.Button("搜索整合包", async (_, _) => await SearchPacksAsync());
        _btnPackSearch.Margin = new Thickness(0);
        Grid.SetColumn(_packQuerySource, 1);
        Grid.SetColumn(_btnPackSearch, 2);
        packSearchRow.Children.Add(_packQuery);
        packSearchRow.Children.Add(_packQuerySource);
        packSearchRow.Children.Add(_btnPackSearch);
        var packSearchLabel = ServerUi.Text("搜索整合包或粘贴链接", 12, muted: true);
        packSearchLabel.Margin = new Thickness(0, 0, 0, 5);
        _platformPanel.Children.Add(packSearchLabel);
        _platformPanel.Children.Add(packSearchRow);

        var sources = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _refresh = ServerUi.Button("重新查找 / 刷新", async (_, _) => await LoadAsync(false));
        _refresh.Margin = new Thickness(0);
        DockPanel.SetDock(_refresh, Dock.Right); sources.Children.Add(_refresh);
        _sources = new ComboBox { Margin = new Thickness(0, 0, 8, 0) };
        sources.Children.Add(_sources); _platformPanel.Children.Add(sources);

        var filterLabel = ServerUi.Text("筛选与排序当前项目版本", 12, muted: true);
        filterLabel.Margin = new Thickness(0, 0, 0, 5);
        _platformPanel.Children.Add(filterLabel);
        var filters = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        filters.ColumnDefinitions.Add(new ColumnDefinition());
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(172) });
        _search = new TextBox
        {
            MaxLength = 160, Margin = new Thickness(0, 0, 8, 0),
            Tag = "筛选当前项目版本 / 文件名 / MC / 加载器，例如：1.21.11 Fabric",
            ToolTip = "空格分隔多个关键词；MC 版本精确匹配"
        };
        _sort = new ComboBox { Margin = new Thickness(0) };
        foreach (var label in new[] { "最新发布", "最早发布", "名称 A–Z", "MC 版本（高→低）" }) _sort.Items.Add(label);
        _sort.SelectedIndex = 0; Grid.SetColumn(_sort, 1);
        filters.Children.Add(_search); filters.Children.Add(_sort); _platformPanel.Children.Add(filters);

        var grouping = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var groupTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _onlyCurrent = new CheckBox { Content = "仅显示当前 MC", IsChecked = true, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        var expandAll = ServerUi.Button("全部展开", (_, _) => SetGroupsExpanded(true));
        expandAll.SetResourceReference(FrameworkElement.StyleProperty, "Server.SubtleButton");
        expandAll.Margin = new Thickness(0, 0, 6, 0);
        var collapseAll = ServerUi.Button("全部折叠", (_, _) => SetGroupsExpanded(false));
        collapseAll.SetResourceReference(FrameworkElement.StyleProperty, "Server.SubtleButton");
        collapseAll.Margin = new Thickness(0);
        groupTools.Children.Add(_onlyCurrent);
        groupTools.Children.Add(expandAll);
        groupTools.Children.Add(collapseAll);
        DockPanel.SetDock(groupTools, Dock.Left);
        grouping.Children.Add(groupTools);
        _summary = ServerUi.Text("版本将按 Minecraft 版本分组。", 12, muted: true);
        _summary.Margin = new Thickness(12, 0, 0, 0);
        _summary.VerticalAlignment = VerticalAlignment.Center;
        _summary.HorizontalAlignment = HorizontalAlignment.Right;
        _summary.TextAlignment = TextAlignment.Right;
        grouping.Children.Add(_summary);
        _platformPanel.Children.Add(grouping);
        header.Children.Add(_platformPanel);

        _netdiskPanel = new StackPanel { Visibility = Visibility.Collapsed };
        _netdiskShortcuts = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        _netdiskPanel.Children.Add(_netdiskShortcuts);
        var netdiskLabel = ServerUi.Text("网盘分享链接", 12, muted: true);
        netdiskLabel.Margin = new Thickness(0, 0, 0, 5);
        _netdiskPanel.Children.Add(netdiskLabel);
        var netdiskInputRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        netdiskInputRow.ColumnDefinitions.Add(new ColumnDefinition());
        netdiskInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
        netdiskInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _netdiskUrl = new TextBox
        {
            Margin = new Thickness(0, 0, 8, 0),
            Tag = "粘贴夸克 / 123 / 百度分享链接（支持含提取码的整段文本）",
            ToolTip = "支持夸克 / 123 / 百度分享链接或整段分享文本"
        };
        _netdiskPasscode = new TextBox
        {
            MaxLength = 16, Margin = new Thickness(0, 0, 8, 0),
            Tag = "提取码（可选）",
            ToolTip = "提取码（可选）"
        };
        _btnNetdiskLoad = ServerUi.Button("读取目录", async (_, _) => await SearchNetdiskFromInputAsync(), primary: true);
        _btnNetdiskLoad.Margin = new Thickness(0);
        Grid.SetColumn(_netdiskPasscode, 1);
        Grid.SetColumn(_btnNetdiskLoad, 2);
        netdiskInputRow.Children.Add(_netdiskUrl);
        netdiskInputRow.Children.Add(_netdiskPasscode);
        netdiskInputRow.Children.Add(_btnNetdiskLoad);
        _netdiskPanel.Children.Add(netdiskInputRow);

        var accountCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 8)
        };
        accountCard.SetResourceReference(Border.BackgroundProperty, "Hybrid.Surface");
        accountCard.SetResourceReference(Border.BorderBrushProperty, "Hybrid.Line");
        var accountRow = new DockPanel();
        _btnNetdiskUp = ServerUi.Button("返回上级", async (_, _) =>
        {
            if (_activeNetdiskLink is null || _netdiskPathStack.Count == 0) return;
            await LoadNetdiskDirectoryAsync(_activeNetdiskLink, _netdiskPathStack.Pop(), pushHistory: false);
        });
        _btnNetdiskUp.SetResourceReference(FrameworkElement.StyleProperty, "Server.SubtleButton");
        _btnNetdiskUp.Margin = new Thickness(0);
        _btnNetdiskAuth = ServerUi.Button("登录网盘", (_, _) =>
        {
            var kind = _activeNetdiskLink?.Kind
                ?? (NetdiskLinkParser.TryParse(_netdiskUrl.Text, out var p) ? p.Kind : NetdiskProviderKind.None);
            if (kind is NetdiskProviderKind.Quark or NetdiskProviderKind.Pan123 or NetdiskProviderKind.Baidu)
            {
                ShowNetdiskLoginDialog(kind);
                RefreshNetdiskAccountBar();
            }
        });
        _btnNetdiskAuth.SetResourceReference(FrameworkElement.StyleProperty, "Server.SubtleButton");
        _btnNetdiskAuth.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(_btnNetdiskUp, Dock.Right);
        DockPanel.SetDock(_btnNetdiskAuth, Dock.Right);
        accountRow.Children.Add(_btnNetdiskUp);
        accountRow.Children.Add(_btnNetdiskAuth);

        var accountInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _netdiskStatusDot = new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center
        };
        _netdiskStatusDot.SetResourceReference(Border.BackgroundProperty, "Hybrid.Muted");
        _netdiskAccountText = ServerUi.Text("请输入夸克 / 123 / 百度网盘分享链接。", 12.5, muted: true);
        _netdiskAccountText.Margin = new Thickness(0);
        _netdiskAccountText.VerticalAlignment = VerticalAlignment.Center;
        accountInfo.Children.Add(_netdiskStatusDot);
        accountInfo.Children.Add(_netdiskAccountText);
        accountRow.Children.Add(accountInfo);
        accountCard.Child = accountRow;
        _netdiskPanel.Children.Add(accountCard);

        _netdiskBaiduBanner = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed
        };
        _netdiskBaiduBanner.SetResourceReference(Border.BackgroundProperty, "Hybrid.AccentSoft");
        _netdiskBaiduBanner.SetResourceReference(Border.BorderBrushProperty, "Hybrid.AccentBorder");
        var baiduGrid = new Grid();
        baiduGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        baiduGrid.ColumnDefinitions.Add(new ColumnDefinition());
        var baiduBar = new Border
        {
            Width = 3, CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(6, 7, 0, 7)
        };
        baiduBar.SetResourceReference(Border.BackgroundProperty, "Hybrid.Accent");
        _netdiskBaiduHint = ServerUi.Text("提示：百度网盘非会员下载大于 300MB 的非视频普通文件可能限速，建议优先选用 Modrinth / CurseForge / 夸克 / 123 或使用会员账号。", 12);
        _netdiskBaiduHint.Margin = new Thickness(10, 7, 12, 7);
        Grid.SetColumn(_netdiskBaiduHint, 1);
        baiduGrid.Children.Add(baiduBar);
        baiduGrid.Children.Add(_netdiskBaiduHint);
        _netdiskBaiduBanner.Child = baiduGrid;
        _netdiskPanel.Children.Add(_netdiskBaiduBanner);
        header.Children.Add(_netdiskPanel);

        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        _details = ServerUi.Text("请选择客户端版本。", 12, muted: true);
        _details.Margin = new Thickness(0, 0, 0, 6);
        footer.Children.Add(_details);
        _progress = new ProgressBar { Minimum = 0, Maximum = 1, Margin = new Thickness(0, 2, 0, 6) };
        footer.Children.Add(_progress);
        _status = ServerUi.Text("正在准备……", 12.5);
        _status.Margin = new Thickness(0, 0, 0, 10);
        footer.Children.Add(_status);

        var actions = new DockPanel { LastChildFill = false };
        var leftActions = new StackPanel { Orientation = Orientation.Horizontal };
        _website = ServerUi.Button("打开网站（可选）", OpenWebsite);
        _website.Margin = new Thickness(0, 0, 8, 0);
        _more = ServerUi.Button("加载更多版本", async (_, _) => await LoadAsync(true));
        _more.Margin = new Thickness(0);
        leftActions.Children.Add(_website);
        leftActions.Children.Add(_more);
        DockPanel.SetDock(leftActions, Dock.Left);

        var rightActions = new StackPanel { Orientation = Orientation.Horizontal };
        _cancel = ServerUi.Button("取消", (_, _) => _work?.Cancel());
        _cancel.Margin = new Thickness(0, 0, 8, 0);
        _download = ServerUi.Button("下载所选版本", Download_Click, primary: true);
        _download.Margin = new Thickness(0, 0, 8, 0);
        _update = ServerUi.Button("使用此包更新", Update_Click, primary: true);
        _update.Margin = new Thickness(0);
        rightActions.Children.Add(_cancel);
        rightActions.Children.Add(_download);
        rightActions.Children.Add(_update);
        DockPanel.SetDock(rightActions, Dock.Right);

        actions.Children.Add(leftActions);
        actions.Children.Add(rightActions);
        footer.Children.Add(actions); DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

        var center = new Grid();
        _versions = new TreeView { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _netdiskList = new ListBox { Visibility = Visibility.Collapsed };
        _netdiskList.SetResourceReference(ItemsControl.ItemTemplateProperty, "Server.NetdiskItemTemplate");

        center.Children.Add(_versions);
        center.Children.Add(_netdiskList);
        root.Children.Add(center);
        Content = root;

        _versions.SelectedItemChanged += (_, _) =>
        {
            _details.Text = SelectedVersion is { } version ? "文件：" + version.FileName + "\n" + version : "请选择客户端版本（展开 MC 分组）。";
            UpdateControls();
        };
        _netdiskList.SelectionChanged += (_, _) =>
        {
            if (_netdiskList.SelectedItem is NetdiskListItem item)
                _details.Text = item.Entry.Directory ? $"文件夹：{item.Entry.Name}（双击进入）" : $"文件：{item.Entry.Name}";
            else
                _details.Text = "请选择网盘中的 .zip 或 .mrpack 整合包文件。";
            UpdateControls();
        };
        _netdiskList.MouseDoubleClick += async (_, _) =>
        {
            if (_work is not null || _activeNetdiskLink is null) return;
            if (_netdiskList.SelectedItem is NetdiskListItem { Entry.Directory: true } dir)
                await LoadNetdiskDirectoryAsync(_activeNetdiskLink, dir.Entry.Path, pushHistory: true);
        };
        _netdiskUrl.TextChanged += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_netdiskPasscode.Text)
                && NetdiskLinkParser.TryParse(_netdiskUrl.Text, out var parsed)
                && !string.IsNullOrEmpty(parsed.Passcode))
                _netdiskPasscode.Text = parsed.Passcode;
            RefreshNetdiskAccountBar();
        };
        _netdiskUrl.KeyDown += async (_, e) => { if (e.Key == Key.Enter && _work is null) { e.Handled = true; await SearchNetdiskFromInputAsync(); } };
        _netdiskPasscode.KeyDown += async (_, e) => { if (e.Key == Key.Enter && _work is null) { e.Handled = true; await SearchNetdiskFromInputAsync(); } };
        _packQuery.KeyDown += async (_, e) => { if (e.Key == Key.Enter && _work is null) { e.Handled = true; await SearchPacksAsync(); } };

        _sources.SelectionChanged += async (_, _) => { if (!_initializing && _work is null) await LoadAsync(false); };
        _search.TextChanged += (_, _) => ApplyFilters();
        _sort.SelectionChanged += (_, _) => ApplyFilters();
        _onlyCurrent.Checked += (_, _) => ApplyFilters();
        _onlyCurrent.Unchecked += (_, _) => ApplyFilters();
        Loaded += async (_, _) => await LoadAsync(false);
        Closing += OnClosing;
        UpdateControls();
    }

    private async Task SearchPacksAsync()
    {
        if (_work is not null) return;
        var query = _packQuery.Text.Trim();
        if (query.Length == 0)
        {
            _status.Text = "请输入整合包名称关键词，或直接粘贴 MC百科 / CurseForge / Modrinth / 网盘分享链接。";
            return;
        }
        _lastSearchWarning = "";
        _lastSearchWebsiteUrl = "";

        if (TryParseNetdiskInput(query, null, null, out var netdiskLink))
        {
            _netdiskUrl.Text = netdiskLink.CanonicalUrl;
            _netdiskPasscode.Text = netdiskLink.Passcode;
            SetMode(true);
            await LoadNetdiskDirectoryAsync(netdiskLink, "", pushHistory: false);
            return;
        }

        if (McmodDownloadFilter.TryExtractModpackWikiId(query, out var directWikiId))
        {
            _initializing = true;
            try
            {
                _sources.Items.Clear();
                _sources.Items.Add(new SourceChoice($"MC百科 · #{directWikiId}",
                    McmodPack: new McmodPack { WikiId = directWikiId, Name = $"MC百科 #{directWikiId}" },
                    WebsiteUrl: $"https://www.mcmod.cn/modpack/{directWikiId}.html"));
                _sources.SelectedIndex = 0;
            }
            finally { _initializing = false; }
            await LoadAsync(false);
            return;
        }

        var singleLink = ModComp.TryExtractSingleResourceLink(query);
        if (!string.IsNullOrEmpty(singleLink))
        {
            _work = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var linkToken = _work.Token;
            UpdateControls();
            _progress.IsIndeterminate = true;
            _status.Text = "正在解析项目链接……";
            SourceChoice? resolvedChoice = null;
            try
            {
                var pid = await Task.Run(() => ModComp.ResolveLinkToProjectId(singleLink), linkToken).WaitAsync(linkToken);
                if (!string.IsNullOrEmpty(pid) && Uri.TryCreate(singleLink, UriKind.Absolute, out var uri))
                {
                    var isMr = uri.Host.Contains("modrinth.com", StringComparison.OrdinalIgnoreCase);
                    var src = isMr ? "modrinth" : "curseforge";
                    resolvedChoice = new SourceChoice($"{(isMr ? "Modrinth" : "CurseForge")} · {pid}",
                        new PackDownloadProject(src, pid), WebsiteUrl: singleLink);
                }
                else
                {
                    _status.Text = "未能从该链接解析出整合包项目 ID，请确认链接有效。";
                }
            }
            catch (OperationCanceledException) { _status.Text = "解析链接超时或已取消。"; }
            catch (Exception ex) { Failed("解析链接失败", ex); }
            finally { EndWork(); }
            if (resolvedChoice is not null && _work is null)
            {
                _initializing = true;
                try
                {
                    _sources.Items.Clear();
                    _sources.Items.Add(resolvedChoice);
                    _sources.SelectedIndex = 0;
                }
                finally { _initializing = false; }
                await LoadAsync(false);
            }
            return;
        }

        _work = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = _work.Token;
        UpdateControls();
        _progress.IsIndeterminate = true;
        _status.Text = $"正在搜索整合包 “{query}”……";
        var found = new List<SourceChoice>();
        var errors = new List<string>();
        var mode = _packQuerySource.SelectedIndex;
        if (mode is 0 or 3)
        {
            try { _lastSearchWebsiteUrl = McmodCatalog.SearchAddress(query).AbsoluteUri; } catch { }
        }
        else if (mode == 1)
        {
            _lastSearchWebsiteUrl = "https://www.curseforge.com/minecraft/search?class=modpacks&search=" + Uri.EscapeDataString(query);
        }
        else if (mode == 2)
        {
            _lastSearchWebsiteUrl = "https://modrinth.com/modpacks?q=" + Uri.EscapeDataString(query);
        }
        try
        {
            var tasks = new List<Task<(List<SourceChoice> Items, string? Error)>>();
            if (mode is 0 or 1) tasks.Add(SearchPlatformAsync("curseforge", query, token));
            if (mode is 0 or 2) tasks.Add(SearchPlatformAsync("modrinth", query, token));
            if (mode is 0 or 3) tasks.Add(SearchMcmodAsync(query, token));
            var batches = await Task.WhenAll(tasks).ConfigureAwait(true);
            foreach (var batch in batches)
            {
                found.AddRange(batch.Items);
                if (!string.IsNullOrWhiteSpace(batch.Error)) errors.Add(batch.Error);
            }
            if (mode is 0 or 3)
            {
                foreach (var preset in GetSharedLibrary().CatalogPacks
                    .Where(p => !string.IsNullOrWhiteSpace(p.ShareUrl) && p.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Take(5))
                {
                    if (TryParseNetdiskInput(preset.ShareUrl, preset.Description, preset.Name, out _))
                    {
                        var mcmodFake = new McmodPack { WikiId = 0, Name = preset.Name, Description = preset.Description, Links = [new McmodLink("预设网盘", preset.ShareUrl, preset.Description)] };
                        found.Add(new SourceChoice($"预设包 · {preset.Name}（网盘直下）", McmodPack: mcmodFake, WebsiteUrl: preset.ShareUrl));
                    }
                }
            }

            _lastSearchWarning = string.Join("；", errors);
            if (found.Count == 0)
            {
                _status.Text = errors.Count > 0
                    ? _lastSearchWarning + " 可点击「打开网站（可选）」在浏览器搜索后，直接复制整合包链接或网盘链接粘贴到上方搜索框。"
                    : $"未搜索到与 “{query}” 匹配的整合包，可换关键词、点击「打开网站（可选）」在浏览器查找后粘贴链接，或切换到网盘模式。";
                return;
            }
            _initializing = true;
            try
            {
                _sources.Items.Clear();
                foreach (var item in found) _sources.Items.Add(item);
                _sources.SelectedIndex = 0;
            }
            finally { _initializing = false; }
        }
        catch (OperationCanceledException) { _status.Text = "搜索已取消或超时，可重试。"; }
        catch (Exception ex) { Failed("搜索整合包失败", ex); }
        finally { EndWork(); }

        if (_sources.SelectedItem is not null && _work is null)
            await LoadAsync(false);
    }

    private static async Task<(List<SourceChoice> Items, string? Error)> SearchPlatformAsync(string source, string query, CancellationToken token)
    {
        var label = source == "modrinth" ? "Modrinth" : "CurseForge";
        try
        {
            var addr = PlatformPackCatalog.SearchAddress(source, 1, query);
            var json = await Task.Run(() => ModDownload.DlModRequest(addr.AbsoluteUri), token).WaitAsync(token).ConfigureAwait(false);
            var page = PlatformPackCatalog.ParsePage(source, json, 1);
            var items = page.Items.Take(15).Select(p =>
                new SourceChoice($"{label} · {p.Name}", new PackDownloadProject(source, p.ProjectId), WebsiteUrl: p.Website)).ToList();
            return (items, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return ([], $"{label} 搜索失败：{ex.Message}"); }
    }

    private static async Task<(List<SourceChoice> Items, string? Error)> SearchMcmodAsync(string query, CancellationToken token)
    {
        var items = new List<SourceChoice>();
        var seen = new HashSet<int>();
        string? error = null;
        try
        {
            var page = await McmodModpackService.SharedCatalog.SearchModpacksPageAsync(query, 1, token).ConfigureAwait(false);
            foreach (var p in page.Items.Take(15))
            {
                if (seen.Add(p.WikiId))
                    items.Add(new SourceChoice($"MC百科 · {p.Name}", McmodPack: p, WebsiteUrl: p.Website));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        foreach (var cached in McmodModpackService.SearchCachedPacks(query, 15))
        {
            if (seen.Add(cached.WikiId))
                items.Add(new SourceChoice($"MC百科 · {cached.Name}（本地缓存）", McmodPack: cached, WebsiteUrl: cached.Website));
        }

        return (items, items.Count > 0 && error is not null ? error + "（已展示本地缓存匹配项）" : error);
    }

    private async Task LoadAsync(bool more)
    {
        if (_work is not null) return;
        _work = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = _work.Token;
        UpdateControls();
        _status.Text = more ? "正在加载更多版本……" : "正在查找项目和客户端版本……";
        _progress.IsIndeterminate = true;
        NetdiskShareLink? autoSwitchNetdisk = null;
        try
        {
            if (!more)
            {
                _allVersions.Clear(); _versions.Items.Clear(); _expandedGroups.Clear(); _hasMore = false;
                SelectedArchive = null; DownloadedIdentity = null; _downloadedVersion = null;
                _downloadedSha256 = null; _downloadedNetdiskFile = null;
                if (_identity is null)
                {
                    _identity = await Task.Run(() => PackIdentityLookup.ResolveInstalled(_instance), token).WaitAsync(token);
                    PackIdentityStore.Save(_instance.PathInstance, _identity);
                    UpdateMetaBar(_identity);
                    _onlyCurrent.Content = "仅显示当前 MC " + _identity.MinecraftVersion;
                    _initializing = true;
                    try
                    {
                        _sources.Items.Clear();
                        foreach (var project in PackUpdateDownloads.Projects(_identity))
                            _sources.Items.Add(new SourceChoice(project.ToString(), project, WebsiteUrl: PackUpdateProject.DownloadPage(new PackIdentity
                            {
                                ModrinthId = project.Source == "modrinth" ? project.Id : "",
                                CurseForgeId = project.Source == "curseforge" ? project.Id : ""
                            })));
                        if (_sources.Items.Count > 0) _sources.SelectedIndex = 0;
                    }
                    finally { _initializing = false; }
                }
            }

            PackDownloadProject? target = SelectedSource?.PlatformProject;
            if (SelectedSource?.McmodPack is { } mcmodPack && target is null)
            {
                _status.Text = $"正在解析 MC百科 “{mcmodPack.Name}” 的下载链接……";
                McmodPack detail;
                if (mcmodPack.WikiId == 0)
                    detail = mcmodPack;
                else
                {
                    try
                    {
                        detail = await McmodModpackService.GetDetailAsync(mcmodPack.WikiId, token);
                    }
                    catch when (mcmodPack.Links.Length > 0)
                    {
                        detail = mcmodPack;
                    }
                }
                var qualified = McmodDownloadFilter.GetQualifiedLinks(detail);
                _mcmodNetdiskLinks.Clear();
                _mcmodNetdiskLinks.AddRange(qualified.Where(l => l.Kind is McmodDownloadLinkKind.Quark or McmodDownloadLinkKind.Pan123 or McmodDownloadLinkKind.Baidu));
                PopulateMcmodNetdiskShortcuts();

                var cfLink = qualified.FirstOrDefault(l => l.Kind == McmodDownloadLinkKind.CurseForge);
                var mrLink = qualified.FirstOrDefault(l => l.Kind == McmodDownloadLinkKind.Modrinth);
                if (mrLink is not null)
                {
                    var pid = await Task.Run(() => ModComp.ResolveLinkToProjectId(mrLink.Url), token).WaitAsync(token);
                    if (!string.IsNullOrEmpty(pid)) target = new PackDownloadProject("modrinth", pid);
                }
                if (target is null && cfLink is not null)
                {
                    var pid = await Task.Run(() => ModComp.ResolveLinkToProjectId(cfLink.Url), token).WaitAsync(token);
                    if (!string.IsNullOrEmpty(pid)) target = new PackDownloadProject("curseforge", pid);
                }
                if (target is null && _mcmodNetdiskLinks.Count > 0)
                {
                    var first = _mcmodNetdiskLinks[0];
                    if (TryParseNetdiskInput(first.Url, first.Description, first.Label, out var parsed))
                    {
                        _netdiskUrl.Text = parsed.CanonicalUrl;
                        _netdiskPasscode.Text = parsed.Passcode;
                        autoSwitchNetdisk = parsed;
                        _status.Text = $"该 MC百科整合包仅提供网盘链接，已为你切换到{NetdiskLabel(parsed.Kind)}读取目录……";
                    }
                }
                if (target is null && autoSwitchNetdisk is null)
                {
                    _status.Text = "该 MC百科条目未提供 CurseForge / Modrinth 或夸克 / 123 / 百度网盘直下链接。";
                    return;
                }
            }

            if (autoSwitchNetdisk is null)
            {
                UpdateControls();
                if (target is null)
                {
                    _status.Text = "未自动匹配到 CurseForge / Modrinth 项目。可直接在上方搜索整合包名称，或切换到「从网盘获取」粘贴链接。";
                    return;
                }
                var page = more ? _page + 1 : 0;
                var address = PackUpdateDownloads.Address(target, page);
                var json = await Task.Run(() => ModDownload.DlModRequest(address.AbsoluteUri), token).WaitAsync(token);
                var versions = PackUpdateDownloads.Parse(target, json);
                foreach (var version in versions)
                    if (!_allVersions.Any(v => v.Id == version.Id)) _allVersions.Add(version);
                _page = page; _hasMore = PackUpdateDownloads.HasMore(target, json, page);
                ApplyFilters();
                var extra = _mcmodNetdiskLinks.Count > 0 ? $" 同时检测到 {_mcmodNetdiskLinks.Count} 个网盘链接，可随时切换到「从网盘获取」。" : "";
                var warn = _lastSearchWarning.Length > 0 ? "（" + _lastSearchWarning + "）" : "";
                _status.Text = _allVersions.Count == 0
                    ? "当前页没有可直接下载且带校验值的客户端包，可加载更多版本或切换来源。" + extra + warn
                    : $"已加载 {_allVersions.Count} 个客户端版本。搜索和排序作用于已加载版本；测试版 / 预览版请谨慎使用。" + extra + warn;
            }
        }
        catch (OperationCanceledException) { _status.Text = "查找已取消或超时，可以重试。"; }
        catch (Exception ex) { Failed("获取版本列表失败", ex); }
        finally { EndWork(); }

        if (autoSwitchNetdisk is not null && _work is null)
        {
            SetMode(true);
            await LoadNetdiskDirectoryAsync(autoSwitchNetdisk, "", pushHistory: false);
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_netdiskMode)
        {
            await DownloadNetdiskSelectionAsync();
            return;
        }
        if (_work is not null || SelectedVersion is not { } version) return;
        var extension = Path.GetExtension(version.FileName);
        var save = new SaveFileDialog
        {
            Title = "保存客户端整合包", FileName = version.FileName, DefaultExt = extension,
            Filter = extension.Equals(".mrpack", StringComparison.OrdinalIgnoreCase) ? "Modrinth 整合包 (*.mrpack)|*.mrpack" : "客户端整合包 (*.zip)|*.zip",
            AddExtension = true, OverwritePrompt = true
        };
        if (save.ShowDialog(this) != true) return;
        if (!Path.GetExtension(save.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = "请保持整合包文件扩展名 " + extension; return;
        }
        await DownloadAsync(version, save.FileName);
    }

    private async Task DownloadAsync(PackDownloadVersion version, string target)
    {
        if (_work is not null) return;
        _work = new CancellationTokenSource(TimeSpan.FromHours(2));
        var token = _work.Token;
        SelectedArchive = null; DownloadedIdentity = null; _downloadedVersion = null;
        _downloadedSha256 = null; _downloadedNetdiskFile = null;
        _progress.IsIndeterminate = false; _progress.Value = 0;
        UpdateControls();
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PCL-MOON/2.15 (Minecraft launcher)");
            var transfer = new PackTransfer(http);
            var work = _work;
            var progress = new Progress<double>(value =>
            {
                if (!ReferenceEquals(_work, work)) return;
                _progress.Value = value;
                _status.Text = value >= 1 ? "下载完成，正在校验整合包格式……" : $"正在下载 {version.FileName} · {value:P0}";
            });
            Exception? last = null;
            var downloaded = false;
            foreach (var url in ModDownload.DlSourceModDownloadGet(version.Url).Distinct())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await transfer.DownloadAsync(url, target, version.Hash, version.Algorithm, progress, token);
                    downloaded = true; last = null; break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { last = ex; }
            }
            if (last is not null) throw last;
            if (!downloaded || !File.Exists(target)) throw new IOException("下载源未返回文件。");
            var clues = await Task.Run(() => PackCluesReader.Read(target, version.ProjectId, version.Source), token).WaitAsync(token);
            SelectedArchive = target; _downloadedVersion = version;
            DownloadedIdentity = (_identity ?? new PackIdentity()) with
            {
                Source = version.Source,
                Version = clues.Version.Length > 0 ? clues.Version : version.Version,
                MinecraftVersion = clues.MinecraftVersion,
                CurseForgeId = version.Source == "curseforge" ? version.ProjectId : "",
                ModrinthId = version.Source == "modrinth" ? version.ProjectId : "",
                McmodId = ""
            };
            DownloadedIdentity = DownloadedIdentity with { Website = PackUpdateProject.DownloadPage(DownloadedIdentity) };
            _status.Text = "下载和哈希校验完成：" + SelectedArchive + "\n可使用此包更新，也可以关闭窗口稍后导入。旧版本尚未改动。";
        }
        catch (OperationCanceledException) { _status.Text = "下载已取消或超时，未完成的临时文件已清理，可重试。"; }
        catch (Exception ex) { Failed("下载失败，可重试或选择打开网站", ex); }
        finally { EndWork(); }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_work is not null || SelectedArchive is null) return;
        if (_netdiskMode)
        {
            if (_downloadedSha256 is null || !Equals(SelectedNetdiskFile, _downloadedNetdiskFile)) return;
            _work = new CancellationTokenSource();
            var tok = _work.Token;
            UpdateControls();
            try
            {
                _status.Text = "正在再次核对网盘下载文件……"; _progress.IsIndeterminate = true;
                var hash = await ComputeSha256Async(SelectedArchive, tok);
                if (!hash.Equals(_downloadedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("文件已发生变化，请重新下载。");
                DialogResult = true;
            }
            catch (OperationCanceledException) { _status.Text = "核对已取消。"; }
            catch (Exception ex) { SelectedArchive = null; DownloadedIdentity = null; _downloadedSha256 = null; Failed("无法使用此文件更新", ex); }
            finally { EndWork(); }
            return;
        }

        if (_downloadedVersion is null || SelectedVersion != _downloadedVersion) return;
        _work = new CancellationTokenSource();
        var token = _work.Token;
        UpdateControls();
        try
        {
            _status.Text = "正在再次核对下载文件……"; _progress.IsIndeterminate = true;
            var path = SelectedArchive; var version = _downloadedVersion;
            var hash = await Task.Run(async () =>
            {
                await using var input = File.OpenRead(path);
                using var algorithm = IncrementalHash.CreateHash(version.Algorithm);
                var buffer = new byte[131072]; int read;
                while ((read = await input.ReadAsync(buffer, token)) > 0) algorithm.AppendData(buffer, 0, read);
                return Convert.ToHexString(algorithm.GetHashAndReset());
            }, token);
            if (!hash.Equals(version.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("文件已发生变化，请重新下载。");
            DialogResult = true;
        }
        catch (OperationCanceledException) { _status.Text = "核对已取消。"; }
        catch (Exception ex) { SelectedArchive = null; DownloadedIdentity = null; Failed("无法使用此文件更新", ex); }
        finally { EndWork(); }
    }

    private void OpenWebsite(object sender, RoutedEventArgs e)
    {
        if (_netdiskMode && _activeNetdiskLink is { } nlink)
        {
            ModBase.OpenWebsite(nlink.CanonicalUrl);
            return;
        }
        var url = SelectedSource?.WebsiteUrl;
        if (string.IsNullOrEmpty(url)) url = _lastSearchWebsiteUrl;
        if (string.IsNullOrEmpty(url) && _identity is not null)
            url = PackUpdateProject.DownloadPage(_identity);
        if (!string.IsNullOrEmpty(url)) ModBase.OpenWebsite(url);
    }

    private void ApplyFilters()
    {
        var selected = SelectedVersion;
        var current = _identity?.MinecraftVersion ?? "";
        var groups = PackDownloadBrowser.Browse(_allVersions, _search.Text, _onlyCurrent.IsChecked == true ? current : "",
            (PackDownloadSort)Math.Max(0, _sort.SelectedIndex));
        _versions.Items.Clear();
        TreeViewItem? selection = null;
        foreach (var group in groups)
        {
            var expanded = _search.Text.Trim().Length > 0 || (_expandedGroups.TryGetValue(group.Minecraft, out var saved) ? saved
                : group.Minecraft == current || current.Length == 0 && _versions.Items.Count == 0);
            var node = new TreeViewItem
            {
                Header = new TextBlock
                {
                    Text = $"Minecraft {group.Minecraft}" + (group.Minecraft == current ? " · 当前版本" : "") + $"（{group.Versions.Count}）",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                Tag = group.Minecraft, IsExpanded = expanded
            };
            node.Expanded += (_, e) => { if (e.OriginalSource == node) _expandedGroups[group.Minecraft] = true; };
            node.Collapsed += (_, e) => { if (e.OriginalSource == node) _expandedGroups[group.Minecraft] = false; };
            foreach (var version in group.Versions)
            {
                var row = new TreeViewItem
                {
                    Header = new TextBlock { Text = version.ToString(), FontSize = 13, TextWrapping = TextWrapping.Wrap },
                    Tag = version, ToolTip = version.FileName
                };
                node.Items.Add(row);
                if (Equals(version, selected)) selection = row;
                else if (selection is null && node.IsExpanded) selection = row;
            }
            _versions.Items.Add(node);
        }
        if (selection is not null) selection.IsSelected = true;
        var count = groups.SelectMany(g => g.Versions).Select(v => v.Id).Distinct().Count();
        _summary.Text = count == 0 ? $"没有匹配版本（已加载 {_allVersions.Count} 个）。可清空搜索、取消“仅当前 MC”或加载更多。"
            : $"显示 {count} / {_allVersions.Count} 个版本，{groups.Count} 个 MC 分组。点击分组箭头展开或折叠。";
        UpdateControls();
    }

    private void SetGroupsExpanded(bool expanded)
    {
        foreach (TreeViewItem node in _versions.Items)
        {
            _expandedGroups[(string)node.Tag] = expanded;
            node.IsExpanded = expanded;
        }
    }

    private void UpdateControls()
    {
        var idle = _work is null;
        _btnModePlatform.IsEnabled = _btnModeNetdisk.IsEnabled = idle;
        _sources.IsEnabled = _versions.IsEnabled = _refresh.IsEnabled = _search.IsEnabled = _sort.IsEnabled = idle;
        _packQuery.IsEnabled = _packQuerySource.IsEnabled = _btnPackSearch.IsEnabled = idle;
        _onlyCurrent.IsEnabled = idle && !string.IsNullOrEmpty(_identity?.MinecraftVersion);
        _more.Visibility = _netdiskMode ? Visibility.Collapsed : Visibility.Visible;
        _more.IsEnabled = !_netdiskMode && idle && _hasMore;
        _netdiskUrl.IsEnabled = _netdiskPasscode.IsEnabled = _btnNetdiskLoad.IsEnabled = _netdiskList.IsEnabled = idle;
        _btnNetdiskUp.IsEnabled = idle && _netdiskPathStack.Count > 0;
        _btnNetdiskAuth.IsEnabled = idle && (_activeNetdiskLink is not null || NetdiskLinkParser.TryParse(_netdiskUrl.Text, out _));
        _download.IsEnabled = idle && (_netdiskMode ? SelectedNetdiskFile is not null : SelectedVersion is not null);
        _update.IsEnabled = idle && SelectedArchive is not null && (_netdiskMode
            ? _downloadedSha256 is not null && Equals(SelectedNetdiskFile, _downloadedNetdiskFile)
            : Equals(SelectedVersion, _downloadedVersion));
        _cancel.IsEnabled = !idle;
        _website.IsEnabled = _netdiskMode
            ? _activeNetdiskLink is not null
            : !string.IsNullOrEmpty(SelectedSource?.WebsiteUrl)
              || !string.IsNullOrEmpty(_lastSearchWebsiteUrl)
              || (_identity is not null && PackUpdateProject.DownloadPage(_identity).Length > 0);
    }

    private static Border MakePill(string text, bool accent = false, bool strong = false)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 6, 4)
        };
        pill.SetResourceReference(Border.BackgroundProperty, accent ? "Hybrid.AccentSoft" : "Hybrid.Surface");
        pill.SetResourceReference(Border.BorderBrushProperty, accent ? "Hybrid.AccentBorder" : "Hybrid.Line");
        var block = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.NoWrap
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, accent ? "Hybrid.Accent" : (strong ? "Hybrid.Text" : "Hybrid.Muted"));
        pill.Child = block;
        return pill;
    }

    private void UpdateMetaBar(PackIdentity identity)
    {
        _metaBar.Children.Clear();
        _metaBar.Children.Add(MakePill(identity.Name, strong: true));
        _metaBar.Children.Add(MakePill("MC " + (identity.MinecraftVersion.Length > 0 ? identity.MinecraftVersion : "未知"), accent: true));
        _metaBar.Children.Add(MakePill(identity.Version.Length > 0 ? "当前版本 " + identity.Version : "整合包版本未知"));
        _project.Text = identity.Name;
    }

    private void EndWork()
    {
        _work?.Dispose(); _work = null; _progress.IsIndeterminate = false;
        UpdateControls();
        if (_closeRequested) Close();
    }

    private void Failed(string message, Exception ex)
    {
        ModBase.Log(ex, message, ModBase.LogLevel.Debug);
        _status.Text = message + "：" + ex.Message + "\n旧版本没有改动。";
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_work is null || DialogResult == true) return;
        e.Cancel = true; _closeRequested = true; _work.Cancel();
        _status.Text = "正在取消并清理临时文件……";
    }
}
