using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using PCL;

internal static class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _checks;

    [STAThread]
    public static int Main(string[] args)
    {
        var output = Path.GetFullPath(args.Length > 0
            ? args[0]
            : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Plain Craft Launcher 2", "bin", "Release", "net10.0-windows", "win-x64"));
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.Combine(output, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };

        try
        {
            Run();
            Console.WriteLine($"HOVER_MARQUEE_UI_PASS: {_checks} checks");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new Exception(message);
    }

    private static T Field<T>(object obj, string name) =>
        (T)obj.GetType().GetField(name, Private)!.GetValue(obj)!;

    private static bool IsOverflowing(HoverMarqueeText control) =>
        (bool)typeof(HoverMarqueeText).GetProperty("IsOverflowing", Private)!.GetValue(control)!;

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static Window CreateHostWindow(bool useLayoutRounding, TextFormattingMode formattingMode)
    {
        var win = new Window
        {
            Width = 360,
            Height = 480,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            UseLayoutRounding = useLayoutRounding
        };
        TextOptions.SetTextFormattingMode(win, formattingMode);
        return win;
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindAll<T>(child)) yield return nested;
        }
    }

    private static void SetupAppResources()
    {
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var fontUri = new Uri("pack://application:,,,/Plain Craft Launcher 2;component/");
        var launchFont = new FontFamily(fontUri, "Resources/#PCL English, Microsoft YaHei UI, Segoe UI");
        app.Resources["LaunchFontFamily"] = launchFont;
        app.Resources["ColorBrush1"] = new SolidColorBrush(Color.FromRgb(236, 237, 239));

        var tbStyle = new Style(typeof(TextBlock));
        tbStyle.Setters.Add(new Setter(FrameworkElement.OverridesDefaultStyleProperty, true));
        tbStyle.Setters.Add(new Setter(UIElement.SnapsToDevicePixelsProperty, true));
        tbStyle.Setters.Add(new Setter(TextBlock.FontSizeProperty, 13.0));
        tbStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("ColorBrush1")));
        tbStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        tbStyle.Setters.Add(new Setter(TextBlock.FontFamilyProperty, new DynamicResourceExtension("LaunchFontFamily")));
        app.Resources[typeof(TextBlock)] = tbStyle;
    }

    private static void Run()
    {
        SetupAppResources();

        TestCriticalTruncation127px();
        TestSubPixelRoundingEdge();
        TestShortTextNoFalseScroll();
        TestActiveBeforeLoaded();
        TestVisibleToggleWhileActive();
        TestDelayStartSmoothRewindAndReenter();
        TestHybridSidebarAndRefreshActivity();
    }

    private static void TestCriticalTruncation127px()
    {
        const string desc = "正式版 1.20.1, Forge 47.4.16";
        foreach (var rounding in new[] { false, true })
        foreach (var mode in new[] { TextFormattingMode.Ideal, TextFormattingMode.Display })
        {
            var win = CreateHostWindow(rounding, mode);
            var panel = new StackPanel { Width = 127, HorizontalAlignment = HorizontalAlignment.Left };
            var marquee = new HoverMarqueeText { Text = desc, FontSize = 10 };
            panel.Children.Add(marquee);
            win.Content = panel;
            win.Show();
            Pump(60);

            var full = Field<double>(marquee, "_fullTextWidth");
            var vp = Field<double>(marquee, "_viewportWidth");
            Check(IsOverflowing(marquee),
                $"Expected critical overflow at 127px (rounding={rounding}, mode={mode}): full={full:F3}, vp={vp:F3}");

            marquee.IsActive = true;
            Pump(120);
            Check(!Field<bool>(marquee, "_isMarqueeMode"),
                $"Marquee must honor 350ms hover delay (rounding={rounding}, mode={mode})");

            Pump(650);
            var tb = Field<TextBlock>(marquee, "_textBlock");
            var translate = Field<TranslateTransform>(marquee, "_translate");
            Check(Field<bool>(marquee, "_isMarqueeMode"),
                $"Marquee must enter marquee mode after delay (rounding={rounding}, mode={mode})");
            Check(tb.TextTrimming == TextTrimming.None,
                $"TextTrimming must switch to None while scrolling (rounding={rounding}, mode={mode})");
            Check(translate.X < -0.5,
                $"TranslateTransform.X must animate leftward (rounding={rounding}, mode={mode}), got {translate.X:F3}");

            win.Close();
        }
    }

    private static void TestSubPixelRoundingEdge()
    {
        // 制造仅超出 ~0.27px 且在 UseLayoutRounding=True 下 DesiredSize 会被向下舍入为整数的极端临界宽度
        const string desc = "正式版 1.20.1, Forge 47.4.16";
        var win = CreateHostWindow(useLayoutRounding: true, TextFormattingMode.Ideal);
        var panel = new StackPanel { Width = 128, HorizontalAlignment = HorizontalAlignment.Left };
        var marquee = new HoverMarqueeText { Text = desc, FontSize = 10 };
        panel.Children.Add(marquee);
        win.Content = panel;
        win.Show();
        Pump(60);

        var full = Field<double>(marquee, "_fullTextWidth");
        var vp = Field<double>(marquee, "_viewportWidth");
        Check(full > vp + 0.05 && IsOverflowing(marquee),
            $"Sub-pixel overflow (~0.27px) under UseLayoutRounding=True must still be detected: full={full:F3}, vp={vp:F3}");

        marquee.IsActive = true;
        Pump(750);
        Check(Field<bool>(marquee, "_isMarqueeMode") && Field<TranslateTransform>(marquee, "_translate").X < -0.5,
            "Sub-pixel overflow under UseLayoutRounding=True must scroll on hover");
        win.Close();
    }

    private static void TestShortTextNoFalseScroll()
    {
        var win = CreateHostWindow(useLayoutRounding: false, TextFormattingMode.Ideal);
        var panel = new StackPanel { Width = 127, HorizontalAlignment = HorizontalAlignment.Left };
        var marquee = new HoverMarqueeText { Text = "1.20.1-Forge_47.4.16", FontSize = 12 };
        panel.Children.Add(marquee);
        win.Content = panel;
        win.Show();
        Pump(60);

        Check(!IsOverflowing(marquee), "Short text fitting within 127px must not report overflow");
        marquee.IsActive = true;
        Pump(600);
        Check(!Field<bool>(marquee, "_isMarqueeMode") && Math.Abs(Field<TranslateTransform>(marquee, "_translate").X) < 0.01,
            "Short text must not scroll on hover");
        win.Close();
    }

    private static void TestActiveBeforeLoaded()
    {
        var win = CreateHostWindow(useLayoutRounding: false, TextFormattingMode.Ideal);
        var panel = new StackPanel { Width = 127, HorizontalAlignment = HorizontalAlignment.Left };
        var marquee = new HoverMarqueeText
        {
            Text = "正式版 1.20.1, Forge 47.4.16",
            FontSize = 10,
            IsActive = true
        };
        panel.Children.Add(marquee);
        win.Content = panel;
        win.Show();
        Pump(750);

        Check(marquee.IsLoaded, "Control must be loaded");
        Check(Field<bool>(marquee, "_isMarqueeMode"),
            "IsActive=true set before Loaded must still start marquee once Loaded");
        Check(Field<TranslateTransform>(marquee, "_translate").X < -0.5,
            "IsActive=true before Loaded must animate leftward");
        win.Close();
    }

    private static void TestVisibleToggleWhileActive()
    {
        var win = CreateHostWindow(useLayoutRounding: false, TextFormattingMode.Ideal);
        var panel = new StackPanel { Width = 127, HorizontalAlignment = HorizontalAlignment.Left };
        var marquee = new HoverMarqueeText
        {
            Text = "正式版 1.20.1, Forge 47.4.16",
            FontSize = 10,
            Visibility = Visibility.Collapsed,
            IsActive = true
        };
        panel.Children.Add(marquee);
        win.Content = panel;
        win.Show();
        Pump(100);
        Check(!Field<bool>(marquee, "_isMarqueeMode"), "Collapsed control must not start marquee");

        marquee.Visibility = Visibility.Visible;
        Pump(750);
        Check(Field<bool>(marquee, "_isMarqueeMode") && Field<TranslateTransform>(marquee, "_translate").X < -0.5,
            "Transitioning Collapsed -> Visible while IsActive=true must start marquee");

        marquee.Visibility = Visibility.Collapsed;
        Pump(50);
        Check(!Field<bool>(marquee, "_isMarqueeMode") && Math.Abs(Field<TranslateTransform>(marquee, "_translate").X) < 0.01,
            "Collapsing control must hard-reset marquee");
        win.Close();
    }

    private static void TestDelayStartSmoothRewindAndReenter()
    {
        var win = CreateHostWindow(useLayoutRounding: false, TextFormattingMode.Ideal);
        var panel = new StackPanel { Width = 127, HorizontalAlignment = HorizontalAlignment.Left };
        var marquee = new HoverMarqueeText
        {
            Text = "正式版 1.20.1, Forge 47.4.16 - Extra Long Description",
            FontSize = 10
        };
        panel.Children.Add(marquee);
        win.Content = panel;
        win.Show();
        Pump(60);

        marquee.IsActive = true;
        Pump(800);
        var translate = Field<TranslateTransform>(marquee, "_translate");
        var tb = Field<TextBlock>(marquee, "_textBlock");
        Check(Field<bool>(marquee, "_isMarqueeMode") && translate.X < -3.0,
            $"Long text must scroll well past -3px, got {translate.X:F3}");

        // 移出：平滑复位并恢复省略号
        marquee.IsActive = false;
        Pump(320);
        Check(!Field<bool>(marquee, "_isMarqueeMode"), "Deactivating must exit marquee mode after rewind");
        Check(Math.Abs(translate.X) < 0.01, $"Deactivating must reset X to 0, got {translate.X:F3}");
        Check(tb.TextTrimming == TextTrimming.CharacterEllipsis, "Deactivating must restore CharacterEllipsis");

        // 再次移入 -> 滚动中移出 -> 60ms 内（rewind 期间）快速重新移入
        marquee.IsActive = true;
        Pump(800);
        Check(translate.X < -3.0, "Second activation must scroll");
        marquee.IsActive = false;
        Pump(60);
        marquee.IsActive = true;
        Pump(800);
        Check(Field<bool>(marquee, "_isMarqueeMode") && translate.X < -1.0,
            $"Re-entering during rewind must resume scrolling cleanly, got mode={Field<bool>(marquee, "_isMarqueeMode")} X={translate.X:F3}");
        win.Close();
    }

    private static void TestHybridSidebarAndRefreshActivity()
    {
        var win = CreateHostWindow(useLayoutRounding: false, TextFormattingMode.Ideal);
        var sidebar = new HybridSidebar();
        ((FrameworkElement)sidebar.FindName("VersionBlock")).Visibility = Visibility.Visible;
        var versions = (ListBox)sidebar.FindName("Versions");

        var entry = new HybridSidebar.VersionEntry(
            "1.20.1-Forge_47.4.16-LongPackName",
            "1.20.1-Forge_47.4.16-LongPackName",
            "正式版 1.20.1, Forge 47.4.16",
            null,
            false,
            null!);
        entry.SetActivity(0, "", "游玩 94小时53分");
        versions.ItemsSource = new[] { entry };
        versions.SelectedIndex = 0;

        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        host.Children.Add(sidebar);
        win.Content = host;
        win.Show();
        Pump(100);

        var item = (ListBoxItem?)versions.ItemContainerGenerator.ContainerFromIndex(0);
        Check(item is not null, "HybridSidebar must generate ListBoxItem");
        var marquees = FindAll<HoverMarqueeText>(item!).ToArray();
        Check(marquees.Length == 2, $"Version item must have 2 HoverMarqueeText controls (DisplayName + Description), found {marquees.Length}");

        var nameMarquee = marquees[0];
        var descMarquee = marquees[1];
        Check(BindingOperations.GetBinding(nameMarquee, HoverMarqueeText.IsActiveProperty)?.Path.Path == "IsMouseOver",
            "DisplayName HoverMarqueeText must bind IsActive to ListBoxItem.IsMouseOver");
        Check(BindingOperations.GetBinding(descMarquee, HoverMarqueeText.IsActiveProperty)?.Path.Path == "IsMouseOver",
            "Description HoverMarqueeText must bind IsActive to ListBoxItem.IsMouseOver");
        Check(Math.Abs(descMarquee.ActualWidth - 127.0) < 0.5,
            $"Sidebar text viewport must be ~127px, got {descMarquee.ActualWidth:F3}");
        Check(IsOverflowing(nameMarquee), "Long DisplayName in HybridSidebar must report overflow");
        Check(IsOverflowing(descMarquee), "Critical Description in HybridSidebar must report overflow");

        // 模拟鼠标悬停（测试中直接设本地值覆盖 IsActive）
        nameMarquee.IsActive = true;
        descMarquee.IsActive = true;
        Pump(650);

        var descGenBefore = Field<int>(descMarquee, "_generation");
        var nameGenBefore = Field<int>(nameMarquee, "_generation");
        Check(Field<bool>(nameMarquee, "_isMarqueeMode") && Field<TranslateTransform>(nameMarquee, "_translate").X < -0.5,
            "Long DisplayName in HybridSidebar must scroll when active");
        Check(Field<bool>(descMarquee, "_isMarqueeMode") && Field<TranslateTransform>(descMarquee, "_translate").X < -0.5,
            "Critical Description in HybridSidebar must scroll when active");

        // 模拟 _hybridTimer 每 750ms 触发 RefreshActivity 更新 PlayText 与重排布局：不能打断正在进行的滚动
        entry.SetActivity(0, "", "游玩 94小时54分");
        sidebar.UpdateLayout();
        Pump(150);
        entry.SetActivity(0, "", "游玩 94小时55分");
        sidebar.UpdateLayout();
        Pump(150);

        Check(Field<int>(descMarquee, "_generation") == descGenBefore,
            "RefreshActivity PlayText updates must not reset Description marquee generation");
        Check(Field<int>(nameMarquee, "_generation") == nameGenBefore,
            "RefreshActivity PlayText updates must not reset DisplayName marquee generation");
        Check(Field<bool>(descMarquee, "_isMarqueeMode"),
            "Description marquee must remain active across RefreshActivity ticks");
        Check(Field<bool>(nameMarquee, "_isMarqueeMode"),
            "DisplayName marquee must remain active across RefreshActivity ticks");

        win.Close();
    }
}
