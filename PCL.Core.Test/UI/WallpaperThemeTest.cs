using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Localization;
using PCL.Core.UI.Theme;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class WallpaperThemeTest
{
    private static string RepositoryRoot([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));

    private static byte[] SolidBgra(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var data = new byte[width * height * 4];
        for (var i = 0; i < data.Length; i += 4)
        {
            data[i] = b;
            data[i + 1] = g;
            data[i + 2] = r;
            data[i + 3] = a;
        }
        return data;
    }

    [TestMethod]
    public void AnalyzerHandlesDarkLightGrayTransparentAndInvalidInputs()
    {
        var invalid = WallpaperThemeAnalyzer.AnalyzeBgra32([], 0, 0);
        Assert.IsTrue(invalid.PreferDarkMode);
        Assert.IsFalse(invalid.HasAccentHue);

        var shortBuf = WallpaperThemeAnalyzer.AnalyzeBgra32(new byte[4], 4, 4);
        Assert.IsFalse(shortBuf.HasAccentHue);

        var transparent = WallpaperThemeAnalyzer.AnalyzeBgra32(SolidBgra(8, 8, 255, 0, 0, 0), 8, 8);
        Assert.IsFalse(transparent.HasAccentHue);

        var darkBlue = WallpaperThemeAnalyzer.AnalyzeBgra32(SolidBgra(16, 16, 20, 50, 120), 16, 16);
        Assert.IsTrue(darkBlue.PreferDarkMode);
        Assert.IsTrue(darkBlue.HasAccentHue);
        Assert.IsTrue(darkBlue.AccentChroma is >= 0.08 and <= 0.16);

        var lightWarm = WallpaperThemeAnalyzer.AnalyzeBgra32(SolidBgra(16, 16, 245, 220, 180), 16, 16);
        Assert.IsFalse(lightWarm.PreferDarkMode);
        Assert.IsTrue(lightWarm.HasAccentHue);

        var neutralGray = WallpaperThemeAnalyzer.AnalyzeBgra32(SolidBgra(16, 16, 128, 128, 128), 16, 16);
        Assert.IsTrue(neutralGray.PreferDarkMode);
        Assert.IsFalse(neutralGray.HasAccentHue);
    }

    [TestMethod]
    public void UnifiedDesktopPaletteAppliesTranslucentOverlayAndRestoresDefaults()
    {
        var appResources = new ResourceDictionary();
        var registered = new ResourceDictionary();
        try
        {
            UnifiedDesktopPalette.RegisterHybridDictionary(registered);

            // 深色壁纸透底 + 动态蓝色相
            UnifiedDesktopPalette.SetWallpaperPalette(new WallpaperPaletteConfig(true, true, 250, 0.13));
            UnifiedDesktopPalette.ApplyAll(appResources, isDark: true);

            Assert.HasCount(1, appResources.MergedDictionaries);
            Assert.HasCount(1, registered.MergedDictionaries);
            Assert.AreEqual(255, GetBrushColor(appResources, "ColorBrushBackground").A);
            Assert.AreEqual(255, GetBrushColor(registered, "Hybrid.Background").A);
            Assert.IsLessThan(255, GetBrushColor(appResources, "ColorBrushTransparentBackground").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Hybrid.PageCanvas").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Browse.Canvas").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Hybrid.Sidebar").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Hybrid.Titlebar").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Hybrid.Surface").A);

            var darkBtn = GetBrushColor(registered, "Hybrid.Button");
            var darkInk = GetBrushColor(registered, "Hybrid.ButtonInk");
            Assert.IsGreaterThanOrEqualTo(4.5, WallpaperThemeAnalyzer.GetContrastRatio(darkBtn, darkInk));

            // 浅色壁纸透底 + 动态青色相
            UnifiedDesktopPalette.SetWallpaperPalette(new WallpaperPaletteConfig(true, true, 165, 0.12));
            UnifiedDesktopPalette.ApplyAll(appResources, isDark: false);

            Assert.HasCount(1, appResources.MergedDictionaries);
            Assert.HasCount(1, registered.MergedDictionaries);
            Assert.AreEqual(255, GetBrushColor(appResources, "ColorBrushBackground").A);
            Assert.AreEqual(255, GetBrushColor(registered, "Hybrid.Background").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Hybrid.PageCanvas").A);
            Assert.IsLessThan(255, GetBrushColor(registered, "Hybrid.Sidebar").A);

            var lightBtn = GetBrushColor(registered, "Hybrid.Button");
            var lightInk = GetBrushColor(registered, "Hybrid.ButtonInk");
            Assert.IsGreaterThanOrEqualTo(4.5, WallpaperThemeAnalyzer.GetContrastRatio(lightBtn, lightInk));

            var lightAccent = GetBrushColor(registered, "Hybrid.Accent");
            var lightSurface = Color.FromRgb(253, 253, 253);
            Assert.IsGreaterThanOrEqualTo(4.5, WallpaperThemeAnalyzer.GetContrastRatio(lightAccent, lightSurface));

            // 恢复默认后精确回到不透明原色
            UnifiedDesktopPalette.SetWallpaperPalette(WallpaperPaletteConfig.None);
            UnifiedDesktopPalette.ApplyAll(appResources, isDark: true);
            Assert.HasCount(1, appResources.MergedDictionaries);
            Assert.HasCount(1, registered.MergedDictionaries);
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#111315"), GetBrushColor(appResources, "ColorBrushBackground"));
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#1B1D21"), GetBrushColor(appResources, "ColorBrushTransparentBackground"));
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#111315"), GetBrushColor(registered, "Hybrid.PageCanvas"));
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#0A0B0D"), GetBrushColor(registered, "Hybrid.Sidebar"));
            Assert.AreEqual((Color)ColorConverter.ConvertFromString("#FFB942"), GetBrushColor(registered, "Hybrid.Accent"));
        }
        finally
        {
            UnifiedDesktopPalette.SetWallpaperPalette(WallpaperPaletteConfig.None);
            UnifiedDesktopPalette.ApplyAll(new ResourceDictionary(), isDark: true);
        }
    }

    [TestMethod]
    public void FormMainAndPageSetupUiDeclareGlobalWallpaperControls()
    {
        var root = RepositoryRoot();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var formMain = XDocument.Load(Path.Combine(root, "Plain Craft Launcher 2", "FormMain.xaml"));
        var bgHost = formMain.Descendants(p + "Grid")
            .Single(e => (string?)e.Attribute(x + "Name") == "PanBackgroundHost");
        Assert.AreEqual("2", (string?)bgHost.Attribute("Grid.RowSpan"));
        Assert.AreEqual("2", (string?)bgHost.Attribute("Grid.ColumnSpan"));
        Assert.IsTrue(bgHost.Descendants(p + "Canvas").Any(e => (string?)e.Attribute(x + "Name") == "ImgBack"));

        var panBrowse = formMain.Descendants(p + "Grid")
            .Single(e => (string?)e.Attribute(x + "Name") == "PanBrowse");
        Assert.AreEqual("{DynamicResource Hybrid.PageCanvas}", (string?)panBrowse.Attribute("Background"));

        var pageSetup = XDocument.Load(Path.Combine(root, "Plain Craft Launcher 2", "Pages", "PageSetup", "PageSetupUI.xaml"));
        var names = pageSetup.Descendants().Select(e => (string?)e.Attribute(x + "Name")).Where(n => n is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var required in new[] { "PanBackgroundPreview", "ImgBackgroundPreview", "CheckBackgroundAutoTheme", "BtnBackgroundSelect", "BtnBackgroundClear", "SliderBackgroundOpacity" })
            Assert.Contains(required, names, $"Missing control '{required}' in PageSetupUI.xaml");
    }

    [TestMethod]
    public void CustomBackgroundLocalizationExistsAcrossSupportedLanguages()
    {
        var root = RepositoryRoot();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var requiredKeys = new[]
        {
            "Setup.Ui.Background.Filter",
            "Setup.Ui.Background.SelectImage",
            "Setup.Ui.Background.SelectImage.ToolTip",
            "Setup.Ui.Background.ClearCustom",
            "Setup.Ui.Background.AutoTheme",
            "Setup.Ui.Background.AutoTheme.ToolTip",
            "Setup.Ui.Background.EmptyHint",
            "Setup.Ui.Background.EmptySubHint",
            "Setup.Ui.Background.CustomActive",
            "Setup.Ui.Background.FolderActive",
            "Setup.Ui.Background.AppliedSuccess",
            "Setup.Ui.Background.AppliedWithTheme",
            "Setup.Ui.Background.ClearedCustom",
            "Setup.Ui.Background.ThemeDarkName",
            "Setup.Ui.Background.ThemeLightName"
        };

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var path = Path.Combine(root, "PCL.Core", "App", "Localization", "Languages", lang.Code + ".xaml");
            var doc = XDocument.Load(path);
            var keys = doc.Descendants()
                .Where(e => e.Attribute(x + "Key") is not null && !string.IsNullOrWhiteSpace(e.Value))
                .Select(e => (string)e.Attribute(x + "Key")!)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in requiredKeys)
                Assert.Contains(key, keys, $"Missing localization key '{key}' in {lang.Code}.xaml");
        }
    }

    private static Color GetBrushColor(ResourceDictionary dictionary, string key)
    {
        Assert.IsTrue(dictionary.Contains(key), $"Missing resource key: {key}");
        return ((SolidColorBrush)dictionary[key]).Color;
    }
}
