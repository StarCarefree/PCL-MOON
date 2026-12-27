using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace PCL.Core.UI.Theme;

/// <summary>自定义壁纸给统一调色板叠加的透底与动态强调色参数。</summary>
public readonly record struct WallpaperPaletteConfig(
    bool HasBackdrop,
    bool AdaptAccent,
    double AccentHue,
    double AccentChroma)
{
    public static readonly WallpaperPaletteConfig None = new(false, false, 0, 0);
}

/// <summary>Shared charcoal/gold (dark) and frost-moon (light) palette for the native launcher and hybrid shell.</summary>
public static class UnifiedDesktopPalette
{
    private static readonly List<WeakReference<ResourceDictionary>> HybridDictionaries = [];
    private static readonly object HybridSnapshotLock = new();
    private static readonly HashSet<ResourceDictionary> ManagedSnapshots = new(ReferenceEqualityComparer.Instance);
    private static ResourceDictionary? _darkHybridSnapshot;
    private static ResourceDictionary? _lightHybridSnapshot;
    private static ResourceDictionary? _activeWallpaperSnapshot;
    private static (bool IsDark, WallpaperPaletteConfig Wallpaper) _activeWallpaperKey;

    /// <summary>默认为深色模式，保证独立冒烟测试与未初始化态维持原外观。</summary>
    public static bool CurrentIsDarkMode { get; private set; } = true;

    public static WallpaperPaletteConfig CurrentWallpaper { get; private set; } = WallpaperPaletteConfig.None;

    public static void SetWallpaperPalette(WallpaperPaletteConfig config)
    {
        if (config.HasBackdrop)
        {
            var normalizedHue = config.AccentHue % 360.0;
            if (normalizedHue < 0) normalizedHue += 360.0;
            config = config with
            {
                AccentHue = normalizedHue,
                AccentChroma = config.AdaptAccent ? Math.Clamp(config.AccentChroma, 0.08, 0.16) : 0
            };
        }
        else
        {
            config = WallpaperPaletteConfig.None;
        }

        if (CurrentWallpaper == config) return;
        CurrentWallpaper = config;
        if (!config.HasBackdrop)
        {
            lock (HybridSnapshotLock)
            {
                _activeWallpaperSnapshot = null;
                _activeWallpaperKey = default;
            }
        }
        SyncRegisteredHybridDictionaries(CurrentIsDarkMode);
    }

    public static void RegisterHybridDictionary(ResourceDictionary dictionary)
    {
        if (dictionary is null) return;
        ApplyHybrid(dictionary, CurrentIsDarkMode);
        for (var i = HybridDictionaries.Count - 1; i >= 0; i--)
        {
            if (!HybridDictionaries[i].TryGetTarget(out var target))
            {
                HybridDictionaries.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(target, dictionary)) return;
        }
        HybridDictionaries.Add(new WeakReference<ResourceDictionary>(dictionary));
    }

    public static void ApplyAll(ResourceDictionary resources, bool isDark)
    {
        ApplyNeutral(resources, isDark);
        ApplyAccent(resources, isDark);
    }

    public static void ApplyNeutral(ResourceDictionary resources, bool isDark = true)
    {
        CurrentIsDarkMode = isDark;
        if (isDark)
        {
            SetColorAndBrush(resources, "Gray1", "#ECEDEF");
            SetColorAndBrush(resources, "Gray2", "#CCD0D5");
            SetColorAndBrush(resources, "Gray3", "#A3A8B0");
            SetColorAndBrush(resources, "Gray4", "#737982");
            SetColorAndBrush(resources, "Gray5", "#45494F");
            SetColorAndBrush(resources, "Gray6", "#2E3136");
            SetColorAndBrush(resources, "Gray7", "#24262A");
            SetColorAndBrush(resources, "Gray8", "#1B1D21");
            SetColorAndBrush(resources, "Background", "#111315");
            SetColorAndBrush(resources, "TransparentBackground", "#1B1D21");
            SetColorAndBrush(resources, "HalfWhite", "#222428");
            SetColorAndBrush(resources, "SemiWhite", "#24262A");
            SetColorAndBrush(resources, "White", "#1B1D21");
            SetColorAndBrush(resources, "ToolTip", "#24262A");
            SetColorAndBrush(resources, "Transparent", "#00111315");
            SetColorAndBrush(resources, "RedBack", "#3A2424");
            SetColorAndBrush(resources, "RedLight", "#FF6B63");
            SetColorAndBrush(resources, "RedDark", "#F05448");
            SetColorAndBrush(resources, "Memory", "#A3A8B0");
            SetColorAndBrush(resources, "ControlBorder", "#3A3D42");
            SetColorAndBrush(resources, "Shadow", "#000000");
        }
        else
        {
            // 霜月清晖（冷月灰白 + 沉琥珀金）
            SetColorAndBrush(resources, "Gray1", "#171B21");
            SetColorAndBrush(resources, "Gray2", "#333A45");
            SetColorAndBrush(resources, "Gray3", "#505865");
            SetColorAndBrush(resources, "Gray4", "#666F7D");
            SetColorAndBrush(resources, "Gray5", "#B8C1CE");
            SetColorAndBrush(resources, "Gray6", "#DFE4EC");
            SetColorAndBrush(resources, "Gray7", "#EBEEF4");
            SetColorAndBrush(resources, "Gray8", "#FFFFFF");
            SetColorAndBrush(resources, "Background", "#F3F5F8");
            SetColorAndBrush(resources, "TransparentBackground", "#FFFFFF");
            SetColorAndBrush(resources, "HalfWhite", "#F4F6FA");
            SetColorAndBrush(resources, "SemiWhite", "#EBEEF4");
            SetColorAndBrush(resources, "White", "#FFFFFF");
            SetColorAndBrush(resources, "ToolTip", "#FFFFFF");
            SetColorAndBrush(resources, "Transparent", "#00F3F5F8");
            SetColorAndBrush(resources, "RedBack", "#FCECEC");
            SetColorAndBrush(resources, "RedLight", "#D14741");
            SetColorAndBrush(resources, "RedDark", "#B63934");
            SetColorAndBrush(resources, "Memory", "#505865");
            SetColorAndBrush(resources, "ControlBorder", "#DFE4EC");
            SetColorAndBrush(resources, "Shadow", "#171B21");
        }
        if (CurrentWallpaper.HasBackdrop)
            ApplyWallpaperNeutralOverlay(resources, isDark, CurrentWallpaper);
        ApplyHybrid(resources, isDark);
        SyncRegisteredHybridDictionaries(isDark);
    }

    public static void ApplyAccent(ResourceDictionary resources, bool isDark = true)
    {
        CurrentIsDarkMode = isDark;
        if (isDark)
        {
            SetColorAndBrush(resources, "1", "#ECEDEF");
            SetColorAndBrush(resources, "2", "#E0A24A");
            SetColorAndBrush(resources, "3", "#FFB942");
            SetColorAndBrush(resources, "4", "#F0B15A");
            SetColorAndBrush(resources, "5", "#AC7836");
            SetColorAndBrush(resources, "6", "#51402B");
            SetColorAndBrush(resources, "7", "#332C22");
            SetColorAndBrush(resources, "8", "#211E19");
            SetColorAndBrush(resources, "Bg0", "#8F6D39");
            SetColorAndBrush(resources, "Bg1", "#272A2E");
            SetColorAndBrush(resources, "SemiTransparent", "#01111315");
        }
        else
        {
            SetColorAndBrush(resources, "1", "#171B21");
            SetColorAndBrush(resources, "2", "#9A600D");
            SetColorAndBrush(resources, "3", "#7B4A07");
            SetColorAndBrush(resources, "4", "#B87518");
            SetColorAndBrush(resources, "5", "#D6A85E");
            SetColorAndBrush(resources, "6", "#EFE0C2");
            SetColorAndBrush(resources, "7", "#FBF1E0");
            SetColorAndBrush(resources, "8", "#FDF7EC");
            SetColorAndBrush(resources, "Bg0", "#B98B42");
            SetColorAndBrush(resources, "Bg1", "#EBEEF4");
            SetColorAndBrush(resources, "SemiTransparent", "#01F3F5F8");
        }
        if (CurrentWallpaper.HasBackdrop)
            ApplyWallpaperAccentOverlay(resources, isDark, CurrentWallpaper);
        ApplyHybrid(resources, isDark);
        SyncRegisteredHybridDictionaries(isDark);
    }

    private static ResourceDictionary GetHybridSnapshot(bool isDark)
    {
        if (CurrentWallpaper.HasBackdrop)
        {
            var key = (isDark, CurrentWallpaper);
            lock (HybridSnapshotLock)
            {
                if (_activeWallpaperSnapshot is not null && _activeWallpaperKey == key)
                    return _activeWallpaperSnapshot;
                var snapshot = new ResourceDictionary();
                PopulateHybridTokens(snapshot, isDark);
                ApplyWallpaperHybridOverlay(snapshot, isDark, CurrentWallpaper);
                ManagedSnapshots.Add(snapshot);
                _activeWallpaperSnapshot = snapshot;
                _activeWallpaperKey = key;
                return snapshot;
            }
        }

        var cached = isDark ? _darkHybridSnapshot : _lightHybridSnapshot;
        if (cached is not null) return cached;
        lock (HybridSnapshotLock)
        {
            cached = isDark ? _darkHybridSnapshot : _lightHybridSnapshot;
            if (cached is not null) return cached;
            var snapshot = new ResourceDictionary();
            PopulateHybridTokens(snapshot, isDark);
            ManagedSnapshots.Add(snapshot);
            if (isDark) _darkHybridSnapshot = snapshot;
            else _lightHybridSnapshot = snapshot;
            return snapshot;
        }
    }

    public static void ApplyHybrid(ResourceDictionary resources, bool isDark)
    {
        var target = GetHybridSnapshot(isDark);
        var merged = resources.MergedDictionaries;
        var managedIndex = -1;
        lock (HybridSnapshotLock)
        {
            for (var i = 0; i < merged.Count; i++)
            {
                if (ReferenceEquals(merged[i], target)) return;
                if (ManagedSnapshots.Contains(merged[i])) managedIndex = i;
            }
        }
        // 单次原子替换，避免逐键写入触发多次全视觉树 DynamicResource 失效遍历
        if (managedIndex >= 0) merged[managedIndex] = target;
        else merged.Add(target);
    }

    private static void PopulateHybridTokens(ResourceDictionary resources, bool isDark)
    {
        if (isDark)
        {
            SetBrush(resources, "Hybrid.Background", "#111315");
            SetBrush(resources, "Hybrid.PageCanvas", "#111315");
            SetBrush(resources, "Hybrid.Sidebar", "#0A0B0D");
            SetBrush(resources, "Hybrid.Titlebar", "#151719");
            SetBrush(resources, "Hybrid.Surface", "#1B1D21");
            SetBrush(resources, "Hybrid.Surface2", "#24262A");
            SetBrush(resources, "Hybrid.SurfaceHover", "#202226");
            SetBrush(resources, "Hybrid.SurfaceActive", "#242629");
            SetBrush(resources, "Hybrid.NavActiveBorder", "#00000000");
            SetBrush(resources, "Hybrid.NavActiveFg", "#FFB942");
            SetBrush(resources, "Hybrid.SelectedBg", "#24221D");
            SetBrush(resources, "Hybrid.SelectedBorder", "#483D2B");
            SetBrush(resources, "Hybrid.SelectedText", "#F3DCB0");
            SetBrush(resources, "Hybrid.SelectedMarker", "#FFB942");
            SetBrush(resources, "Hybrid.ControlBg", "#202226");
            SetBrush(resources, "Hybrid.ControlHover", "#24272C");
            SetBrush(resources, "Hybrid.ControlBorder", "#3A3D42");
            SetBrush(resources, "Hybrid.Line", "#2A2D32");
            SetBrush(resources, "Hybrid.LineStrong", "#3A3E45");
            SetBrush(resources, "Hybrid.Text", "#ECEDEF");
            SetBrush(resources, "Hybrid.Muted", "#9299A3");
            SetBrush(resources, "Hybrid.Faint", "#707781");
            SetBrush(resources, "Hybrid.Accent", "#FFB942");
            SetBrush(resources, "Hybrid.AccentHot", "#FFD282");
            SetBrush(resources, "Hybrid.AccentSoft", "#292721");
            SetBrush(resources, "Hybrid.AccentSoftStrong", "#2A2214");
            SetBrush(resources, "Hybrid.AccentBorder", "#514533");
            SetBrush(resources, "Hybrid.AccentBorderStrong", "#79613D");
            SetBrush(resources, "Hybrid.Button", "#FFB942");
            SetBrush(resources, "Hybrid.ButtonHover", "#FFCE70");
            SetBrush(resources, "Hybrid.ButtonInk", "#16181B");
            SetBrush(resources, "Hybrid.BadgeBg", "#242629");
            SetBrush(resources, "Hybrid.AvatarBg", "#282B30");
            SetBrush(resources, "Hybrid.GearBg", "#2A2D32");
            SetBrush(resources, "Hybrid.GearHoverBg", "#3A3328");
            SetBrush(resources, "Hybrid.Backdrop", "#C0080A0C");
            SetBrush(resources, "Hybrid.CardOverlay", "#16181C");
            SetBrush(resources, "Hybrid.CardOverlayBorder", "#34302A");
            SetBrush(resources, "Hybrid.Danger", "#E7B1A6");
            SetBrush(resources, "Hybrid.DangerHover", "#FFD2C7");
            SetBrush(resources, "Hybrid.DangerBg", "#24262B");
            SetBrush(resources, "Hybrid.DangerHoverBg", "#3A241E");
            SetBrush(resources, "Hybrid.DangerPressedBg", "#4A2A22");
            SetBrush(resources, "Hybrid.DangerBorder", "#C48B7C");
            SetBrush(resources, "Hybrid.Ok", "#C6D4B1");
            SetBrush(resources, "Hybrid.OkBg", "#242C25");
            SetBrush(resources, "Hybrid.OkBorder", "#3D493C");
            SetBrush(resources, "Hybrid.ScrollThumbBg", "#555A62");
            SetBrush(resources, "Hybrid.ScrollThumbHoverBg", "#C99952");
            SetBrush(resources, "Hybrid.ScrollThumbDragBg", "#FFB942");
            SetBrush(resources, "Hybrid.ScrollRailBg", "#202226");
            SetBrush(resources, "Hybrid.LogBg", "#111315");
            SetBrush(resources, "Hybrid.LogText", "#C9CED6");
            SetBrush(resources, "Hybrid.LogDebug", "#7C8490");
            SetBrush(resources, "Hybrid.LogWarn", "#FFB942");
            SetBrush(resources, "Hybrid.LogError", "#FF6B6B");
            SetBrush(resources, "Hybrid.ConsoleBg", "#161A23");
            SetBrush(resources, "Hybrid.ConsoleText", "#F5F5F5");

            // 浏览页骨架屏
            SetBrush(resources, "Hybrid.BrowseBg", "#141414");
            SetBrush(resources, "Hybrid.BrowsePanel", "#1C1C1C");
            SetBrush(resources, "Hybrid.BrowseLine", "#2E2E2E");
            SetBrush(resources, "Hybrid.BrowseBar", "#262626");
            SetBrush(resources, "Hybrid.BrowseTabActive", "#2E271D");
            SetBrush(resources, "Hybrid.BrowseGold", "#E0A24A");
            SetBrush(resources, "Hybrid.BrowseText", "#F3F1EC");
            SetBrush(resources, "Hybrid.BrowseMuted", "#A39E96");

            // 原生浏览页双主题语义 Token（炭黑琥珀金）
            ApplyBrowseTokensDark(resources);

            // 仪表盘与 HeroCard
            SetBrush(resources, "Dashboard.ButtonHoverBg", "#303137");
            SetBrush(resources, "Dashboard.ButtonPressedBg", "#3A3225");
            SetBrush(resources, "Dashboard.FilterHighlightBg", "#34302A");
            SetBrush(resources, "Dashboard.FilterSelectedBg", "#3A3225");
            SetBrush(resources, "Dashboard.EditBarBg", "#24231F");
            SetBrush(resources, "Dashboard.HeroBorder", "#34302A");
            SetBrush(resources, "Dashboard.HeroKicker", "#D6B372");
            SetBrush(resources, "Dashboard.HeroDetail", "#B6BBC1");
            SetBrush(resources, "Dashboard.HeroIconBg", "#252F2D");
            SetBrush(resources, "Dashboard.HeroIconBorder", "#52614A");
            SetBrush(resources, "Dashboard.HeroIconLetter", "#D5DFBD");
            SetBrush(resources, "Dashboard.HeroRidgeFar", "#2C4541");
            SetBrush(resources, "Dashboard.HeroRidgeNear", "#0A0E12");
            SetLinearGradient(resources, "Dashboard.HeroBg", new Point(0, 0), new Point(1, 1),
                ("#252B2D", 0), ("#171B1E", 0.65), ("#302A20", 1));

            // 底部启动坞与过渡幕
            SetBrush(resources, "LaunchDock.Border", "#51412A");
            SetBrush(resources, "LaunchDock.Track", "#34373D");
            SetBrush(resources, "Transition.Bg", "#0D0F12");
            SetRadialGradient(resources, "Transition.Glow", new Point(0.5, 0.48), 0.46, 0.54,
                ("#16D8B474", 0), ("#08CFA866", 0.42), ("#00111315", 1));

            // 独立启动窗口与启动加载屏
            SetBrush(resources, "Launch.WindowBgSolid", "#0D0F12");
            SetLinearGradient(resources, "Launch.WindowBg", new Point(0, 0), new Point(1, 1),
                ("#0F1115", 0), ("#0D0F12", 0.58), ("#12110F", 1));
            SetLinearGradient(resources, "Launch.WindowBorder", new Point(0, 0), new Point(0, 1),
                ("#473B28", 0), ("#282B31", 0.35), ("#1F2227", 1));
            SetBrush(resources, "Launch.Kicker", "#CFA054");
            SetBrush(resources, "Launch.Title", "#F3F4F6");
            SetBrush(resources, "Launch.PillBg", "#99171A20");
            SetBrush(resources, "Launch.PillBorder", "#282C34");
            SetBrush(resources, "Launch.PillText", "#B5BCC6");
            SetBrush(resources, "Launch.StatusCardBg", "#B814171B");
            SetBrush(resources, "Launch.StatusCardBorder", "#23272E");
            SetBrush(resources, "Launch.StageText", "#F0F2F5");
            SetBrush(resources, "Launch.CountText", "#868E99");
            SetBrush(resources, "Launch.TrackBg", "#20232A");
            SetBrush(resources, "Launch.DetailText", "#A0A7B2");
            SetBrush(resources, "Launch.NoticeText", "#7E8590");
            SetBrush(resources, "Launch.PhaseCaption", "#A4ABB6");
            SetBrush(resources, "Launch.ElapsedText", "#747B86");
            SetBrush(resources, "Launch.Error", "#F08C83");
            SetBrush(resources, "Launch.GoldSoft", "#EFCF94");
            SetBrush(resources, "Launch.LineMuted", "#23262C");
            SetBrush(resources, "Launch.StepDoneBg", "#14171B");
            SetBrush(resources, "Launch.StepIdleBg", "#111317");
            SetBrush(resources, "Launch.StepActiveBorder", "#765B2D");
            SetBrush(resources, "Launch.StepErrorBorder", "#8A4540");
            SetBrush(resources, "Launch.StepDoneBorder", "#2F3138");
            SetBrush(resources, "Launch.StepDoneBar", "#5E4E31");
            SetBrush(resources, "Launch.StepIdleBar", "#2A2E36");
            SetBrush(resources, "Launch.BridgeIdle", "#282C33");
            SetBrush(resources, "Launch.OrbitOuter", "#3A3123");
            SetBrush(resources, "Launch.OrbitInner", "#2D323A");
            SetBrush(resources, "Launch.OrbitDot", "#9AA3B0");
            SetBrush(resources, "Launch.StarCross", "#8B7855");
            SetBrush(resources, "Launch.StarTiny", "#8A929E");
            SetBrush(resources, "Launch.StarMain", "#FFB942");
            SetBrush(resources, "Launch.RidgeFar", "#2C4541");
            SetBrush(resources, "Launch.RidgeNear", "#07090C");
            SetBrush(resources, "Launch.ActionFg", "#D6DBE2");
            SetBrush(resources, "Launch.ActionBg", "#181B20");
            SetBrush(resources, "Launch.ActionBorder", "#2D323A");
            SetBrush(resources, "Launch.ActionHoverBg", "#23272F");
            SetBrush(resources, "Launch.ActionHoverBorder", "#4A4132");
            SetBrush(resources, "Launch.ActionHoverFg", "#F3F4F6");
            SetBrush(resources, "Launch.ActionPressedBg", "#2C261D");
            SetBrush(resources, "Launch.ActionPressedBorder", "#695434");
            SetBrush(resources, "Launch.CancelFg", "#EAB865");
            SetBrush(resources, "Launch.CancelBg", "#1E1A14");
            SetBrush(resources, "Launch.CancelBorder", "#4C3D25");
            SetBrush(resources, "Launch.CancelHoverBg", "#2D2317");
            SetBrush(resources, "Launch.CancelHoverBorder", "#7A5D31");
            SetBrush(resources, "Launch.CancelHoverFg", "#FFD282");
            SetBrush(resources, "Launch.CancelPressedBg", "#3A2B18");
            SetRadialGradient(resources, "Launch.AmbientGold", new Point(0.84, 0.25), 0.54, 0.62,
                ("#2EFFB942", 0), ("#12E0A24A", 0.46), ("#000D0F12", 1));
            SetRadialGradient(resources, "Launch.AmbientError", new Point(0.84, 0.25), 0.54, 0.62,
                ("#2CF08C83", 0), ("#10D06A62", 0.46), ("#000D0F12", 1));
            SetRadialGradient(resources, "Launch.AmbientCool", new Point(0.12, 0.92), 0.52, 0.56,
                ("#16283938", 0), ("#000D0F12", 1));
            SetLinearGradient(resources, "Launch.StepActiveBg", new Point(0, 0), new Point(1, 1),
                ("#241E14", 0), ("#17191D", 1));
            SetLinearGradient(resources, "Launch.StepErrorBg", new Point(0, 0), new Point(1, 1),
                ("#261818", 0), ("#17191D", 1));
            SetLinearGradient(resources, "Launch.BridgeActive", new Point(0, 0), new Point(1, 0),
                ("#594729", 0), ("#FFB942", 1));
            SetLinearGradient(resources, "Launch.MoonFill", new Point(0, 0), new Point(1, 1),
                ("#FFF1CB", 0), ("#EFCF94", 0.55), ("#D4A356", 1));
        }
        else
        {
            // 霜月清晖（冷月灰白 + 沉琥珀文字金 + 暖金主按钮）
            SetBrush(resources, "Hybrid.Background", "#F3F5F8");
            SetBrush(resources, "Hybrid.PageCanvas", "#F3F5F8");
            SetBrush(resources, "Hybrid.Sidebar", "#E8ECF2");
            SetBrush(resources, "Hybrid.Titlebar", "#EDF0F5");
            SetBrush(resources, "Hybrid.Surface", "#FFFFFF");
            SetBrush(resources, "Hybrid.Surface2", "#EBEEF4");
            SetBrush(resources, "Hybrid.SurfaceHover", "#F0F3F8");
            SetBrush(resources, "Hybrid.SurfaceActive", "#FFFFFF");
            SetBrush(resources, "Hybrid.NavActiveBorder", "#D4DCE7");
            SetBrush(resources, "Hybrid.NavActiveFg", "#171B21");
            SetBrush(resources, "Hybrid.SelectedBg", "#FFFFFF");
            SetBrush(resources, "Hybrid.SelectedBorder", "#D4DCE7");
            SetBrush(resources, "Hybrid.SelectedText", "#171B21");
            SetBrush(resources, "Hybrid.SelectedMarker", "#D9922A");
            SetBrush(resources, "Hybrid.ControlBg", "#F6F8FB");
            SetBrush(resources, "Hybrid.ControlHover", "#EAEFF6");
            SetBrush(resources, "Hybrid.ControlBorder", "#C8D0DC");
            SetBrush(resources, "Hybrid.Line", "#DFE4EC");
            SetBrush(resources, "Hybrid.LineStrong", "#C8D0DC");
            SetBrush(resources, "Hybrid.Text", "#171B21");
            SetBrush(resources, "Hybrid.Muted", "#505865");
            SetBrush(resources, "Hybrid.Faint", "#666F7D");
            SetBrush(resources, "Hybrid.Accent", "#9A600D");
            SetBrush(resources, "Hybrid.AccentHot", "#7B4A07");
            SetBrush(resources, "Hybrid.AccentSoft", "#FBF1E0");
            SetBrush(resources, "Hybrid.AccentSoftStrong", "#FFFBF2");
            SetBrush(resources, "Hybrid.AccentBorder", "#DEC08C");
            SetBrush(resources, "Hybrid.AccentBorderStrong", "#C99A4E");
            SetBrush(resources, "Hybrid.Button", "#E09B36");
            SetBrush(resources, "Hybrid.ButtonHover", "#CE8823");
            SetBrush(resources, "Hybrid.ButtonInk", "#1A140B");
            SetBrush(resources, "Hybrid.BadgeBg", "#DCE2EC");
            SetBrush(resources, "Hybrid.AvatarBg", "#DCE2EC");
            SetBrush(resources, "Hybrid.GearBg", "#E2E7F0");
            SetBrush(resources, "Hybrid.GearHoverBg", "#F6E5C6");
            SetBrush(resources, "Hybrid.Backdrop", "#66171B21");
            SetBrush(resources, "Hybrid.CardOverlay", "#F7F9FC");
            SetBrush(resources, "Hybrid.CardOverlayBorder", "#D5DCE6");
            SetBrush(resources, "Hybrid.Danger", "#B63934");
            SetBrush(resources, "Hybrid.DangerHover", "#952824");
            SetBrush(resources, "Hybrid.DangerBg", "#FCECEC");
            SetBrush(resources, "Hybrid.DangerHoverBg", "#F8D8D6");
            SetBrush(resources, "Hybrid.DangerPressedBg", "#F2C5C2");
            SetBrush(resources, "Hybrid.DangerBorder", "#E2A19D");
            SetBrush(resources, "Hybrid.Ok", "#2F6B48");
            SetBrush(resources, "Hybrid.OkBg", "#E7F4EC");
            SetBrush(resources, "Hybrid.OkBorder", "#B4D9C2");
            SetBrush(resources, "Hybrid.ScrollThumbBg", "#B8C2D0");
            SetBrush(resources, "Hybrid.ScrollThumbHoverBg", "#C98B2E");
            SetBrush(resources, "Hybrid.ScrollThumbDragBg", "#9A600D");
            SetBrush(resources, "Hybrid.ScrollRailBg", "#E5EAF1");
            SetBrush(resources, "Hybrid.LogBg", "#F8FAFC");
            SetBrush(resources, "Hybrid.LogText", "#1F2630");
            SetBrush(resources, "Hybrid.LogDebug", "#666F7D");
            SetBrush(resources, "Hybrid.LogWarn", "#9A600D");
            SetBrush(resources, "Hybrid.LogError", "#B63934");
            SetBrush(resources, "Hybrid.ConsoleBg", "#F7F9FC");
            SetBrush(resources, "Hybrid.ConsoleText", "#171B21");

            // 浏览页骨架屏
            SetBrush(resources, "Hybrid.BrowseBg", "#F3F5F8");
            SetBrush(resources, "Hybrid.BrowsePanel", "#FFFFFF");
            SetBrush(resources, "Hybrid.BrowseLine", "#DFE4EC");
            SetBrush(resources, "Hybrid.BrowseBar", "#E8ECF2");
            SetBrush(resources, "Hybrid.BrowseTabActive", "#FBF1E0");
            SetBrush(resources, "Hybrid.BrowseGold", "#9A600D");
            SetBrush(resources, "Hybrid.BrowseText", "#171B21");
            SetBrush(resources, "Hybrid.BrowseMuted", "#505865");

            // 原生浏览页双主题语义 Token（霜月清晖）
            ApplyBrowseTokensLight(resources);

            // 仪表盘与 HeroCard
            SetBrush(resources, "Dashboard.ButtonHoverBg", "#EAEFF6");
            SetBrush(resources, "Dashboard.ButtonPressedBg", "#FBF1E0");
            SetBrush(resources, "Dashboard.FilterHighlightBg", "#EDF1F7");
            SetBrush(resources, "Dashboard.FilterSelectedBg", "#E7EDF6");
            SetBrush(resources, "Dashboard.EditBarBg", "#FDF6E9");
            SetBrush(resources, "Dashboard.HeroBorder", "#D7DFE9");
            SetBrush(resources, "Dashboard.HeroKicker", "#9A600D");
            SetBrush(resources, "Dashboard.HeroDetail", "#505865");
            SetBrush(resources, "Dashboard.HeroIconBg", "#FFFFFF");
            SetBrush(resources, "Dashboard.HeroIconBorder", "#CFD8E4");
            SetBrush(resources, "Dashboard.HeroIconLetter", "#2F6B48");
            SetBrush(resources, "Dashboard.HeroRidgeFar", "#98ACC0");
            SetBrush(resources, "Dashboard.HeroRidgeNear", "#7C90A6");
            SetLinearGradient(resources, "Dashboard.HeroBg", new Point(0, 0), new Point(1, 1),
                ("#E8EEF6", 0), ("#F5F7FA", 0.62), ("#F5EEE0", 1));

            // 底部启动坞与过渡幕
            SetBrush(resources, "LaunchDock.Border", "#DEC08C");
            SetBrush(resources, "LaunchDock.Track", "#E2E7F0");
            SetBrush(resources, "Transition.Bg", "#F3F5F8");
            SetRadialGradient(resources, "Transition.Glow", new Point(0.5, 0.48), 0.46, 0.54,
                ("#20E09B36", 0), ("#0EC98B2E", 0.42), ("#00F3F5F8", 1));

            // 独立启动窗口与启动加载屏
            SetBrush(resources, "Launch.WindowBgSolid", "#F3F5F8");
            SetLinearGradient(resources, "Launch.WindowBg", new Point(0, 0), new Point(1, 1),
                ("#F5F7FA", 0), ("#F1F4F8", 0.58), ("#F6F2EA", 1));
            SetLinearGradient(resources, "Launch.WindowBorder", new Point(0, 0), new Point(0, 1),
                ("#DEC08C", 0), ("#D3DBE6", 0.35), ("#C8D0DC", 1));
            SetBrush(resources, "Launch.Kicker", "#9A600D");
            SetBrush(resources, "Launch.Title", "#171B21");
            SetBrush(resources, "Launch.PillBg", "#E6FFFFFF");
            SetBrush(resources, "Launch.PillBorder", "#DFE4EC");
            SetBrush(resources, "Launch.PillText", "#505865");
            SetBrush(resources, "Launch.StatusCardBg", "#F2FFFFFF");
            SetBrush(resources, "Launch.StatusCardBorder", "#DFE4EC");
            SetBrush(resources, "Launch.StageText", "#171B21");
            SetBrush(resources, "Launch.CountText", "#666F7D");
            SetBrush(resources, "Launch.TrackBg", "#E2E7F0");
            SetBrush(resources, "Launch.DetailText", "#505865");
            SetBrush(resources, "Launch.NoticeText", "#666F7D");
            SetBrush(resources, "Launch.PhaseCaption", "#505865");
            SetBrush(resources, "Launch.ElapsedText", "#666F7D");
            SetBrush(resources, "Launch.Error", "#B63934");
            SetBrush(resources, "Launch.GoldSoft", "#2F6B48");
            SetBrush(resources, "Launch.LineMuted", "#DFE4EC");
            SetBrush(resources, "Launch.StepDoneBg", "#F7F9FC");
            SetBrush(resources, "Launch.StepIdleBg", "#EDF1F6");
            SetBrush(resources, "Launch.StepActiveBorder", "#DEC08C");
            SetBrush(resources, "Launch.StepErrorBorder", "#E2A19D");
            SetBrush(resources, "Launch.StepDoneBorder", "#D5DCE6");
            SetBrush(resources, "Launch.StepDoneBar", "#2F6B48");
            SetBrush(resources, "Launch.StepIdleBar", "#C8D0DC");
            SetBrush(resources, "Launch.BridgeIdle", "#D5DCE6");
            SetBrush(resources, "Launch.OrbitOuter", "#D6C19D");
            SetBrush(resources, "Launch.OrbitInner", "#B8C3D2");
            SetBrush(resources, "Launch.OrbitDot", "#7B8797");
            SetBrush(resources, "Launch.StarCross", "#B38A46");
            SetBrush(resources, "Launch.StarTiny", "#8C97A8");
            SetBrush(resources, "Launch.StarMain", "#C47B1A");
            SetBrush(resources, "Launch.RidgeFar", "#98ACC0");
            SetBrush(resources, "Launch.RidgeNear", "#7C90A6");
            SetBrush(resources, "Launch.ActionFg", "#171B21");
            SetBrush(resources, "Launch.ActionBg", "#FFFFFF");
            SetBrush(resources, "Launch.ActionBorder", "#C8D0DC");
            SetBrush(resources, "Launch.ActionHoverBg", "#F0F4F9");
            SetBrush(resources, "Launch.ActionHoverBorder", "#DEC08C");
            SetBrush(resources, "Launch.ActionHoverFg", "#171B21");
            SetBrush(resources, "Launch.ActionPressedBg", "#E5ECF4");
            SetBrush(resources, "Launch.ActionPressedBorder", "#C99A4E");
            SetBrush(resources, "Launch.CancelFg", "#7B4A07");
            SetBrush(resources, "Launch.CancelBg", "#FBF1E0");
            SetBrush(resources, "Launch.CancelBorder", "#DEC08C");
            SetBrush(resources, "Launch.CancelHoverBg", "#F6E5C6");
            SetBrush(resources, "Launch.CancelHoverBorder", "#C99A4E");
            SetBrush(resources, "Launch.CancelHoverFg", "#5F3703");
            SetBrush(resources, "Launch.CancelPressedBg", "#EED6AB");
            SetRadialGradient(resources, "Launch.AmbientGold", new Point(0.84, 0.25), 0.54, 0.62,
                ("#28E09B36", 0), ("#10C98B2E", 0.46), ("#00F3F5F8", 1));
            SetRadialGradient(resources, "Launch.AmbientError", new Point(0.84, 0.25), 0.54, 0.62,
                ("#22B63934", 0), ("#0EB63934", 0.46), ("#00F3F5F8", 1));
            SetRadialGradient(resources, "Launch.AmbientCool", new Point(0.12, 0.92), 0.52, 0.56,
                ("#1C6E8CB0", 0), ("#00F3F5F8", 1));
            SetLinearGradient(resources, "Launch.StepActiveBg", new Point(0, 0), new Point(1, 1),
                ("#FDF6E8", 0), ("#FFFFFF", 1));
            SetLinearGradient(resources, "Launch.StepErrorBg", new Point(0, 0), new Point(1, 1),
                ("#FCECEC", 0), ("#FFFFFF", 1));
            SetLinearGradient(resources, "Launch.BridgeActive", new Point(0, 0), new Point(1, 0),
                ("#DEC08C", 0), ("#C98B2E", 1));
            SetLinearGradient(resources, "Launch.MoonFill", new Point(0, 0), new Point(1, 1),
                ("#F2BD60", 0), ("#D08926", 0.58), ("#9A600D", 1));
        }
    }

    private static void ApplyWallpaperNeutralOverlay(ResourceDictionary r, bool isDark, WallpaperPaletteConfig cfg)
    {
        var h = cfg.AccentHue;
        var tintC = cfg.AdaptAccent ? (isDark ? 0.014 : 0.008) : 0.0;
        var bgSolid = cfg.AdaptAccent
            ? LchColor(isDark ? 0.175 : 0.968, tintC, h)
            : ParseColor(isDark ? "#111315" : "#F3F5F8");
        var surfaceBase = cfg.AdaptAccent
            ? LchColor(isDark ? 0.218 : 0.992, tintC * 0.9, h)
            : ParseColor(isDark ? "#1B1D21" : "#FFFFFF");
        var surface2Base = cfg.AdaptAccent
            ? LchColor(isDark ? 0.258 : 0.946, tintC * 1.1, h)
            : ParseColor(isDark ? "#24262A" : "#EBEEF4");
        var borderBase = cfg.AdaptAccent
            ? LchColor(isDark ? 0.345 : 0.898, tintC * 1.4, h)
            : ParseColor(isDark ? "#3A3D42" : "#DFE4EC");

        SetColorAndBrush(r, "Background", bgSolid);
        SetColorAndBrush(r, "TransparentBackground", WithAlpha(surfaceBase, isDark ? 0.76 : 0.80));
        SetColorAndBrush(r, "HalfWhite", WithAlpha(surface2Base, isDark ? 0.80 : 0.84));
        SetColorAndBrush(r, "SemiWhite", WithAlpha(surface2Base, isDark ? 0.82 : 0.86));
        SetColorAndBrush(r, "White", WithAlpha(surfaceBase, isDark ? 0.78 : 0.82));
        SetColorAndBrush(r, "ToolTip", WithAlpha(surface2Base, 0.94));
        SetColorAndBrush(r, "ControlBorder", WithAlpha(borderBase, isDark ? 0.62 : 0.78));
    }

    private static void ApplyWallpaperAccentOverlay(ResourceDictionary r, bool isDark, WallpaperPaletteConfig cfg)
    {
        if (!cfg.AdaptAccent) return;
        var p = DeriveAccentPalette(isDark, cfg.AccentHue, cfg.AccentChroma);
        SetColorAndBrush(r, "2", p.Color2);
        SetColorAndBrush(r, "3", p.Color3);
        SetColorAndBrush(r, "4", p.Color4);
        SetColorAndBrush(r, "5", p.Color5);
        SetColorAndBrush(r, "6", p.Color6);
        SetColorAndBrush(r, "7", p.Color7);
        SetColorAndBrush(r, "8", p.Color8);
        SetColorAndBrush(r, "Bg0", p.Bg0);
        SetColorAndBrush(r, "Bg1", WithAlpha(p.Surface2, isDark ? 0.80 : 0.84));
    }

    private static void ApplyWallpaperHybridOverlay(ResourceDictionary r, bool isDark, WallpaperPaletteConfig cfg)
    {
        var h = cfg.AccentHue;
        var tintC = cfg.AdaptAccent ? (isDark ? 0.014 : 0.008) : 0.0;
        var bgSolid = cfg.AdaptAccent
            ? LchColor(isDark ? 0.175 : 0.968, tintC, h)
            : ParseColor(isDark ? "#111315" : "#F3F5F8");
        var sidebarBase = cfg.AdaptAccent
            ? LchColor(isDark ? 0.148 : 0.936, tintC * 1.1, h)
            : ParseColor(isDark ? "#0A0B0D" : "#E8ECF2");
        var titlebarBase = cfg.AdaptAccent
            ? LchColor(isDark ? 0.190 : 0.948, tintC, h)
            : ParseColor(isDark ? "#151719" : "#EDF0F5");
        var surfaceBase = cfg.AdaptAccent
            ? LchColor(isDark ? 0.218 : 0.992, tintC * 0.9, h)
            : ParseColor(isDark ? "#1B1D21" : "#FFFFFF");
        var surface2Base = cfg.AdaptAccent
            ? LchColor(isDark ? 0.258 : 0.946, tintC * 1.1, h)
            : ParseColor(isDark ? "#24262A" : "#EBEEF4");
        var browsePanelBase = cfg.AdaptAccent
            ? LchColor(isDark ? 0.222 : 0.992, tintC * 0.9, h)
            : ParseColor(isDark ? "#1C1C1C" : "#FFFFFF");
        var browseRaised2Base = cfg.AdaptAccent
            ? LchColor(isDark ? 0.264 : 0.946, tintC * 1.0, h)
            : ParseColor(isDark ? "#242424" : "#EBEEF4");

        // 保持底层窗体不透明，仅页面画布与结构面半透明透出全局壁纸
        SetBrush(r, "Hybrid.Background", bgSolid);
        SetBrush(r, "Hybrid.PageCanvas", WithAlpha(bgSolid, isDark ? 0.14 : 0.16));
        SetBrush(r, "Hybrid.Sidebar", WithAlpha(sidebarBase, isDark ? 0.74 : 0.78));
        SetBrush(r, "Hybrid.Titlebar", WithAlpha(titlebarBase, isDark ? 0.66 : 0.72));
        SetBrush(r, "Hybrid.Surface", WithAlpha(surfaceBase, isDark ? 0.76 : 0.80));
        SetBrush(r, "Hybrid.Surface2", WithAlpha(surface2Base, isDark ? 0.80 : 0.84));
        SetBrush(r, "Hybrid.SurfaceHover", WithAlpha(surface2Base, isDark ? 0.78 : 0.82));
        SetBrush(r, "Hybrid.SurfaceActive", WithAlpha(surface2Base, isDark ? 0.82 : 0.86));
        SetBrush(r, "Hybrid.ControlBg", WithAlpha(surface2Base, isDark ? 0.78 : 0.82));
        SetBrush(r, "Hybrid.ControlHover", WithAlpha(surface2Base, isDark ? 0.84 : 0.86));
        SetBrush(r, "Hybrid.SelectedBg", WithAlpha(surface2Base, isDark ? 0.82 : 0.86));
        SetBrush(r, "Hybrid.BrowseBg", WithAlpha(bgSolid, isDark ? 0.14 : 0.16));
        SetBrush(r, "Hybrid.BrowsePanel", WithAlpha(browsePanelBase, isDark ? 0.76 : 0.80));
        SetBrush(r, "Hybrid.BrowseBar", WithAlpha(browseRaised2Base, isDark ? 0.78 : 0.82));

        SetBrush(r, "Browse.Canvas", WithAlpha(bgSolid, isDark ? 0.14 : 0.16));
        SetBrush(r, "Browse.Raised", WithAlpha(browsePanelBase, isDark ? 0.76 : 0.80));
        SetBrush(r, "Browse.Raised2", WithAlpha(browseRaised2Base, isDark ? 0.80 : 0.84));
        SetBrush(r, "Browse.FilterBg", WithAlpha(browsePanelBase, isDark ? 0.76 : 0.80));
        SetBrush(r, "Browse.RecBg", WithAlpha(browsePanelBase, isDark ? 0.76 : 0.80));
        SetBrush(r, "Browse.ChipBg", WithAlpha(browseRaised2Base, isDark ? 0.78 : 0.82));
        SetBrush(r, "Browse.CardHoverBg", WithAlpha(browseRaised2Base, isDark ? 0.82 : 0.86));
        SetBrush(r, "Browse.GhostBg", WithAlpha(browseRaised2Base, isDark ? 0.78 : 0.82));
        SetBrush(r, "Browse.InputBg", WithAlpha(isDark ? ParseColor("#101215") : surfaceBase, isDark ? 0.80 : 0.86));
        SetBrush(r, "Browse.PopupBg", WithAlpha(browsePanelBase, 0.94));
        SetBrush(r, "Browse.RecHoverBg", WithAlpha(browseRaised2Base, isDark ? 0.80 : 0.84));

        if (!cfg.AdaptAccent)
        {
            var heroAlpha = isDark ? 0.80 : 0.82;
            SetLinearGradientColors(r, "Dashboard.HeroBg", new Point(0, 0), new Point(1, 1),
                (WithAlpha(ParseColor(isDark ? "#252B2D" : "#E8EEF6"), heroAlpha), 0),
                (WithAlpha(ParseColor(isDark ? "#171B1E" : "#F5F7FA"), heroAlpha), 0.65),
                (WithAlpha(ParseColor(isDark ? "#302A20" : "#F5EEE0"), heroAlpha), 1));
            return;
        }

        var p = DeriveAccentPalette(isDark, h, cfg.AccentChroma);
        SetBrush(r, "Hybrid.Accent", p.Accent);
        SetBrush(r, "Hybrid.AccentHot", p.AccentHot);
        SetBrush(r, "Hybrid.AccentSoft", WithAlpha(p.AccentSoft, isDark ? 0.80 : 0.84));
        SetBrush(r, "Hybrid.AccentSoftStrong", WithAlpha(p.AccentSoftStrong, isDark ? 0.84 : 0.88));
        SetBrush(r, "Hybrid.AccentBorder", p.AccentBorder);
        SetBrush(r, "Hybrid.AccentBorderStrong", p.AccentBorderStrong);
        SetBrush(r, "Hybrid.NavActiveFg", isDark ? p.Accent : ParseColor("#171B21"));
        SetBrush(r, "Hybrid.SelectedBg", WithAlpha(p.SelectedBg, isDark ? 0.82 : 0.86));
        SetBrush(r, "Hybrid.SelectedBorder", p.AccentBorder);
        SetBrush(r, "Hybrid.SelectedText", isDark ? LchColor(0.90, p.Chroma * 0.35, h) : ParseColor("#171B21"));
        SetBrush(r, "Hybrid.SelectedMarker", p.Accent);
        SetBrush(r, "Hybrid.Button", p.Button);
        SetBrush(r, "Hybrid.ButtonHover", p.ButtonHover);
        SetBrush(r, "Hybrid.ButtonInk", p.ButtonInk);
        SetBrush(r, "Hybrid.GearHoverBg", WithAlpha(p.AccentSoft, 0.90));
        SetBrush(r, "Hybrid.ScrollThumbHoverBg", p.AccentBorderStrong);
        SetBrush(r, "Hybrid.ScrollThumbDragBg", p.Accent);
        SetBrush(r, "Hybrid.LogWarn", p.Accent);
        SetBrush(r, "Hybrid.BrowseGold", p.Accent);
        SetBrush(r, "Hybrid.BrowseTabActive", WithAlpha(p.AccentSoft, isDark ? 0.84 : 0.86));

        SetBrush(r, "Browse.Gold", p.Accent);
        SetBrush(r, "Browse.GoldHot", p.AccentHot);
        SetBrush(r, "Browse.GoldDeep", p.Color5);
        SetBrush(r, "Browse.FocusRing", p.Accent);
        SetBrush(r, "Browse.Button", p.Button);
        SetBrush(r, "Browse.ButtonBorder", p.AccentBorderStrong);
        SetBrush(r, "Browse.ButtonHover", p.ButtonHover);
        SetBrush(r, "Browse.ButtonHoverBorder", p.AccentHot);
        SetBrush(r, "Browse.ButtonPressed", p.Color5);
        SetBrush(r, "Browse.ButtonInk", p.ButtonInk);
        SetBrush(r, "Browse.StatusDotLive", p.Accent);
        SetBrush(r, "Browse.BtnHoverBorder", p.AccentBorderStrong);
        SetBrush(r, "Browse.TabActiveBg", WithAlpha(p.AccentSoft, isDark ? 0.84 : 0.88));
        SetBrush(r, "Browse.TabActiveBorder", p.AccentBorder);
        SetBrush(r, "Browse.TabActiveFg", isDark ? LchColor(0.88, p.Chroma * 0.45, h) : ParseColor("#171B21"));
        SetBrush(r, "Browse.ChipCheckedBg", WithAlpha(p.AccentSoft, isDark ? 0.84 : 0.88));
        SetBrush(r, "Browse.ChipCheckedBorder", p.Accent);
        SetBrush(r, "Browse.PopupItemCheckedBg", WithAlpha(p.AccentSoft, 0.92));
        SetBrush(r, "Browse.PopupItemCheckedFg", isDark ? p.Accent : ParseColor("#171B21"));
        SetBrush(r, "Browse.CardHoverBorder", p.AccentBorderStrong);
        SetBrush(r, "Browse.CardHoverRing", WithAlpha(p.Accent, 0.22));
        SetBrush(r, "Browse.BadgeGoldBg", WithAlpha(p.AccentSoft, isDark ? 0.86 : 0.90));
        SetBrush(r, "Browse.BadgeGoldBorder", p.AccentBorder);
        SetBrush(r, "Browse.BadgeGoldFg", isDark ? LchColor(0.90, p.Chroma * 0.35, h) : p.AccentHot);
        SetBrush(r, "Browse.PillUpdateBorder", p.AccentBorder);
        SetBrush(r, "Browse.PillUpdateFg", p.Accent);
        SetBrush(r, "Browse.RecSelectedBorder", WithAlpha(p.Accent, 0.48));
        SetBrush(r, "Browse.RecSelectedThumbBorder", WithAlpha(p.Accent, 0.40));
        SetBrush(r, "Browse.RecSelectedTitle", isDark ? LchColor(0.90, p.Chroma * 0.35, h) : ParseColor("#171B21"));
        SetLinearGradientColors(r, "Browse.RecSelectedBg", new Point(0, 0), new Point(1, 0),
            (WithAlpha(p.Accent, isDark ? 0.16 : 0.14), 0),
            (WithAlpha(p.Accent, 0.06), 0.55),
            (WithAlpha(browseRaised2Base, isDark ? 0.82 : 0.86), 1));
        SetLinearGradientColors(r, "Browse.RecSelectedMarker", new Point(0, 0), new Point(0, 1),
            (p.Accent, 0), (p.Accent, 1));
        SetBrush(r, "Browse.SponsorOfferBg", WithAlpha(p.AccentSoft, isDark ? 0.88 : 0.92));
        SetBrush(r, "Browse.SponsorOfferBorder", p.AccentBorder);
        SetBrush(r, "Browse.SponsorOfferMain", p.Accent);
        SetBrush(r, "Browse.SponsorOfferSub", p.AccentHot);
        SetBrush(r, "Browse.UrlWarn", p.Accent);

        SetBrush(r, "Dashboard.ButtonPressedBg", WithAlpha(p.AccentSoft, 0.88));
        SetBrush(r, "Dashboard.FilterSelectedBg", WithAlpha(p.AccentSoft, 0.88));
        SetBrush(r, "Dashboard.EditBarBg", WithAlpha(p.AccentSoftStrong, 0.88));
        SetBrush(r, "Dashboard.HeroBorder", p.AccentBorder);
        SetBrush(r, "Dashboard.HeroKicker", p.Accent);
        SetLinearGradientColors(r, "Dashboard.HeroBg", new Point(0, 0), new Point(1, 1),
            (WithAlpha(LchColor(isDark ? 0.25 : 0.94, p.Chroma * 0.22, h), isDark ? 0.80 : 0.82), 0),
            (WithAlpha(surfaceBase, isDark ? 0.78 : 0.80), 0.62),
            (WithAlpha(LchColor(isDark ? 0.27 : 0.93, p.Chroma * 0.30, h), isDark ? 0.82 : 0.84), 1));
        SetBrush(r, "LaunchDock.Border", p.AccentBorder);
    }

    private readonly record struct DerivedAccentPalette(
        double Chroma,
        Color Surface2,
        Color Accent,
        Color AccentHot,
        Color AccentSoft,
        Color AccentSoftStrong,
        Color AccentBorder,
        Color AccentBorderStrong,
        Color SelectedBg,
        Color Button,
        Color ButtonHover,
        Color ButtonInk,
        Color Color2,
        Color Color3,
        Color Color4,
        Color Color5,
        Color Color6,
        Color Color7,
        Color Color8,
        Color Bg0);

    private static DerivedAccentPalette DeriveAccentPalette(bool isDark, double hue, double chroma)
    {
        var c = Math.Clamp(chroma, 0.08, 0.16);
        var darkInk = ParseColor("#14161A");
        var lightInk = ParseColor("#F7F8FA");
        var refSurface = isDark ? LchColor(0.22, 0.012, hue) : LchColor(0.99, 0.008, hue);

        if (isDark)
        {
            var accent = EnsureContrast(0.78, c, hue, refSurface, 4.5, lighten: true);
            var accentHot = EnsureContrast(0.86, c * 0.85, hue, refSurface, 4.5, lighten: true);
            var button = LchColor(0.75, c, hue);
            var buttonHover = LchColor(0.82, c * 0.9, hue);
            var buttonInk = PickHighContrastInk(button, darkInk, lightInk);
            var surface2 = LchColor(0.258, 0.015, hue);
            var soft = LchColor(0.26, c * 0.32, hue);
            var softStrong = LchColor(0.24, c * 0.42, hue);
            var border = LchColor(0.40, c * 0.45, hue);
            var borderStrong = LchColor(0.52, c * 0.55, hue);
            var selectedBg = LchColor(0.25, c * 0.25, hue);
            return new DerivedAccentPalette(
                Chroma: c,
                Surface2: surface2,
                Accent: accent,
                AccentHot: accentHot,
                AccentSoft: soft,
                AccentSoftStrong: softStrong,
                AccentBorder: border,
                AccentBorderStrong: borderStrong,
                SelectedBg: selectedBg,
                Button: button,
                ButtonHover: buttonHover,
                ButtonInk: buttonInk,
                Color2: EnsureContrast(0.72, c * 0.92, hue, refSurface, 4.5, lighten: true),
                Color3: accent,
                Color4: accentHot,
                Color5: LchColor(0.58, c * 0.82, hue),
                Color6: LchColor(0.38, c * 0.48, hue),
                Color7: LchColor(0.29, c * 0.32, hue),
                Color8: LchColor(0.22, c * 0.20, hue),
                Bg0: LchColor(0.54, c * 0.65, hue));
        }
        else
        {
            var accent = EnsureContrast(0.46, c, hue, refSurface, 4.5, lighten: false);
            var accentHot = EnsureContrast(0.39, c * 1.05, hue, refSurface, 4.5, lighten: false);
            var button = LchColor(0.66, c, hue);
            var buttonHover = LchColor(0.59, c * 1.02, hue);
            var buttonInk = PickHighContrastInk(button, darkInk, lightInk);
            var surface2 = LchColor(0.946, 0.010, hue);
            var soft = LchColor(0.94, c * 0.26, hue);
            var softStrong = LchColor(0.97, c * 0.16, hue);
            var border = LchColor(0.80, c * 0.42, hue);
            var borderStrong = LchColor(0.68, c * 0.56, hue);
            var selectedBg = LchColor(0.96, c * 0.20, hue);
            return new DerivedAccentPalette(
                Chroma: c,
                Surface2: surface2,
                Accent: accent,
                AccentHot: accentHot,
                AccentSoft: soft,
                AccentSoftStrong: softStrong,
                AccentBorder: border,
                AccentBorderStrong: borderStrong,
                SelectedBg: selectedBg,
                Button: button,
                ButtonHover: buttonHover,
                ButtonInk: buttonInk,
                Color2: accent,
                Color3: accentHot,
                Color4: LchColor(0.55, c * 0.90, hue),
                Color5: LchColor(0.68, c * 0.68, hue),
                Color6: LchColor(0.88, c * 0.36, hue),
                Color7: soft,
                Color8: softStrong,
                Bg0: LchColor(0.64, c * 0.60, hue));
        }
    }

    private static Color EnsureContrast(double startL, double chroma, double hue, Color background, double minRatio, bool lighten)
    {
        var l = startL;
        var candidate = LchColor(l, chroma, hue);
        for (var i = 0; i < 24; i++)
        {
            if (WallpaperThemeAnalyzer.GetContrastRatio(candidate, background) >= minRatio)
                return candidate;
            l = lighten ? Math.Min(0.97, l + 0.025) : Math.Max(0.18, l - 0.025);
            candidate = LchColor(l, chroma, hue);
        }
        return candidate;
    }

    private static Color PickHighContrastInk(Color background, Color darkInk, Color lightInk)
        => WallpaperThemeAnalyzer.GetContrastRatio(background, darkInk) >= WallpaperThemeAnalyzer.GetContrastRatio(background, lightInk)
            ? darkInk
            : lightInk;

    private static Color LchColor(double l, double c, double h, double alpha = 1.0)
    {
        var lab = LabColor.FromLch(Math.Clamp(l, 0, 1), Math.Max(0, c), h, Math.Clamp(alpha, 0, 1));
        var (a, r, g, b) = lab.ToScRgb();
        return Color.FromScRgb(a, Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
    }

    private static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color WithAlpha(Color color, double alpha)
        => Color.FromArgb((byte)Math.Clamp(Math.Round(alpha * 255.0), 0, 255), color.R, color.G, color.B);

    private static void SetColorAndBrush(ResourceDictionary resources, string suffix, Color color)
    {
        var colorKey = "ColorObject" + suffix;
        var brushKey = "ColorBrush" + suffix;
        if (!resources.Contains(colorKey) || resources[colorKey] is not Color existingColor || existingColor != color)
            resources[colorKey] = color;
        if (resources.Contains(brushKey) && resources[brushKey] is SolidColorBrush existingBrush && existingBrush.Color == color)
            return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[brushKey] = brush;
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        if (resources.Contains(key) && resources[key] is SolidColorBrush existing && existing.Color == color)
            return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static void SetLinearGradientColors(ResourceDictionary resources, string key, Point start, Point end, params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        foreach (var (color, offset) in stops)
            brush.GradientStops.Add(new GradientStop(color, offset));
        brush.Freeze();
        resources[key] = brush;
    }

    private static void SyncRegisteredHybridDictionaries(bool isDark)
    {
        for (var i = HybridDictionaries.Count - 1; i >= 0; i--)
        {
            if (HybridDictionaries[i].TryGetTarget(out var target)) ApplyHybrid(target, isDark);
            else HybridDictionaries.RemoveAt(i);
        }
    }

    private static void SetColorAndBrush(ResourceDictionary resources, string suffix, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var colorKey = "ColorObject" + suffix;
        var brushKey = "ColorBrush" + suffix;
        if (!resources.Contains(colorKey) || resources[colorKey] is not Color existingColor || existingColor != color)
            resources[colorKey] = color;
        if (resources.Contains(brushKey) && resources[brushKey] is SolidColorBrush existingBrush && existingBrush.Color == color)
            return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[brushKey] = brush;
    }

    private static void SetColor(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        if (!resources.Contains(key) || resources[key] is not Color existing || existing != color)
            resources[key] = color;
    }

    private static void ApplyBrowseTokensDark(ResourceDictionary r)
    {
        SetBrush(r, "Browse.Canvas", "#141414");
        SetBrush(r, "Browse.Raised", "#1C1C1C");
        SetBrush(r, "Browse.Raised2", "#242424");
        SetBrush(r, "Browse.InputBg", "#101010");
        SetBrush(r, "Browse.FilterBg", "#171717");
        SetBrush(r, "Browse.Line", "#2E2E2E");
        SetBrush(r, "Browse.LineStrong", "#3A3A3A");
        SetBrush(r, "Browse.Ink", "#F3F1EC");
        SetBrush(r, "Browse.InkSoft", "#D4CDC3");
        SetBrush(r, "Browse.InkMeta", "#E6DFD6");
        SetBrush(r, "Browse.Muted", "#A39E96");
        SetBrush(r, "Browse.Faint", "#7D7872");
        SetBrush(r, "Browse.Placeholder", "#6F6A64");
        SetBrush(r, "Browse.Gold", "#E0A24A");
        SetBrush(r, "Browse.GoldHot", "#F0B15A");
        SetBrush(r, "Browse.GoldDeep", "#D0892E");
        SetBrush(r, "Browse.FocusRing", "#F3D7A2");
        SetBrush(r, "Browse.Button", "#E39B3A");
        SetBrush(r, "Browse.ButtonBorder", "#F0C27A");
        SetBrush(r, "Browse.ButtonHover", "#F0B15A");
        SetBrush(r, "Browse.ButtonHoverBorder", "#FFE1AE");
        SetBrush(r, "Browse.ButtonPressed", "#D0892E");
        SetBrush(r, "Browse.ButtonInk", "#1B140C");
        SetBrush(r, "Browse.GhostBg", "#201E1C");
        SetBrush(r, "Browse.BtnHoverBg", "#2C2824");
        SetBrush(r, "Browse.BtnHoverBorder", "#6A5434");
        SetBrush(r, "Browse.CancelBg", "#241816");
        SetBrush(r, "Browse.CancelHoverBg", "#3A241E");
        SetBrush(r, "Browse.CancelBorder", "#A86858");
        SetBrush(r, "Browse.Danger", "#E7B1A6");
        SetBrush(r, "Browse.Ok", "#B7C3A4");
        SetBrush(r, "Browse.StatusDotLive", "#E0A24A");
        SetBrush(r, "Browse.StatusDotBusy", "#A89878");
        SetBrush(r, "Browse.StatusDotOffline", "#6A645C");
        SetColor(r, "Browse.ShadowColor", "#000000");

        SetBrush(r, "Browse.TabActiveBg", "#392C1B");
        SetBrush(r, "Browse.TabActiveBorder", "#75552D");
        SetBrush(r, "Browse.TabActiveFg", "#F5C987");
        SetBrush(r, "Browse.TabHoverBg", "#2C2824");
        SetBrush(r, "Browse.ChipBg", "#171717");
        SetBrush(r, "Browse.ChipBorder", "#2E2E2E");
        SetBrush(r, "Browse.CheckBorder", "#66615B");
        SetBrush(r, "Browse.CheckTick", "#1B140C");
        SetBrush(r, "Browse.ChipCheckedBg", "#30281B");
        SetBrush(r, "Browse.ChipCheckedBorder", "#E0A24A");
        SetBrush(r, "Browse.PopupBg", "#1A1A1A");
        SetBrush(r, "Browse.PopupBorder", "#3A342D");
        SetBrush(r, "Browse.PopupItemHoverBg", "#2A241C");
        SetBrush(r, "Browse.PopupItemCheckedBg", "#30281B");
        SetBrush(r, "Browse.PopupItemCheckedFg", "#F5C987");
        SetBrush(r, "Browse.CardHoverBg", "#201D19");
        SetBrush(r, "Browse.CardHoverBorder", "#6A5434");
        SetBrush(r, "Browse.CardHoverRing", "#28E0A24A");
        SetBrush(r, "Browse.ThumbBorder", "#14FFFFFF");
        SetLinearGradient(r, "Browse.CardArtBg", new Point(0.2, 0), new Point(0.8, 1), ("#3A332C", 0), ("#221E1A", 0.65));
        SetBrush(r, "Browse.ArtStripeColor", "#10FFFFFF");
        SetTileLineBrush(r, "Browse.ArtStripeBrush", 9, new Rect(8, 0, 1, 9), "#10FFFFFF");
        SetBrush(r, "Browse.BadgeGoldBg", "#3A2E1C");
        SetBrush(r, "Browse.BadgeGoldBorder", "#6A5434");
        SetBrush(r, "Browse.BadgeGoldFg", "#F0D7AD");
        SetBrush(r, "Browse.BadgeCatalogBg", "#2A2A2A");
        SetBrush(r, "Browse.BadgeCatalogFg", "#D9D0C4");
        SetBrush(r, "Browse.PillBg", "#1A1A1A");
        SetBrush(r, "Browse.PillUpdateBg", "#1A1A1A");
        SetBrush(r, "Browse.PillUpdateBorder", "#6A5434");
        SetBrush(r, "Browse.PillUpdateFg", "#F0D7AD");
        SetBrush(r, "Browse.PillInstalledBg", "#1A1A1A");
        SetBrush(r, "Browse.PillInstalledBorder", "#4D5644");
        SetBrush(r, "Browse.PillInstalledFg", "#B7C3A4");
        SetBrush(r, "Browse.SkeletonBg", "#262626");
        SetBrush(r, "Browse.SkeletonShimmer", "#32302C");

        SetBrush(r, "Browse.HeroBase", "#171513");
        SetBrush(r, "Browse.HeroBorder", "#2A2724");
        SetLinearGradient(r, "Browse.HeroSky", new Point(0.13, 0), new Point(0.87, 1),
            ("#2A261F", 0), ("#1B1815", 0.46), ("#12100E", 1));
        SetLinearGradient(r, "Browse.HeroBottomFade", new Point(0, 0), new Point(0, 1),
            ("#00100E0C", 0.62), ("#FF100E0C", 1));
        SetBrush(r, "Browse.HeroGridV", "#08FFFFFF");
        SetBrush(r, "Browse.HeroGridH", "#05FFFFFF");
        SetTileLineBrush(r, "Browse.HeroGridVBrush", 23, new Rect(22, 0, 1, 23), "#08FFFFFF");
        SetTileLineBrush(r, "Browse.HeroGridHBrush", 23, new Rect(0, 22, 23, 1), "#05FFFFFF");
        SetBrush(r, "Browse.HeroRidgeFar", "#474A4036");
        SetBrush(r, "Browse.HeroRidgeMid", "#8C3A332C");
        SetBrush(r, "Browse.HeroRidgeNear", "#FF221E1A");
        SetBrush(r, "Browse.HeroPath", "#386B5438");
        SetBrush(r, "Browse.HeroBlockMain", "#476D5B42");
        SetBrush(r, "Browse.HeroBlockSub1", "#475C4C38");
        SetBrush(r, "Browse.HeroBlockSub2", "#474E4030");
        SetLinearGradient(r, "Browse.HeroScrim", new Point(0, 0), new Point(1, 0),
            ("#F2141414", 0), ("#C4141414", 0.46), ("#66141414", 1));
        SetLinearGradient(r, "Browse.HeroRemoteScrim", new Point(0, 0), new Point(1, 0),
            ("#FA141414", 0), ("#DD141414", 0.48), ("#40141414", 1));

        SetBrush(r, "Browse.RecBg", "#171717");
        SetBrush(r, "Browse.RecBorder", "#252525");
        SetBrush(r, "Browse.RecHoverBg", "#201F1D");
        SetBrush(r, "Browse.RecHoverBorder", "#38332C");
        SetLinearGradient(r, "Browse.RecSelectedBg", new Point(0, 0), new Point(1, 0),
            ("#1FE0A24A", 0), ("#0AE0A24A", 0.55), ("#B8222222", 1));
        SetBrush(r, "Browse.RecSelectedBorder", "#61E0A24A");
        SetLinearGradient(r, "Browse.RecSelectedMarker", new Point(0, 0), new Point(0, 1),
            ("#E0A24A", 0), ("#E0A24A", 1));
        SetBrush(r, "Browse.RecSelectedThumbBorder", "#57E0A24A");
        SetBrush(r, "Browse.RecSelectedBottomEdge", "#14FFE8BA");
        SetBrush(r, "Browse.RecSelectedTitle", "#F3DDB4");
        SetBrush(r, "Browse.RecSelectedSub", "#B7AE9F");

        SetRadialGradient(r, "Browse.SponsorGlow", new Point(0, 0), 1.20, 1.60,
            ("#FF2A2116", 0), ("#002A2116", 0.58));
        SetBrush(r, "Browse.SponsorHoverBg", "#211E1A");
        SetBrush(r, "Browse.SponsorOfferBg", "#392C1B");
        SetBrush(r, "Browse.SponsorOfferBorder", "#75552D");
        SetBrush(r, "Browse.SponsorOfferMain", "#F5C987");
        SetBrush(r, "Browse.SponsorOfferSub", "#D9B47A");
        SetBrush(r, "Browse.SponsorDotsPlate", "#AD101010");
        SetBrush(r, "Browse.SponsorDotsBorder", "#00000000");
        SetBrush(r, "Browse.SponsorDotIdle", "#61F3F1EC");
        SetBrush(r, "Browse.SponsorDotHover", "#B8F3F1EC");
        SetBrush(r, "Browse.NoticeText", "#D9D0C4");
        SetBrush(r, "Browse.UrlWarn", "#E6C48A");
        SetBrush(r, "Browse.WaitTrack", "#3A342C");
    }

    private static void ApplyBrowseTokensLight(ResourceDictionary r)
    {
        SetBrush(r, "Browse.Canvas", "#F3F5F8");
        SetBrush(r, "Browse.Raised", "#FFFFFF");
        SetBrush(r, "Browse.Raised2", "#EBEEF4");
        SetBrush(r, "Browse.InputBg", "#FFFFFF");
        SetBrush(r, "Browse.FilterBg", "#FFFFFF");
        SetBrush(r, "Browse.Line", "#DFE4EC");
        SetBrush(r, "Browse.LineStrong", "#C8D0DC");
        SetBrush(r, "Browse.Ink", "#171B21");
        SetBrush(r, "Browse.InkSoft", "#39414E");
        SetBrush(r, "Browse.InkMeta", "#262E3A");
        SetBrush(r, "Browse.Muted", "#505865");
        SetBrush(r, "Browse.Faint", "#666F7D");
        SetBrush(r, "Browse.Placeholder", "#7D8694");
        SetBrush(r, "Browse.Gold", "#9A600D");
        SetBrush(r, "Browse.GoldHot", "#7B4A07");
        SetBrush(r, "Browse.GoldDeep", "#C98B2E");
        SetBrush(r, "Browse.FocusRing", "#C98B2E");
        SetBrush(r, "Browse.Button", "#E09B36");
        SetBrush(r, "Browse.ButtonBorder", "#CE8823");
        SetBrush(r, "Browse.ButtonHover", "#CE8823");
        SetBrush(r, "Browse.ButtonHoverBorder", "#B47214");
        SetBrush(r, "Browse.ButtonPressed", "#BA781A");
        SetBrush(r, "Browse.ButtonInk", "#1A140B");
        SetBrush(r, "Browse.GhostBg", "#FFFFFF");
        SetBrush(r, "Browse.BtnHoverBg", "#E8EDF5");
        SetBrush(r, "Browse.BtnHoverBorder", "#C99A4E");
        SetBrush(r, "Browse.CancelBg", "#FCECEC");
        SetBrush(r, "Browse.CancelHoverBg", "#F8D8D6");
        SetBrush(r, "Browse.CancelBorder", "#E2A19D");
        SetBrush(r, "Browse.Danger", "#B63934");
        SetBrush(r, "Browse.Ok", "#2F6B48");
        SetBrush(r, "Browse.StatusDotLive", "#9A600D");
        SetBrush(r, "Browse.StatusDotBusy", "#C99A4E");
        SetBrush(r, "Browse.StatusDotOffline", "#8C97A8");
        SetColor(r, "Browse.ShadowColor", "#171B21");

        SetBrush(r, "Browse.TabActiveBg", "#FFFFFF");
        SetBrush(r, "Browse.TabActiveBorder", "#CFD7E4");
        SetBrush(r, "Browse.TabActiveFg", "#171B21");
        SetBrush(r, "Browse.TabHoverBg", "#EEF2F8");
        SetBrush(r, "Browse.ChipBg", "#F6F8FB");
        SetBrush(r, "Browse.ChipBorder", "#DFE4EC");
        SetBrush(r, "Browse.CheckBorder", "#9AA4B2");
        SetBrush(r, "Browse.CheckTick", "#FFFFFF");
        SetBrush(r, "Browse.ChipCheckedBg", "#FFFFFF");
        SetBrush(r, "Browse.ChipCheckedBorder", "#D6A456");
        SetBrush(r, "Browse.PopupBg", "#FFFFFF");
        SetBrush(r, "Browse.PopupBorder", "#C8D0DC");
        SetBrush(r, "Browse.PopupItemHoverBg", "#EFF3F8");
        SetBrush(r, "Browse.PopupItemCheckedBg", "#EDF1F7");
        SetBrush(r, "Browse.PopupItemCheckedFg", "#171B21");
        SetBrush(r, "Browse.CardHoverBg", "#FFFFFF");
        SetBrush(r, "Browse.CardHoverBorder", "#D4B178");
        SetBrush(r, "Browse.CardHoverRing", "#38D4B178");
        SetBrush(r, "Browse.ThumbBorder", "#14171B21");
        SetLinearGradient(r, "Browse.CardArtBg", new Point(0.2, 0), new Point(0.8, 1), ("#E8ECF2", 0), ("#F4F6FA", 0.65));
        SetBrush(r, "Browse.ArtStripeColor", "#08171B21");
        SetTileLineBrush(r, "Browse.ArtStripeBrush", 9, new Rect(8, 0, 1, 9), "#08171B21");
        SetBrush(r, "Browse.BadgeGoldBg", "#FBF1E0");
        SetBrush(r, "Browse.BadgeGoldBorder", "#DEC08C");
        SetBrush(r, "Browse.BadgeGoldFg", "#7B4A07");
        SetBrush(r, "Browse.BadgeCatalogBg", "#EBEEF4");
        SetBrush(r, "Browse.BadgeCatalogFg", "#3D4552");
        SetBrush(r, "Browse.PillBg", "#F4F6FA");
        SetBrush(r, "Browse.PillUpdateBg", "#FBF1E0");
        SetBrush(r, "Browse.PillUpdateBorder", "#DEC08C");
        SetBrush(r, "Browse.PillUpdateFg", "#9A600D");
        SetBrush(r, "Browse.PillInstalledBg", "#E7F4EC");
        SetBrush(r, "Browse.PillInstalledBorder", "#B4D9C2");
        SetBrush(r, "Browse.PillInstalledFg", "#2F6B48");
        SetBrush(r, "Browse.SkeletonBg", "#E6EBF2");
        SetBrush(r, "Browse.SkeletonShimmer", "#F2F5FA");

        SetBrush(r, "Browse.HeroBase", "#EDF1F6");
        SetBrush(r, "Browse.HeroBorder", "#DFE4EC");
        SetLinearGradient(r, "Browse.HeroSky", new Point(0.13, 0), new Point(0.87, 1),
            ("#E8EEF6", 0), ("#F4F6FA", 0.48), ("#F3EEE4", 1));
        SetLinearGradient(r, "Browse.HeroBottomFade", new Point(0, 0), new Point(0, 1),
            ("#00E8EDF4", 0.62), ("#FFE8EDF4", 1));
        SetBrush(r, "Browse.HeroGridV", "#08171B21");
        SetBrush(r, "Browse.HeroGridH", "#06171B21");
        SetTileLineBrush(r, "Browse.HeroGridVBrush", 23, new Rect(22, 0, 1, 23), "#08171B21");
        SetTileLineBrush(r, "Browse.HeroGridHBrush", 23, new Rect(0, 22, 23, 1), "#06171B21");
        SetBrush(r, "Browse.HeroRidgeFar", "#3896AABF");
        SetBrush(r, "Browse.HeroRidgeMid", "#477E92A8");
        SetBrush(r, "Browse.HeroRidgeNear", "#4D677B92");
        SetBrush(r, "Browse.HeroPath", "#38C99A4E");
        SetBrush(r, "Browse.HeroBlockMain", "#40B59564");
        SetBrush(r, "Browse.HeroBlockSub1", "#409D8259");
        SetBrush(r, "Browse.HeroBlockSub2", "#408E7550");
        SetLinearGradient(r, "Browse.HeroScrim", new Point(0, 0), new Point(1, 0),
            ("#F2F3F5F8", 0), ("#D1F3F5F8", 0.48), ("#57F3F5F8", 1));
        SetLinearGradient(r, "Browse.HeroRemoteScrim", new Point(0, 0), new Point(1, 0),
            ("#F5FFFFFF", 0), ("#DBFFFFFF", 0.50), ("#47FFFFFF", 1));

        SetBrush(r, "Browse.RecBg", "#F6F8FB");
        SetBrush(r, "Browse.RecBorder", "#E4E9F1");
        SetBrush(r, "Browse.RecHoverBg", "#EEF2F8");
        SetBrush(r, "Browse.RecHoverBorder", "#CFD7E4");
        SetBrush(r, "Browse.RecSelectedBg", "#FFFFFF");
        SetBrush(r, "Browse.RecSelectedBorder", "#CFD7E4");
        SetLinearGradient(r, "Browse.RecSelectedMarker", new Point(0, 0), new Point(0, 1),
            ("#E5A33D", 0), ("#C68422", 1));
        SetBrush(r, "Browse.RecSelectedThumbBorder", "#1F171B21");
        SetBrush(r, "Browse.RecSelectedBottomEdge", "#18171B21");
        SetBrush(r, "Browse.RecSelectedTitle", "#171B21");
        SetBrush(r, "Browse.RecSelectedSub", "#5A6372");

        SetRadialGradient(r, "Browse.SponsorGlow", new Point(0, 0), 1.20, 1.60,
            ("#FFFBF1E0", 0), ("#00FBF1E0", 0.58));
        SetBrush(r, "Browse.SponsorHoverBg", "#FCFDFE");
        SetBrush(r, "Browse.SponsorOfferBg", "#FBF1E0");
        SetBrush(r, "Browse.SponsorOfferBorder", "#DEC08C");
        SetBrush(r, "Browse.SponsorOfferMain", "#7B4A07");
        SetBrush(r, "Browse.SponsorOfferSub", "#9A600D");
        SetBrush(r, "Browse.SponsorDotsPlate", "#D1FFFFFF");
        SetBrush(r, "Browse.SponsorDotsBorder", "#D9C8D0DC");
        SetBrush(r, "Browse.SponsorDotIdle", "#47171B21");
        SetBrush(r, "Browse.SponsorDotHover", "#8C171B21");
        SetBrush(r, "Browse.NoticeText", "#2B3340");
        SetBrush(r, "Browse.UrlWarn", "#9A600D");
        SetBrush(r, "Browse.WaitTrack", "#DFE4EC");
    }

    private static void SetTileLineBrush(ResourceDictionary resources, string key, double tileSize, Rect lineRect, string hex)
    {
        var fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        fill.Freeze();
        var drawing = new GeometryDrawing(fill, null, new RectangleGeometry(lineRect));
        drawing.Freeze();
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, tileSize, tileSize),
            ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        resources[key] = brush;
    }

    private static void SetBrush(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        if (resources.Contains(key) && resources[key] is SolidColorBrush existing && existing.Color == color)
            return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static void SetLinearGradient(ResourceDictionary resources, string key, Point start, Point end, params (string Hex, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        foreach (var (hex, offset) in stops)
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(hex), offset));
        brush.Freeze();
        resources[key] = brush;
    }

    private static void SetRadialGradient(ResourceDictionary resources, string key, Point center, double radiusX, double radiusY, params (string Hex, double Offset)[] stops)
    {
        var brush = new RadialGradientBrush { Center = center, GradientOrigin = center, RadiusX = radiusX, RadiusY = radiusY };
        foreach (var (hex, offset) in stops)
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(hex), offset));
        brush.Freeze();
        resources[key] = brush;
    }
}
