using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

public partial class HybridBrowseView
{
    private const int DiscoveryLimit = 8;
    private bool? _lastHeroIsPreset;
    private int _heroAnimVersion;

    private static string ResourceTypeLabel(string type) => type switch
    {
        "datapack" => "数据包",
        "world" => "地图",
        "shader" => "光影包",
        "resourcepack" => "材质包",
        "plugin" => "服务器插件",
        "server" => "服务器",
        _ => "整合包"
    };

    private void RebuildPresets()
    {
        if (_library is null) return;
        var list = new List<BrowseItem>();
        foreach (var pack in _library.CatalogPacks)
        {
            var installed = _library.TryGetInstalled(pack.Id, out _, out var installedVer);
            var hasUpdate = _library.TryGetUpdate(pack.Id, out var plan);
            list.Add(BrowseItem.FromPackDefinition(pack, installed, hasUpdate, installedVer, hasUpdate ? plan.Url : ""));
        }
        _presetItems = list;
    }

    private void RebuildDiscoveryPool()
    {
        _discoveryPool = _mergedItems.Take(DiscoveryLimit).ToList();
        if (_discoveryIndex >= _discoveryPool.Count) _discoveryIndex = 0;

        HeroPagerPanel.Visibility = _discoveryPool.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        BtnBannerPrev.IsEnabled = _discoveryPool.Count >= 2;
        BtnBannerNext.IsEnabled = _discoveryPool.Count >= 2;

        if (_isPresented && _discoveryPool.Count >= 2 && !_discoveryTimer.IsEnabled) _discoveryTimer.Start();
        else if (_discoveryPool.Count < 2) _discoveryTimer.Stop();

        RenderHeroStage(animated: false);
        RenderRecommendList();
    }

    private void RenderHeroStage(bool animated)
    {
        if (_discoveryPool.Count == 0)
        {
            var anyLoading = _sourceStates.Values.Any(s => s.Loading);
            BannerSourceText.Text = "来源发现";
            BannerStateBadge.Visibility = Visibility.Collapsed;
            BannerTitle.Text = anyLoading
                ? (string.IsNullOrEmpty(_query) ? "正在加载来源发现…" : $"正在搜索「{_query}」…")
                : "暂无可展示条目";
            BannerDesc.Text = anyLoading
                ? "正在从已勾选的资源来源获取匹配结果，请稍候。"
                : "调整上方搜索词、资源来源或筛选条件以浏览更多内容。";
            BannerMcVer.Text = "未提供";
            BannerPackVer.Text = "未提供";
            BannerInstalledVer.Text = "未提供";
            BannerInstalledWrap.Visibility = Visibility.Collapsed;
            BannerProgressPanel.Visibility = Visibility.Collapsed;
            BtnBannerPrimary.Visibility = Visibility.Collapsed;
            BtnBannerCancel.Visibility = Visibility.Collapsed;
            BtnBannerVersions.Visibility = Visibility.Collapsed;
            BtnBannerMore.Visibility = Visibility.Collapsed;
            BannerHintText.Text = "";
            StageSubtitleText.Text = anyLoading ? "正在获取最新结果" : "当前来源暂无条目";
            BrowseImageLoader.Clear(BannerImage);
            BannerImage.Visibility = Visibility.Collapsed;
            BannerCounterText.Text = "0 / 0";
            return;
        }

        var item = _discoveryPool[_discoveryIndex % _discoveryPool.Count];
        var isPreset = item.Source == "mcl" && item.PackDef is not null;
        BannerCounterText.Text = $"{_discoveryIndex + 1} / {_discoveryPool.Count}";
        StageSubtitleText.Text = $"{item.SourceLabel} · 当前来源与筛选中的条目";

        UpdateHeroModeVisuals(isPreset);

        // 避免轮播或宿主定时刷新时重复解码同一张图
        var key = $"{item.Id}|{item.BackgroundUrl}|{item.IconUrl}";
        var keyChanged = key != _lastBannerKey;
        if (keyChanged)
        {
            _lastBannerKey = key;
            var imgUrl = isPreset
                ? (!string.IsNullOrWhiteSpace(item.BackgroundUrl) ? item.BackgroundUrl : item.IconUrl)
                : item.IconUrl;
            var targetImgOpacity = isPreset ? 1.0 : 0.52;
            if (!string.IsNullOrWhiteSpace(imgUrl))
            {
                if (animated)
                {
                    BrowseImageLoader.Load(BannerImage, imgUrl, isPreset ? 720 : 480, ok =>
                    {
                        if (ok) AnimateOpacity(BannerImage, targetImgOpacity, 170, from: 0.12);
                    });
                }
                else
                {
                    BrowseImageLoader.Load(BannerImage, imgUrl, isPreset ? 720 : 480);
                }
            }
            else
            {
                BrowseImageLoader.Clear(BannerImage);
                BannerImage.BeginAnimation(UIElement.OpacityProperty, null);
                BannerImage.Visibility = Visibility.Collapsed;
            }
            if (animated) AnimateHeroTransition();
        }

        BannerSourceBadge.SetResourceReference(Border.BackgroundProperty, "Browse.BadgeCatalogBg");
        BannerSourceBadge.SetResourceReference(Border.BorderBrushProperty, "Browse.LineStrong");
        BannerSourceText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.BadgeCatalogFg");
        BannerSourceText.Text = $"{item.SourceLabel} · {ResourceTypeLabel(item.ResourceType)}";
        BannerTitle.Text = item.Name;
        BannerDesc.Text = FormatCardDesc(item);

        BannerMcVer.Text = item.MinecraftVersions.Length > 0 ? item.VersionSummary.Replace("MC ", "") : "未提供";
        BannerMcVer.ToolTip = item.MinecraftVersions.Length > 0 ? string.Join(", ", item.MinecraftVersions) : null;
        UpdateBannerSecondMeta(item);

        if (isPreset && _library is not null)
        {
            BannerStateBadge.Visibility = Visibility.Visible;
            if (item.HasUpdate)
            {
                ApplyPillColors(BannerStateBadge, BannerStateText, "update", "有更新");
            }
            else if (item.IsInstalled)
            {
                ApplyPillColors(BannerStateBadge, BannerStateText, "installed", "已安装");
            }
            else
            {
                ApplyPillColors(BannerStateBadge, BannerStateText, "idle", "未安装");
            }

            BannerInstalledWrap.Visibility = Visibility.Visible;
            BannerInstalledVer.Text = item.IsInstalled && !string.IsNullOrWhiteSpace(item.InstalledVersion) ? item.InstalledVersion : "未提供";

            var busy = _library.IsTaskBusy;
            BannerProgressPanel.Visibility = Visibility.Visible;
            BannerPhaseText.Text = _library.CurrentPhase;
            BannerProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            BannerProgress.IsIndeterminate = _library.IsIndeterminate;
            if (!BannerProgress.IsIndeterminate) BannerProgress.Value = _library.CurrentProgress;
            BannerErrorText.Text = _library.CurrentError;
            BannerErrorText.Visibility = string.IsNullOrWhiteSpace(_library.CurrentError) ? Visibility.Collapsed : Visibility.Visible;

            BtnBannerPrimary.Visibility = Visibility.Visible;
            BtnBannerPrimary.IsEnabled = !busy;
            BtnBannerPrimary.Content = item.HasUpdate ? "更新整合包" : item.IsInstalled ? "启动整合包" : "下载整合包";
            BtnBannerCancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            BtnBannerVersions.Visibility = Visibility.Visible;
            BtnBannerMore.Visibility = Visibility.Visible;
            BannerHintText.Text = item.IsInstalled ? "已安装 · 可直接启动或从「更多」打开版本设置。" : "下载、导入与游戏管理由本地启动器完成。";
        }
        else
        {
            BannerStateBadge.Visibility = Visibility.Visible;
            BannerStateBadge.SetResourceReference(Border.BackgroundProperty, "Browse.PillBg");
            BannerStateBadge.SetResourceReference(Border.BorderBrushProperty, "Browse.Line");
            BannerStateText.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
            BannerStateText.Text = item.SourceLabel;

            BannerInstalledWrap.Visibility = Visibility.Collapsed;
            BannerProgressPanel.Visibility = Visibility.Visible;
            BannerPhaseText.Text = $"{item.SourceLabel} · 查看资源资料与可用下载来源";
            BannerProgress.Visibility = Visibility.Collapsed;
            BannerErrorText.Visibility = Visibility.Collapsed;

            BtnBannerPrimary.Visibility = Visibility.Visible;
            BtnBannerPrimary.IsEnabled = true;
            BtnBannerPrimary.Content = "查看详情";
            BtnBannerCancel.Visibility = Visibility.Collapsed;
            BtnBannerVersions.Visibility = Visibility.Collapsed;
            BtnBannerMore.Visibility = Visibility.Collapsed;
            BannerHintText.Text = "版本以跨度简写，不代表区间内所有版本均兼容；完整版本与下载方式请查看详情。";
        }
    }

    private void UpdateHeroModeVisuals(bool? isPresetOverride = null)
    {
        var isPreset = isPresetOverride ?? (_discoveryPool.Count > 0 && _discoveryPool[_discoveryIndex % _discoveryPool.Count].Source == "mcl");
        if (_lastHeroIsPreset == isPreset) return;
        _lastHeroIsPreset = isPreset;

        HeroScrim.SetResourceReference(Border.BackgroundProperty, isPreset ? "Browse.HeroScrim" : "Browse.HeroRemoteScrim");
        BtnBannerPrimary.Style = (Style)FindResource(isPreset ? "Browse.HeroPrimaryBtn" : "Browse.HeroRemotePrimaryBtn");
        BannerImage.BeginAnimation(UIElement.OpacityProperty, null);
        if (isPreset)
        {
            BannerImage.Stretch = Stretch.UniformToFill;
            BannerImage.HorizontalAlignment = HorizontalAlignment.Center;
            BannerImage.VerticalAlignment = VerticalAlignment.Center;
            BannerImage.MaxWidth = double.PositiveInfinity;
            BannerImage.MaxHeight = double.PositiveInfinity;
            BannerImage.Margin = new Thickness(0);
            BannerImage.Opacity = 1.0;
            BannerImage.OpacityMask = null;
        }
        else
        {
            BannerImage.Stretch = Stretch.Uniform;
            BannerImage.HorizontalAlignment = HorizontalAlignment.Right;
            BannerImage.VerticalAlignment = VerticalAlignment.Center;
            BannerImage.MaxWidth = double.PositiveInfinity;
            BannerImage.MaxHeight = double.PositiveInfinity;
            BannerImage.Margin = new Thickness(0, 24, 28, 24);
            BannerImage.Opacity = 0.52;
            BannerImage.OpacityMask = null;
        }
    }

    private void UpdateBannerSecondMeta(BrowseItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Version))
        {
            BannerPackVerLabel.Text = $"{ResourceTypeLabel(item.ResourceType)}版本";
            BannerPackVer.Text = item.Version;
        }
        else if (!string.IsNullOrEmpty(item.StatText))
        {
            BannerPackVerLabel.Text = item.Source == "mcmod" ? "百科浏览" : "平台下载";
            BannerPackVer.Text = item.StatText;
        }
        else
        {
            BannerPackVerLabel.Text = $"{ResourceTypeLabel(item.ResourceType)}版本";
            BannerPackVer.Text = "未提供";
        }
    }

    private void AnimateHeroTransition()
    {
        var ver = ++_heroAnimVersion;
        if (BannerCopy.RenderTransform is not TranslateTransform copyTx)
        {
            copyTx = new TranslateTransform();
            BannerCopy.RenderTransform = copyTx;
        }
        var fadeAnim = new DoubleAnimation(0.52, 1.0, TimeSpan.FromMilliseconds(155))
        {
            EasingFunction = BrowseEaseOut
        };
        var slideAnim = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(175))
        {
            EasingFunction = BrowseEaseOut
        };
        slideAnim.Completed += (_, _) =>
        {
            if (ver != _heroAnimVersion) return;
            BannerCopy.BeginAnimation(UIElement.OpacityProperty, null);
            BannerCopy.Opacity = 1.0;
            copyTx.BeginAnimation(TranslateTransform.XProperty, null);
            BannerCopy.RenderTransform = Transform.Identity;
        };
        BannerCopy.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        copyTx.BeginAnimation(TranslateTransform.XProperty, slideAnim);
    }

    private void RenderRecommendList()
    {
        _recRows.Clear();
        _recRefsById.Clear();
        RecommendList.Children.Clear();
        RecSubtitleText.Text = "来自当前所选来源";
        if (_discoveryPool.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = _sourceStates.Values.Any(s => s.Loading) ? "正在加载推荐条目…" : "暂无发现条目",
                FontSize = 12,
                Margin = new Thickness(4, 10, 4, 0)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Faint");
            RecommendList.Children.Add(empty);
            return;
        }

        for (var i = 0; i < _discoveryPool.Count; i++)
        {
            var idx = i;
            var item = _discoveryPool[i];
            var selected = i == _discoveryIndex;

            var row = new Border
            {
                Style = (Style)FindResource("Browse.RecItem")
            };
            var outerGrid = new Grid();

            var bottomEdge = new Border
            {
                Height = 2,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(6, 0, 6, -2),
                CornerRadius = new CornerRadius(1),
                IsHitTestVisible = false,
                Opacity = selected ? 1 : 0
            };
            bottomEdge.SetResourceReference(Border.BackgroundProperty, "Browse.RecSelectedBottomEdge");
            outerGrid.Children.Add(bottomEdge);

            var hoverPlate = new Border
            {
                Margin = new Thickness(-1),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Opacity = 0
            };
            hoverPlate.SetResourceReference(Border.BackgroundProperty, "Browse.RecHoverBg");
            hoverPlate.SetResourceReference(Border.BorderBrushProperty, "Browse.RecHoverBorder");
            outerGrid.Children.Add(hoverPlate);

            var selectedPlate = new Border
            {
                Margin = new Thickness(-1),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Opacity = selected ? 1 : 0
            };
            selectedPlate.SetResourceReference(Border.BackgroundProperty, "Browse.RecSelectedBg");
            selectedPlate.SetResourceReference(Border.BorderBrushProperty, "Browse.RecSelectedBorder");
            outerGrid.Children.Add(selectedPlate);

            // 左侧叠加指示条不占独立列，保持所有行缩略图左缘严格垂直对齐
            var markerScale = new ScaleTransform(1, selected ? 1.0 : 0.55);
            var marker = new Border
            {
                Width = 3,
                Height = 24,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = markerScale,
                Opacity = selected ? 1 : 0
            };
            marker.SetResourceReference(Border.BackgroundProperty, "Browse.RecSelectedMarker");
            outerGrid.Children.Add(marker);

            var contentGrid = new Grid { Margin = new Thickness(13, 8, 10, 8) };
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var artBox = MakeArtBox(44, 6, out var img, out var stripeRect, showStripeOnEmpty: true);
            artBox.SetResourceReference(Border.BorderBrushProperty, selected ? "Browse.RecSelectedThumbBorder" : "Browse.ThumbBorder");
            img.Stretch = Stretch.UniformToFill;
            img.Margin = new Thickness(0);
            artBox.Margin = new Thickness(0, 0, 10, 0);
            contentGrid.Children.Add(artBox);
            if (!string.IsNullOrWhiteSpace(item.IconUrl))
            {
                var stripe = stripeRect;
                BrowseImageLoader.Load(img, item.IconUrl, 96, ok =>
                {
                    if (stripe is not null)
                        stripe.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
                });
            }

            var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var title = new TextBlock
            {
                Text = item.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Browse.RecSelectedTitle" : "Browse.Ink");
            var sub = new TextBlock
            {
                Text = item.MetaLine,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Browse.RecSelectedSub" : "Browse.Faint");
            copy.Children.Add(title);
            copy.Children.Add(sub);
            Grid.SetColumn(copy, 1);
            contentGrid.Children.Add(copy);

            outerGrid.Children.Add(contentGrid);
            row.Child = outerGrid;
            row.MouseEnter += (_, _) =>
            {
                if (_mainScroller.IsScrollingFast || _recScroller.IsScrollingFast) return;
                if (_discoveryIndex != idx)
                {
                    _discoveryIndex = idx;
                    UpdateRecommendSelectionVisuals(animated: true);
                    RenderHeroStage(animated: true);
                    return;
                }
                AnimateOpacity(hoverPlate, 0, 120);
            };
            row.MouseLeave += (_, _) => AnimateOpacity(hoverPlate, 0, 140);
            row.MouseLeftButtonUp += (_, _) => OpenDetail(item);
            RecommendList.Children.Add(row);

            var refs = new RecVisualRefs(row, hoverPlate, selectedPlate, bottomEdge, marker, markerScale, artBox, title, sub, img, stripeRect);
            _recRows.Add(refs);
            _recRefsById[item.Id] = refs;
        }
    }

    private void UpdateRecommendSelectionVisuals(bool animated = true)
    {
        for (var i = 0; i < _recRows.Count; i++)
        {
            var r = _recRows[i];
            var selected = i == _discoveryIndex;
            if (animated)
            {
                AnimateOpacity(r.SelectedPlate, selected ? 1 : 0, 140);
                AnimateOpacity(r.BottomEdge, selected ? 1 : 0, 140);
                if (selected) AnimateOpacity(r.HoverPlate, 0, 120);
                AnimateOpacity(r.Marker, selected ? 1 : 0, 150);
                AnimateScaleY(r.MarkerScale, selected ? 1.0 : 0.55, 180);
            }
            else
            {
                r.SelectedPlate.BeginAnimation(UIElement.OpacityProperty, null);
                r.SelectedPlate.Opacity = selected ? 1 : 0;
                r.BottomEdge.BeginAnimation(UIElement.OpacityProperty, null);
                r.BottomEdge.Opacity = selected ? 1 : 0;
                r.HoverPlate.BeginAnimation(UIElement.OpacityProperty, null);
                r.HoverPlate.Opacity = 0;
                r.Marker.BeginAnimation(UIElement.OpacityProperty, null);
                r.Marker.Opacity = selected ? 1 : 0;
                r.MarkerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                r.MarkerScale.ScaleY = selected ? 1.0 : 0.55;
            }
            r.ArtBox.SetResourceReference(Border.BorderBrushProperty, selected ? "Browse.RecSelectedThumbBorder" : "Browse.ThumbBorder");
            r.TitleText.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Browse.RecSelectedTitle" : "Browse.Ink");
            r.SubText.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Browse.RecSelectedSub" : "Browse.Faint");
        }
    }

    private static void ApplyPillColors(Border badge, TextBlock text, string kind, string label)
    {
        text.Text = label;
        switch (kind)
        {
            case "update":
                badge.SetResourceReference(Border.BackgroundProperty, "Browse.PillUpdateBg");
                badge.SetResourceReference(Border.BorderBrushProperty, "Browse.PillUpdateBorder");
                text.SetResourceReference(TextBlock.ForegroundProperty, "Browse.PillUpdateFg");
                break;
            case "installed":
                badge.SetResourceReference(Border.BackgroundProperty, "Browse.PillInstalledBg");
                badge.SetResourceReference(Border.BorderBrushProperty, "Browse.PillInstalledBorder");
                text.SetResourceReference(TextBlock.ForegroundProperty, "Browse.PillInstalledFg");
                break;
            default:
                badge.SetResourceReference(Border.BackgroundProperty, "Browse.PillBg");
                badge.SetResourceReference(Border.BorderBrushProperty, "Browse.LineStrong");
                text.SetResourceReference(TextBlock.ForegroundProperty, "Browse.Muted");
                break;
        }
    }

    private void Stage_MouseEnter(object sender, MouseEventArgs e) => _stageHovered = true;
    private void Stage_MouseLeave(object sender, MouseEventArgs e) => _stageHovered = false;

    private void BtnBannerPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_discoveryPool.Count < 2) return;
        _discoveryIndex = (_discoveryIndex - 1 + _discoveryPool.Count) % _discoveryPool.Count;
        UpdateRecommendSelectionVisuals();
        RenderHeroStage(animated: true);
    }

    private void BtnBannerNext_Click(object sender, RoutedEventArgs e)
    {
        if (_discoveryPool.Count < 2) return;
        _discoveryIndex = (_discoveryIndex + 1) % _discoveryPool.Count;
        UpdateRecommendSelectionVisuals();
        RenderHeroStage(animated: true);
    }

    private async void BtnBannerPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_discoveryPool.Count == 0 || _library is null || _form is null) return;
        var item = _discoveryPool[_discoveryIndex % _discoveryPool.Count];
        if (item.Source == "mcl" && item.PackDef is not null)
        {
            await _library.SelectPackOrInstanceAsync(item.Id, _form);
            await _library.RunPrimaryAsync(_form);
            RefreshFromHost();
        }
        else
        {
            OpenDetail(item);
        }
    }

    private async void BtnBannerCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _form is null) return;
        await _library.RunCancelAsync(_form);
        RefreshFromHost();
    }

    private void BtnBannerVersions_Click(object sender, RoutedEventArgs e)
    {
        if (_discoveryPool.Count == 0) return;
        var item = _discoveryPool[_discoveryIndex % _discoveryPool.Count];
        OpenDetail(item);
    }

    private void BtnBannerMore_Click(object sender, RoutedEventArgs e)
    {
        if (_discoveryPool.Count == 0 || _library is null || _form is null) return;
        var item = _discoveryPool[_discoveryIndex % _discoveryPool.Count];
        if (item.Source != "mcl" || item.PackDef is null) return;

        _bannerMoreMenu.Items.Clear();
        AddMenuItem("检查更新", !_library.IsTaskBusy, async () =>
        {
            await _library.SelectPackOrInstanceAsync(item.Id, _form);
            await _library.RunCheckUpdatesAsync(_form);
            RefreshFromHost();
        });
        AddMenuItem("通过夸克下载", !_library.IsTaskBusy && !string.IsNullOrEmpty(item.PackDef.ShareUrl), async () =>
        {
            await _library.SelectPackOrInstanceAsync(item.Id, _form);
            var shareUrl = item.PackDef.ShareUrl;
            var shareId = ExtractQuarkShareId(shareUrl);
            if (!string.IsNullOrEmpty(shareId))
                await OpenQuarkDirectoryAsync(shareUrl, shareId, null, "", item.PackDef.Id, item.PackDef.Name);
            else
                ModBase.OpenWebsite(shareUrl);
        });
        AddMenuItem("导入整合包", true, () => ModModpack.ModpackInstall());
        AddMenuSeparator();
        AddMenuItem("启动已安装的整合包", item.IsInstalled && !_library.IsTaskBusy, async () =>
        {
            await _library.SelectPackOrInstanceAsync(item.Id, _form);
            await _library.RunPrimaryAsync(_form);
            RefreshFromHost();
        });
        AddMenuItem("版本设置", item.IsInstalled, () =>
        {
            if (_library.TryGetInstalled(item.Id, out var inst, out _))
            {
                LauncherLibrary.SelectInstance(inst);
                _ = _form.NavigateHybridAsync("versionSettings");
            }
        });
        AddMenuSeparator();
        AddMenuItem("下载任务", true, () => _ = _form.NavigateHybridAsync("tasks"));
        AddMenuItem("返回我的游戏", true, () => _form.PageChange(FormMain.PageType.Launch));
        AddMenuItem("打开账号", true, () => _form.ShowHybridAccount());

        _bannerMoreMenu.PlacementTarget = BtnBannerMore;
        _bannerMoreMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        _bannerMoreMenu.IsOpen = true;
    }

    private void AddMenuItem(string header, bool enabled, Action onClick)
    {
        var mi = new MenuItem
        {
            Header = header,
            IsEnabled = enabled,
            Style = (Style)FindResource("Browse.MenuItem")
        };
        mi.Click += (_, _) => onClick();
        _bannerMoreMenu.Items.Add(mi);
    }

    private void AddMenuSeparator() =>
        _bannerMoreMenu.Items.Add(new Separator { Style = (Style)FindResource("Browse.MenuSeparator") });
}
