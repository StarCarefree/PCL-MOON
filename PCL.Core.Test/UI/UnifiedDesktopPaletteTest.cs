using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App;
using PCL.Core.UI.Theme;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class UnifiedDesktopPaletteTest
{
    private static string RepositoryRoot([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));

    [TestMethod]
    public void ColorModeDefaultsToOriginalDark()
    {
        var themeGroup = typeof(Config)
            .GetNestedType("PreferenceConfigGroup", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
            .GetNestedType("ThemeConfigGroup", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
        var property = themeGroup.GetProperty("ColorMode")!;
        var attr = property.GetCustomAttributesData()
            .Single(a => a.AttributeType.Name.StartsWith("ConfigItemAttribute", StringComparison.Ordinal));
        Assert.AreEqual("UiDarkMode", attr.ConstructorArguments[0].Value);
        Assert.AreEqual((int)ColorMode.Dark, Convert.ToInt32(attr.ConstructorArguments[1].Value));
    }

    [TestMethod]
    public void PageSetupUiExposesVisibleThemeSwitcher()
    {
        var root = RepositoryRoot();
        var page = XDocument.Load(Path.Combine(root, "Plain Craft Launcher 2", "Pages", "PageSetup", "PageSetupUI.xaml"));
        XNamespace local = "clr-namespace:PCL";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var card = page.Descendants(local + "MyCard")
            .Single(e => (string?)e.Attribute(x + "Name") == "CardTheme");
        Assert.AreEqual("{DynamicResource Setup.Ui.Theme.Title}", (string?)card.Attribute("Title"));
        var radios = card.Descendants(local + "MyRadioBox").ToArray();
        Assert.HasCount(2, radios);
        CollectionAssert.AreEquivalent(
            new[] { "RadioColorModeDark", "RadioColorModeLight" },
            radios.Select(r => (string?)r.Attribute(x + "Name")).ToArray());
        Assert.IsTrue(radios.All(r => (string?)r.Attribute("Check") == "ColorModeRadioChange"));
    }

    [TestMethod]
    public void UnifiedDesktopPaletteSwitchesFrostMoonAndRestoresDark()
    {
        var appResources = new ResourceDictionary();
        var registered = new ResourceDictionary();
        try
        {
            UnifiedDesktopPalette.RegisterHybridDictionary(registered);
            UnifiedDesktopPalette.ApplyAll(appResources, isDark: false);

            Assert.IsFalse(UnifiedDesktopPalette.CurrentIsDarkMode);
            AssertBrushColor(appResources, "ColorBrushBackground", "#F3F5F8");
            AssertBrushColor(appResources, "ColorBrushTransparentBackground", "#FFFFFF");
            AssertBrushColor(appResources, "ColorBrush1", "#171B21");
            AssertBrushColor(appResources, "ColorBrush2", "#9A600D");
            AssertBrushColor(appResources, "ColorBrushBg0", "#B98B42");
            AssertBrushColor(registered, "Hybrid.Background", "#F3F5F8");
            AssertBrushColor(registered, "Hybrid.Sidebar", "#E8ECF2");
            AssertBrushColor(registered, "Hybrid.Surface", "#FFFFFF");
            AssertBrushColor(registered, "Hybrid.Text", "#171B21");
            AssertBrushColor(registered, "Hybrid.Accent", "#9A600D");
            AssertBrushColor(registered, "Hybrid.Button", "#E09B36");
            AssertBrushColor(registered, "Hybrid.SelectedBg", "#FFFFFF");
            AssertBrushColor(registered, "Hybrid.SelectedText", "#171B21");
            AssertBrushColor(registered, "Hybrid.SelectedMarker", "#D9922A");
            AssertBrushColor(registered, "Hybrid.ScrollThumbBg", "#B8C2D0");

            UnifiedDesktopPalette.ApplyAll(appResources, isDark: true);

            Assert.IsTrue(UnifiedDesktopPalette.CurrentIsDarkMode);
            AssertBrushColor(appResources, "ColorBrushBackground", "#111315");
            AssertBrushColor(appResources, "ColorBrushTransparentBackground", "#1B1D21");
            AssertBrushColor(appResources, "ColorBrushBg0", "#8F6D39");
            AssertBrushColor(registered, "Hybrid.Background", "#111315");
            AssertBrushColor(registered, "Hybrid.Sidebar", "#0A0B0D");
            AssertBrushColor(registered, "Hybrid.Accent", "#FFB942");
            AssertBrushColor(registered, "Hybrid.SelectedBg", "#24221D");
            AssertBrushColor(registered, "Hybrid.ScrollThumbBg", "#555A62");
        }
        finally
        {
            UnifiedDesktopPalette.ApplyAll(appResources, isDark: true);
        }
    }

    [TestMethod]
    public void ThemeServiceExposesPreSwitchHookForSnapshotTransition()
    {
        var ev = typeof(ThemeService).GetEvent(nameof(ThemeService.ColorModeChanging));
        Assert.IsNotNull(ev);
        Assert.AreEqual(typeof(Action<bool>), ev.EventHandlerType);
    }

    [TestMethod]
    public void LightThemePromptConfigAndDecisionLogicWorkAsExpected()
    {
        var uiGroup = typeof(States)
            .GetNestedType("UiStatesGroup", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
        var property = uiGroup.GetProperty("LightThemePrompted")!;
        var attr = property.GetCustomAttributesData()
            .Single(a => a.AttributeType.Name.StartsWith("ConfigItemAttribute", StringComparison.Ordinal));
        Assert.AreEqual("UiLightThemePrompted", attr.ConstructorArguments[0].Value);
        Assert.AreEqual(false, Convert.ToBoolean(attr.ConstructorArguments[1].Value));

        Assert.IsTrue(ThemeService.ShouldPromptLightTheme(alreadyPrompted: false, ColorMode.Dark, isSystemLight: true));
        Assert.IsTrue(ThemeService.ShouldPromptLightTheme(alreadyPrompted: false, ColorMode.System, isSystemLight: true));
        Assert.IsFalse(ThemeService.ShouldPromptLightTheme(alreadyPrompted: true, ColorMode.Dark, isSystemLight: true));
        Assert.IsFalse(ThemeService.ShouldPromptLightTheme(alreadyPrompted: false, ColorMode.Light, isSystemLight: true));
        Assert.IsFalse(ThemeService.ShouldPromptLightTheme(alreadyPrompted: false, ColorMode.Dark, isSystemLight: false));
        Assert.IsFalse(ThemeService.ShouldPromptLightTheme(alreadyPrompted: false, ColorMode.Dark, isSystemLight: true, isAutomatedTest: true));
    }

    [TestMethod]
    public void LightThemePromptLocalizationExistsAcrossSupportedLanguages()
    {
        var root = RepositoryRoot();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var requiredKeys = new[]
        {
            "Main.LightThemePrompt.Title",
            "Main.LightThemePrompt.Message",
            "Main.LightThemePrompt.TryNow",
            "Main.LightThemePrompt.KeepDark"
        };

        foreach (var lang in PCL.Core.App.Localization.LocalizationService.SupportedLanguages)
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

    [TestMethod]
    public void WebUiAssetsContainFrostMoonThemeBridge()
    {
        var root = RepositoryRoot();
        var css = File.ReadAllText(Path.Combine(root, "Plain Craft Launcher 2", "Modules", "WebUi", "www", "app.css"));
        var js = File.ReadAllText(Path.Combine(root, "Plain Craft Launcher 2", "Modules", "WebUi", "www", "app.js"));
        Assert.Contains(":root[data-theme=\"light\"]", css);
        Assert.Contains("--bg: #f3f5f8;", css);
        Assert.Contains("--gold: #9a600d;", css);
        Assert.Contains("--scroll-track: #f3f5f8;", css);
        Assert.Contains(":root[data-theme=\"light\"],", css);
        Assert.Contains(":root[data-theme=\"light\"]::-webkit-scrollbar-track,", css);
        Assert.Contains(":root[data-theme=\"light\"] .card-open:hover:not(:disabled)", css);
        Assert.Contains("data.type === \"theme\"", js);
        Assert.Contains("applyTheme(data.theme)", js);
    }

    [TestMethod]
    public void HybridSnapshotSwapIsAtomicAndIdempotent()
    {
        var appResources = new ResourceDictionary();
        var registered = new ResourceDictionary();
        try
        {
            UnifiedDesktopPalette.RegisterHybridDictionary(registered);
            Assert.HasCount(1, registered.MergedDictionaries);

            UnifiedDesktopPalette.ApplyAll(appResources, isDark: false);
            UnifiedDesktopPalette.ApplyAll(appResources, isDark: false);
            Assert.HasCount(1, appResources.MergedDictionaries);
            Assert.HasCount(1, registered.MergedDictionaries);

            AssertBrushColor(appResources, "Browse.Canvas", "#F3F5F8");
            AssertBrushColor(registered, "Browse.Gold", "#9A600D");
            Assert.IsInstanceOfType<DrawingBrush>(appResources["Browse.HeroGridVBrush"]);

            UnifiedDesktopPalette.ApplyAll(appResources, isDark: true);
            Assert.HasCount(1, appResources.MergedDictionaries);
            Assert.HasCount(1, registered.MergedDictionaries);
            AssertBrushColor(appResources, "Browse.Canvas", "#141414");
            AssertBrushColor(registered, "Browse.Gold", "#E0A24A");
            Assert.IsInstanceOfType<DrawingBrush>(registered["Browse.HeroGridVBrush"]);
        }
        finally
        {
            UnifiedDesktopPalette.ApplyAll(new ResourceDictionary(), isDark: true);
        }
    }

    [TestMethod]
    public void PaletteKeysDoNotCollideWithNonBrushXamlResources()
    {
        var dark = new ResourceDictionary();
        var light = new ResourceDictionary();
        try
        {
            UnifiedDesktopPalette.ApplyAll(dark, isDark: true);
            UnifiedDesktopPalette.ApplyAll(light, isDark: false);
            var darkKeys = CollectAllKeys(dark);
            var lightKeys = CollectAllKeys(light);
            CollectionAssert.AreEqual(darkKeys, lightKeys);

            var paletteKeys = darkKeys.ToHashSet(StringComparer.Ordinal);
            var allowedTags = new[] { "SolidColorBrush", "LinearGradientBrush", "RadialGradientBrush", "Color" };
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var root = RepositoryRoot();
            var collisions = new System.Collections.Generic.List<string>();

            foreach (var dir in new[] { Path.Combine(root, "Plain Craft Launcher 2"), Path.Combine(root, "PCL.Core") })
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.xaml", SearchOption.AllDirectories))
                {
                    if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var doc = XDocument.Load(file);
                    foreach (var el in doc.Descendants())
                    {
                        var key = (string?)el.Attribute(x + "Key");
                        if (key is null || !paletteKeys.Contains(key)) continue;
                        if (!allowedTags.Contains(el.Name.LocalName, StringComparer.Ordinal))
                            collisions.Add($"{Path.GetRelativePath(root, file)}:<{el.Name.LocalName} x:Key=\"{key}\">");
                    }
                }
            }

            Assert.IsEmpty(collisions, "Palette keys collide with non-brush XAML resources: " + string.Join(", ", collisions));
        }
        finally
        {
            UnifiedDesktopPalette.ApplyAll(new ResourceDictionary(), isDark: true);
        }
    }

    private static string[] CollectAllKeys(ResourceDictionary dict)
    {
        var keys = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        void Visit(ResourceDictionary current)
        {
            foreach (var key in current.Keys)
            {
                if (key is string name) keys.Add(name);
            }
            foreach (var merged in current.MergedDictionaries) Visit(merged);
        }
        Visit(dict);
        return keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    }

    private static void AssertBrushColor(ResourceDictionary dict, string key, string expectedHex)
    {
        Assert.IsTrue(dict.Contains(key), $"Missing resource key: {key}");
        var brush = dict[key] as SolidColorBrush;
        Assert.IsNotNull(brush, $"Resource {key} is not SolidColorBrush");
        Assert.AreEqual((Color)ColorConverter.ConvertFromString(expectedHex), brush.Color, $"Mismatch for {key}");
    }
}
