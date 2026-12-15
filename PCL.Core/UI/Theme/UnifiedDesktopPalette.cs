using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace PCL.Core.UI.Theme;

/// <summary>Shared charcoal/gold (dark) and frost-moon (light) palette for the native launcher and hybrid shell.</summary>
public static class UnifiedDesktopPalette
{
    private static readonly List<WeakReference<ResourceDictionary>> HybridDictionaries = [];

    /// <summary>默认为深色模式，保证独立冒烟测试与未初始化态维持原外观。</summary>
    public static bool CurrentIsDarkMode { get; private set; } = true;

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
        ApplyHybrid(resources, isDark);
        SyncRegisteredHybridDictionaries(isDark);
    }

    public static void ApplyHybrid(ResourceDictionary resources, bool isDark)
    {
        if (isDark)
        {
            SetBrush(resources, "Hybrid.Background", "#111315");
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
