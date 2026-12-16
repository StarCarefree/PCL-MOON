using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCL.Core.UI;

namespace PCL;

public partial class PageInstanceOverall
{
    private const string AdImageFilter = "图片文件(*.png;*.jpg;*.jpeg;*.webp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.gif";

    private CustomAdConfig _customAdConfig = new();
    private int _customAdIndex = -1;
    private string _customAdInstancePath = "";
    private bool _customAdUpdating;

    private void InitCustomAdEvents()
    {
        CheckAdEnabled.Change += (_, user) =>
        {
            if (user && !_customAdUpdating) _customAdConfig.Enabled = CheckAdEnabled.Checked == true;
        };
        CheckAdRotate.Change += (_, user) =>
        {
            if (!user || _customAdUpdating) return;
            _customAdConfig.Rotate = CheckAdRotate.Checked == true;
            UpdateCustomAdRotateControls();
        };
        CheckAdIncludeDefault.Change += (_, user) =>
        {
            if (user && !_customAdUpdating) _customAdConfig.IncludeDefault = CheckAdIncludeDefault.Checked == true;
        };
        ComboAdInterval.SelectionChanged += (_, _) =>
        {
            if (_customAdUpdating) return;
            if (ComboAdInterval.SelectedItem is MyComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out var seconds))
                _customAdConfig.IntervalSeconds = seconds;
        };
        ComboAdItem.SelectionChanged += (_, _) =>
        {
            if (_customAdUpdating) return;
            CommitCurrentAdFields();
            _customAdIndex = ComboAdItem.SelectedIndex;
            BindCurrentAdItemFields();
        };
        ComboAdMode.SelectionChanged += (_, _) =>
        {
            if (_customAdUpdating) return;
            if (CurrentAdItem() is { } current && ComboAdMode.SelectedItem is MyComboBoxItem item)
            {
                current.Mode = item.Tag?.ToString() == "image" ? "image" : "card";
                UpdateCustomAdModePanels();
                RefreshAdItemDropdown(keepIndex: true);
            }
        };
        ComboAdFit.SelectionChanged += (_, _) =>
        {
            if (_customAdUpdating) return;
            if (CurrentAdItem() is { } current && ComboAdFit.SelectedItem is MyComboBoxItem item)
                current.Fit = item.Tag?.ToString() == "contain" ? "contain" : "cover";
        };

        BtnAdAddCard.Click += (_, _) => AddCustomAdItem("card");
        BtnAdAddImage.Click += (_, _) => AddCustomAdItem("image");
        BtnAdMoveUp.Click += (_, _) => MoveCustomAdItem(-1);
        BtnAdMoveDown.Click += (_, _) => MoveCustomAdItem(1);
        BtnAdDeleteItem.Click += (_, _) => DeleteCurrentAdItem();

        BtnAdPickIcon.Click += (_, _) => PickCustomAdAsset((item, path) => item.Icon = path);
        BtnAdClearIcon.Click += (_, _) => ClearCustomAdAsset(item => item.Icon = "");
        BtnAdPickImage.Click += (_, _) => PickCustomAdAsset((item, path) => item.Image = path);
        BtnAdClearImage.Click += (_, _) => ClearCustomAdAsset(item => item.Image = "");
        BtnAdPickImageLight.Click += (_, _) => PickCustomAdAsset((item, path) => item.ImageLight = path);
        BtnAdClearImageLight.Click += (_, _) => ClearCustomAdAsset(item => item.ImageLight = "");

        BtnAdSave.Click += (_, _) => SaveCustomAd();
        BtnAdOpenFolder.Click += (_, _) => OpenCustomAdFolder();
        BtnAdResetAll.Click += (_, _) => ResetCustomAd();
    }

    private void ReloadCustomAd()
    {
        var instance = PageInstanceLeft.McInstance;
        _customAdInstancePath = instance.PathInstance;
        _customAdConfig = CustomAdCatalog.LoadConfig(_customAdInstancePath);
        _customAdIndex = _customAdConfig.Items.Count > 0 ? 0 : -1;

        _customAdUpdating = true;
        ModAnimation.AniControlEnabled += 1;
        try
        {
            CheckAdEnabled.Checked = _customAdConfig.Enabled;
            CheckAdRotate.Checked = _customAdConfig.Rotate;
            CheckAdIncludeDefault.Checked = _customAdConfig.IncludeDefault;
            SelectComboTag(ComboAdInterval, _customAdConfig.IntervalSeconds.ToString(), fallbackIndex: 1);
            UpdateCustomAdRotateControls();
            RefreshAdItemDropdown(keepIndex: true);
            BindCurrentAdItemFields();
        }
        finally
        {
            ModAnimation.AniControlEnabled -= 1;
            _customAdUpdating = false;
        }
    }

    private CustomAdItem? CurrentAdItem() =>
        _customAdIndex >= 0 && _customAdIndex < _customAdConfig.Items.Count
            ? _customAdConfig.Items[_customAdIndex]
            : null;

    private void UpdateCustomAdRotateControls()
    {
        var rotate = CheckAdRotate.Checked == true;
        CheckAdIncludeDefault.IsEnabled = rotate;
        ComboAdInterval.IsEnabled = rotate;
    }

    private void RefreshAdItemDropdown(bool keepIndex)
    {
        var prev = _customAdUpdating;
        _customAdUpdating = true;
        try
        {
            ComboAdItem.Items.Clear();
            for (var i = 0; i < _customAdConfig.Items.Count; i++)
            {
                var item = _customAdConfig.Items[i];
                var kind = string.Equals(item.Mode, "image", StringComparison.OrdinalIgnoreCase) ? "横幅图" : "卡片";
                var label = item.Mode == "image"
                    ? (!string.IsNullOrWhiteSpace(item.Alt) ? item.Alt : Path.GetFileName(item.Image))
                    : (!string.IsNullOrWhiteSpace(item.Brand) ? item.Brand : item.Title);
                if (string.IsNullOrWhiteSpace(label)) label = "未命名条目";
                ComboAdItem.Items.Add(new MyComboBoxItem { Content = $"{i + 1}. [{kind}] {label}", Tag = i });
            }

            if (_customAdConfig.Items.Count == 0)
            {
                _customAdIndex = -1;
            }
            else if (!keepIndex || _customAdIndex < 0 || _customAdIndex >= _customAdConfig.Items.Count)
            {
                _customAdIndex = 0;
            }

            if (_customAdIndex >= 0)
                ComboAdItem.SelectedIndex = _customAdIndex;

            var hasItems = _customAdConfig.Items.Count > 0;
            ComboAdItem.IsEnabled = hasItems;
            BtnAdMoveUp.IsEnabled = hasItems && _customAdIndex > 0;
            BtnAdMoveDown.IsEnabled = hasItems && _customAdIndex >= 0 && _customAdIndex < _customAdConfig.Items.Count - 1;
            BtnAdDeleteItem.IsEnabled = hasItems;
        }
        finally
        {
            _customAdUpdating = prev;
        }
    }

    private void BindCurrentAdItemFields()
    {
        var prev = _customAdUpdating;
        _customAdUpdating = true;
        ModAnimation.AniControlEnabled += 1;
        try
        {
            var item = CurrentAdItem();
            var hasItem = item is not null;
            LabAdEmptyHint.Visibility = hasItem ? Visibility.Collapsed : Visibility.Visible;
            PanAdItemEditor.Visibility = hasItem ? Visibility.Visible : Visibility.Collapsed;

            if (item is not null)
            {
                SelectComboTag(ComboAdMode, item.Mode == "image" ? "image" : "card", fallbackIndex: 0);
                TextAdUrl.Text = item.Url;
                TextAdTooltip.Text = item.Tooltip;

                TextAdBrand.Text = item.Brand;
                TextAdBrandSub.Text = item.BrandSub;
                TextAdEyebrow.Text = item.Eyebrow;
                TextAdTitle.Text = item.Title;
                TextAdPoints.Text = item.Points;
                TextAdOfferMain.Text = item.OfferMain;
                TextAdOfferSub.Text = item.OfferSub;
                LabAdIconFile.Text = string.IsNullOrWhiteSpace(item.Icon) ? "未选择图标" : item.Icon;

                LabAdImageFile.Text = string.IsNullOrWhiteSpace(item.Image) ? "未选择横幅图片" : item.Image;
                LabAdImageLightFile.Text = string.IsNullOrWhiteSpace(item.ImageLight) ? "未设置（默认与深色共用）" : item.ImageLight;
                SelectComboTag(ComboAdFit, item.Fit == "contain" ? "contain" : "cover", fallbackIndex: 0);
                TextAdAlt.Text = item.Alt;
                UpdateCustomAdModePanels();
            }

            BtnAdMoveUp.IsEnabled = hasItem && _customAdIndex > 0;
            BtnAdMoveDown.IsEnabled = hasItem && _customAdIndex < _customAdConfig.Items.Count - 1;
            BtnAdDeleteItem.IsEnabled = hasItem;
        }
        finally
        {
            ModAnimation.AniControlEnabled -= 1;
            _customAdUpdating = prev;
            PanCustomAd.TriggerForceResize();
        }
    }

    private void UpdateCustomAdModePanels()
    {
        var item = CurrentAdItem();
        var isImage = item is not null && string.Equals(item.Mode, "image", StringComparison.OrdinalIgnoreCase);
        PanAdCardFields.Visibility = isImage ? Visibility.Collapsed : Visibility.Visible;
        PanAdImageFields.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;
        PanCustomAd.TriggerForceResize();
    }

    private void CommitCurrentAdFields()
    {
        var item = CurrentAdItem();
        if (item is null) return;

        item.Mode = (ComboAdMode.SelectedItem as MyComboBoxItem)?.Tag?.ToString() == "image" ? "image" : "card";
        item.Url = TextAdUrl.Text ?? "";
        item.Tooltip = TextAdTooltip.Text ?? "";
        item.Brand = TextAdBrand.Text ?? "";
        item.BrandSub = TextAdBrandSub.Text ?? "";
        item.Eyebrow = TextAdEyebrow.Text ?? "";
        item.Title = TextAdTitle.Text ?? "";
        item.Points = TextAdPoints.Text ?? "";
        item.OfferMain = TextAdOfferMain.Text ?? "";
        item.OfferSub = TextAdOfferSub.Text ?? "";
        item.Fit = (ComboAdFit.SelectedItem as MyComboBoxItem)?.Tag?.ToString() == "contain" ? "contain" : "cover";
        item.Alt = TextAdAlt.Text ?? "";
    }

    private void AddCustomAdItem(string mode)
    {
        CommitCurrentAdFields();
        if (_customAdConfig.Items.Count >= CustomAdCatalog.MaxItems)
        {
            HintService.Hint($"最多支持添加 {CustomAdCatalog.MaxItems} 条自定义广告。", HintType.Error);
            return;
        }

        _customAdConfig.Items.Add(new CustomAdItem
        {
            Id = $"ad-{Guid.NewGuid().ToString("N")[..6]}",
            Mode = mode == "image" ? "image" : "card"
        });
        _customAdIndex = _customAdConfig.Items.Count - 1;
        RefreshAdItemDropdown(keepIndex: true);
        BindCurrentAdItemFields();
    }

    private void MoveCustomAdItem(int delta)
    {
        CommitCurrentAdFields();
        var next = _customAdIndex + delta;
        if (_customAdIndex < 0 || next < 0 || next >= _customAdConfig.Items.Count)
            return;

        (_customAdConfig.Items[_customAdIndex], _customAdConfig.Items[next]) =
            (_customAdConfig.Items[next], _customAdConfig.Items[_customAdIndex]);
        _customAdIndex = next;
        RefreshAdItemDropdown(keepIndex: true);
        BindCurrentAdItemFields();
    }

    private void DeleteCurrentAdItem()
    {
        if (_customAdIndex < 0 || _customAdIndex >= _customAdConfig.Items.Count)
            return;

        _customAdConfig.Items.RemoveAt(_customAdIndex);
        if (_customAdIndex >= _customAdConfig.Items.Count)
            _customAdIndex = _customAdConfig.Items.Count - 1;

        RefreshAdItemDropdown(keepIndex: true);
        BindCurrentAdItemFields();
    }

    private void PickCustomAdAsset(Action<CustomAdItem, string> assign)
    {
        if (CurrentAdItem() is not { } item)
            return;

        var selectedFile = SystemDialogs.SelectFile(AdImageFilter, "选择广告图片");
        if (string.IsNullOrWhiteSpace(selectedFile))
            return;

        try
        {
            var relPath = CustomAdCatalog.ImportAsset(_customAdInstancePath, selectedFile);
            assign(item, relPath);
            BindCurrentAdItemFields();
            RefreshAdItemDropdown(keepIndex: true);
        }
        catch (Exception ex)
        {
            HintService.Hint(ex.Message, HintType.Error);
        }
    }

    private void ClearCustomAdAsset(Action<CustomAdItem> clear)
    {
        if (CurrentAdItem() is not { } item)
            return;
        clear(item);
        BindCurrentAdItemFields();
        RefreshAdItemDropdown(keepIndex: true);
    }

    private void SaveCustomAd()
    {
        CommitCurrentAdFields();

        for (var i = 0; i < _customAdConfig.Items.Count; i++)
        {
            var item = _customAdConfig.Items[i];
            if (!string.IsNullOrWhiteSpace(item.Url) && CustomAdCatalog.NormalizeHttpUrl(item.Url).Length == 0)
            {
                HintService.Hint($"第 {i + 1} 条广告的跳转链接需以 http:// 或 https:// 开头。", HintType.Error);
                return;
            }
            if (item.Mode == "image")
            {
                if (string.IsNullOrWhiteSpace(item.Image) && string.IsNullOrWhiteSpace(item.ImageLight))
                {
                    HintService.Hint($"第 {i + 1} 条横幅图广告尚未选择图片。", HintType.Error);
                    return;
                }
            }
            else if (string.IsNullOrWhiteSpace(item.Brand) && string.IsNullOrWhiteSpace(item.Title))
            {
                HintService.Hint($"第 {i + 1} 条卡片广告请至少填写品牌名称或主标题。", HintType.Error);
                return;
            }
        }

        if (_customAdConfig.Enabled && _customAdConfig.Items.Count == 0)
        {
            HintService.Hint("请至少添加 1 条广告条目后再保存，或先取消勾选“启用自定义广告”。", HintType.Error);
            return;
        }

        try
        {
            CustomAdCatalog.SaveConfig(_customAdInstancePath, _customAdConfig);
            RefreshAdItemDropdown(keepIndex: true);
            ModMain.frmMain?.WebUi.RefreshNow();
            HintService.Hint("自定义广告配置已保存到当前版本目录。", HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "保存自定义广告失败", ModBase.LogLevel.Msgbox, userSummary: "保存自定义广告失败");
        }
    }

    private void OpenCustomAdFolder()
    {
        try
        {
            var dir = CustomAdCatalog.GetAdDirectory(_customAdInstancePath);
            Directory.CreateDirectory(dir);
            ModBase.OpenExplorer(dir);
        }
        catch (Exception ex)
        {
            HintService.Hint("无法打开广告目录：" + ex.Message, HintType.Error);
        }
    }

    private void ResetCustomAd()
    {
        if (ModMain.MyMsgBox("确定要清空当前版本的自定义广告配置与图片素材吗？此操作将删除该版本 PCL\\Ad\\ 目录。", "清空自定义广告", "确定", "取消") != 1)
            return;

        try
        {
            CustomAdCatalog.DeleteAdDirectory(_customAdInstancePath);
            ReloadCustomAd();
            ModMain.frmMain?.WebUi.RefreshNow();
            HintService.Hint("已清空当前版本的自定义广告。", HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "清空自定义广告失败", ModBase.LogLevel.Msgbox, userSummary: "清空自定义广告失败");
        }
    }

    private static void SelectComboTag(MyComboBox combo, string tag, int fallbackIndex)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is MyComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (fallbackIndex >= 0 && fallbackIndex < combo.Items.Count)
            combo.SelectedIndex = fallbackIndex;
    }
}
