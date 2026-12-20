using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PCL.Core.Minecraft.Launcher;
using PCL.Core.UI;

namespace PCL;

public partial class HybridBrowseView
{
    private BrowseServerItem? _activeJoinServer;

    private async Task LoadMcListsAsync()
    {
        if (_service is null || _mcListsLoading) return;
        _mcListsLoading = true;
        ServersStatusText.Text = "正在拉取 MCLists 推荐服务器列表…";
        try
        {
            _mcListsServers = (await _service.FetchMcListsServersAsync()).ToList();
            _mcListsLoaded = true;
        }
        catch (Exception ex)
        {
            ServersStatusText.Text = "MCLists 拉取失败：" + ex.Message;
        }
        finally
        {
            _mcListsLoading = false;
            RenderServers();
        }
    }

    private void RenderServers()
    {
        ServerCardsPanel.Children.Clear();
        var items = new List<BrowseServerItem>();
        if (_library is not null)
            items.AddRange(_library.CatalogServers.Select(BrowseServerItem.FromDefinition));
        items.AddRange(BrowseServerStore.Load().Select(BrowseServerItem.FromDefinition));
        if (ChkSourceMclists.IsChecked == true)
            items.AddRange(_mcListsServers);

        if (!string.IsNullOrWhiteSpace(_query))
        {
            items = items.Where(s => s.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
                                     || s.Address.Contains(_query, StringComparison.OrdinalIgnoreCase)
                                     || s.Description.Contains(_query, StringComparison.OrdinalIgnoreCase)
                                     || s.Minecraft.Contains(_query, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        ServersStatusText.Text = $"共 {items.Count} 个服务器 · 点击「一键进入」选择游戏版本或热进服";

        foreach (var srv in items)
            ServerCardsPanel.Children.Add(BuildServerCard(srv));
    }

    private Border BuildServerCard(BrowseServerItem srv)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Browse.CardBorder"),
            MinHeight = 142
        };

        var dock = new DockPanel();

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Browse.BadgeCatalogBg");
        var badgeText = new TextBlock
        {
            Text = srv.Local ? "本地" : srv.Source == "mclists" ? "MCLists" : "推荐",
            FontSize = 10.5
        };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.BadgeCatalogFg");
        badge.Child = badgeText;
        DockPanel.SetDock(badge, Dock.Right);
        top.Children.Add(badge);

        var name = new TextBlock
        {
            Text = srv.Name,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ink");
        top.Children.Add(name);
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);

        var addr = new TextBlock
        {
            Text = string.Join(" · ", new[] { srv.Address, string.IsNullOrEmpty(srv.Minecraft) ? "" : "MC " + srv.Minecraft }.Where(x => x.Length > 0)),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        addr.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Gold");
        DockPanel.SetDock(addr, Dock.Top);
        dock.Children.Add(addr);

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (!string.IsNullOrWhiteSpace(srv.Address))
        {
            var joinBtn = new Button
            {
                Content = "一键进入",
                Style = (Style)FindResource("Browse.PrimaryBtn"),
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                FontSize = 12,
                Margin = new Thickness(0, 0, 8, 0)
            };
            joinBtn.Click += (_, e) => { e.Handled = true; OpenServerJoin(srv); };
            actions.Children.Add(joinBtn);
        }
        if (!string.IsNullOrWhiteSpace(srv.Website))
        {
            var webBtn = new Button
            {
                Content = "网站 ↗",
                Style = (Style)FindResource("Browse.Btn"),
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 8, 0)
            };
            webBtn.Click += (_, e) => { e.Handled = true; ModBase.OpenWebsite(srv.Website); };
            actions.Children.Add(webBtn);
        }
        if (srv.Local)
        {
            var delBtn = new Button
            {
                Content = "移除",
                Style = (Style)FindResource("Browse.CancelBtn"),
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5
            };
            delBtn.Click += (_, e) =>
            {
                e.Handled = true;
                BrowseServerStore.Remove(srv.Id);
                RenderServers();
            };
            actions.Children.Add(delBtn);
        }
        DockPanel.SetDock(actions, Dock.Bottom);
        dock.Children.Add(actions);

        var desc = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(srv.Description) ? "暂无服务器介绍。" : srv.Description,
            FontSize = 12,
            LineHeight = 19,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 38,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        dock.Children.Add(desc);

        AttachCardHoverOverlay(card, dock, artImg: null, translateBtn: null, keepTranslateVisible: null);
        return card;
    }

    private void OpenServerJoin(BrowseServerItem srv)
    {
        if (_library is null) return;
        _activeJoinServer = srv;
        ServerJoinTitle.Text = srv.Name;
        var ver = string.IsNullOrWhiteSpace(srv.Minecraft) ? "版本未知" : "MC " + srv.Minecraft;
        var vanillaNote = srv.Vanilla ? " · 支持原版客户端" : "";
        ServerJoinSubtitle.Text = $"{srv.Address} · {ver}{vanillaNote} · 使用 PCL-MOON javaagent 进入；加载失败时游戏继续启动，不会崩溃。";

        ServerJoinGroupsPanel.Children.Clear();
        var options = _library.GetServerInstanceOptions();

        bool MatchVer(string instMc) =>
            !string.IsNullOrWhiteSpace(srv.Minecraft) &&
            string.Equals(instMc, srv.Minecraft, StringComparison.OrdinalIgnoreCase);

        var readySessions = options.Where(o => o.IsRunning && o.LinkState is not ("connected" or "connecting")).ToList();
        var busySessions = options.Where(o => o.IsRunning && o.LinkState is ("connected" or "connecting")).ToList();
        var matchedPacks = options.Where(o => !o.IsRunning && !o.IsVanilla && MatchVer(o.Minecraft)).ToList();
        var matchedVanilla = options.Where(o => !o.IsRunning && o.IsVanilla && MatchVer(o.Minecraft)).ToList();
        var others = options.Where(o => !o.IsRunning && !MatchVer(o.Minecraft)).ToList();

        var totalRows = 0;

        if (readySessions.Count > 0)
        {
            AddJoinGroupHeader("已启动且未进服（免重启热进服）");
            foreach (var opt in readySessions)
            {
                totalRows++;
                var desc = opt.LinkState == "unsupported" ? "javaagent 未适配，可能无法自动进入" : $"当前状态：{opt.LinkState}";
                AddJoinRow(opt.Name, desc, "进入", enabled: true, () => ExecuteJoin(new LauncherLibrary.ServerJoinRequest(
                    srv.Id, srv.Address, srv.Minecraft, srv.Vanilla, SessionId: opt.SessionId)));
            }
        }

        if (busySessions.Count > 0)
        {
            AddJoinGroupHeader("已在服务器中");
            foreach (var opt in busySessions)
            {
                totalRows++;
                AddJoinRow(opt.Name, $"{opt.LinkState} · 请先在游戏里退出当前服务器", "不可用", enabled: false, () => { });
            }
        }

        if (matchedPacks.Count > 0)
        {
            AddJoinGroupHeader("已安装客户端整合包");
            foreach (var opt in matchedPacks)
            {
                totalRows++;
                AddJoinRow(opt.Name, $"MC {opt.Minecraft} · 版本匹配", "启动", enabled: true, () => ExecuteJoin(new LauncherLibrary.ServerJoinRequest(
                    srv.Id, srv.Address, srv.Minecraft, srv.Vanilla, InstanceName: opt.Name)));
            }
        }

        if (matchedVanilla.Count > 0 || (srv.Vanilla && !string.IsNullOrWhiteSpace(srv.Minecraft)))
        {
            AddJoinGroupHeader("原版客户端");
            foreach (var opt in matchedVanilla)
            {
                totalRows++;
                AddJoinRow(opt.Name, $"原版 {opt.Minecraft} · 版本匹配", "启动", enabled: true, () => ExecuteJoin(new LauncherLibrary.ServerJoinRequest(
                    srv.Id, srv.Address, srv.Minecraft, srv.Vanilla, InstanceName: opt.Name)));
            }
            if (srv.Vanilla && !string.IsNullOrWhiteSpace(srv.Minecraft) && matchedVanilla.Count == 0)
            {
                totalRows++;
                AddJoinRow($"原版 {srv.Minecraft}", "没有对应原版实例时将自动下载并进入", "下载", enabled: true, () => ExecuteJoin(new LauncherLibrary.ServerJoinRequest(
                    srv.Id, srv.Address, srv.Minecraft, srv.Vanilla, Choice: "vanilla")));
            }
        }

        if (others.Count > 0)
        {
            AddJoinGroupHeader("其他已有游戏（跨版本进入）");
            foreach (var opt in others)
            {
                totalRows++;
                var mcLabel = string.IsNullOrWhiteSpace(opt.Minecraft) ? "未知版本" : $"MC {opt.Minecraft}";
                AddJoinRow(opt.Name, $"{mcLabel} · 与服务器版本不同，仍可启动进入", "启动", enabled: true, () => ExecuteJoin(new LauncherLibrary.ServerJoinRequest(
                    srv.Id, srv.Address, srv.Minecraft, srv.Vanilla, InstanceName: opt.Name, AllowMismatch: true)));
            }
        }

        // 推荐整合包：服务器自带 packs + 默认 Fabulously Optimized 去重
        var offers = srv.Packs.ToList();
        if (!string.IsNullOrWhiteSpace(srv.Minecraft) &&
            offers.All(p => p.Id != PackCatalog.FabulouslyOptimizedId && !string.Equals(p.Name, "Fabulously Optimized", StringComparison.OrdinalIgnoreCase)))
        {
            offers.Add(PackCatalog.RecommendedFabric(srv.Minecraft));
        }
        if (offers.Count > 0)
        {
            AddJoinGroupHeader("推荐整合包");
            foreach (var offer in offers)
            {
                totalRows++;
                var meta = string.Join(" · ", new[] { string.IsNullOrWhiteSpace(offer.Minecraft) ? "" : "MC " + offer.Minecraft, offer.Loader }.Where(x => x.Length > 0));
                AddJoinRow(offer.Name, string.IsNullOrEmpty(meta) ? "跳转启动器搜索并下载" : meta, "下载", enabled: true, () => ExecuteJoin(new LauncherLibrary.ServerJoinRequest(
                    srv.Id, srv.Address, srv.Minecraft, srv.Vanilla, Choice: "pack:" + offer.Id, PackName: offer.Name, Loader: offer.Loader)));
            }
        }

        if (totalRows == 0)
        {
            var empty = new TextBlock
            {
                Text = "没有可直接进入的版本，可返回列表或打开服务器官网查看要求。",
                FontSize = 12.5,
                Margin = new Thickness(0, 14, 0, 14),
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
            ServerJoinGroupsPanel.Children.Add(empty);
        }

        ServerJoinOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(ServerJoinCard, ServerJoinOverlay);
    }

    private void AddJoinGroupHeader(string title)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 10, 0, 6)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Gold");
        ServerJoinGroupsPanel.Children.Add(tb);
    }

    private void AddJoinRow(string title, string desc, string actionText, bool enabled, Action onClick)
    {
        var row = new Border
        {
            MinHeight = 52,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Opacity = enabled ? 1 : 0.55,
            Cursor = enabled ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow
        };
        row.SetResourceReference(Border.BackgroundProperty, "Browse.Raised2");
        row.SetResourceReference(Border.BorderBrushProperty, "Browse.Line");

        var dock = new DockPanel();
        var actionBtn = new Button
        {
            Content = actionText,
            Style = (Style)FindResource(enabled ? "Browse.PrimaryBtn" : "Browse.Btn"),
            Height = 30,
            MinWidth = 64,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center
        };
        actionBtn.Click += (_, e) => { e.Handled = true; if (enabled) onClick(); };
        DockPanel.SetDock(actionBtn, Dock.Right);
        dock.Children.Add(actionBtn);

        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var t = new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Ink");
        var d = new TextBlock { Text = desc, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        d.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
        copy.Children.Add(t);
        copy.Children.Add(d);
        dock.Children.Add(copy);

        row.Child = dock;
        if (enabled) row.MouseLeftButtonUp += (_, _) => onClick();
        ServerJoinGroupsPanel.Children.Add(row);
    }

    private async void ExecuteJoin(LauncherLibrary.ServerJoinRequest req)
    {
        if (_library is null || _form is null) return;
        CloseServerJoin();
        try
        {
            await _library.JoinServerAsync(req, _form);
        }
        catch (Exception ex)
        {
            HintService.Hint("进入服务器失败：" + ex.Message, HintType.Error);
        }
    }

    private void CloseServerJoin() => ServerJoinOverlay.Visibility = Visibility.Collapsed;
    private void BtnCloseServerJoin_Click(object sender, RoutedEventArgs e) => CloseServerJoin();
    private void ServerJoinOverlay_BackdropClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => CloseServerJoin();

    private void BtnAddServer_Click(object sender, RoutedEventArgs e)
    {
        AddSrvNameBox.Text = "";
        AddSrvAddrBox.Text = "";
        AddSrvVerBox.Text = "";
        AddSrvDescBox.Text = "";
        AddServerOverlay.Visibility = Visibility.Visible;
        HybridMotion.Pop(AddServerCard, AddServerOverlay);
    }

    private void BtnCloseAddServer_Click(object sender, RoutedEventArgs e) => AddServerOverlay.Visibility = Visibility.Collapsed;
    private void AddServerOverlay_BackdropClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => AddServerOverlay.Visibility = Visibility.Collapsed;

    private async void BtnSaveAddServer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await BrowseServerStore.AddAsync(
                AddSrvNameBox.Text.Trim(),
                AddSrvAddrBox.Text.Trim(),
                AddSrvVerBox.Text.Trim(),
                AddSrvDescBox.Text.Trim(),
                "");
            AddServerOverlay.Visibility = Visibility.Collapsed;
            RenderServers();
        }
        catch (Exception ex)
        {
            HintService.Hint("保存服务器失败：" + ex.Message, HintType.Error);
        }
    }
}
