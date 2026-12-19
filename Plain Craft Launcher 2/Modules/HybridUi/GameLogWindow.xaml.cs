using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.UI;
using PCL.Core.UI.Theme;

namespace PCL;

public class GameLogWindow : Window
{
    private const int PageSize = 400;
    private readonly Func<IReadOnlyList<string?>> _lines;
    private readonly LogListBox _list;
    private readonly TextBlock _count;
    private readonly Button _copySelectedButton;
    private readonly Button _copyAllButton;
    private readonly DispatcherTimer _copyStatusTimer;
    private bool _debug;
    private bool _info = true;
    private bool _warn = true;
    private bool _error = true;
    private int _shown;
    private int _matched;
    private string _countText = "";
    private bool _showingCopyStatus;
    private bool _follow = true;
    private bool _rendering;
    private bool _dragging;
    private bool _dragSelecting;
    private int _dragSelectAnchor = -1;
    private int _dragSelectLast = -1;
    private ScrollViewer? _viewer;

    public GameLogWindow(string title, Func<IReadOnlyList<string?>> lines)
    {
        _lines = lines;
        Title = title;
        Width = 860;
        Height = 560;
        MinWidth = 520;
        MinHeight = 320;
        Resources.MergedDictionaries.Add(new HybridPaletteDictionary());
        SetResourceReference(BackgroundProperty, "Hybrid.LogBg");
        SetResourceReference(ForegroundProperty, "Hybrid.Text");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list = new LogListBox
        {
            BorderThickness = new Thickness(0),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            SelectionMode = SelectionMode.Extended,
            IsTextSearchEnabled = false
        };
        _list.SetResourceReference(Control.BackgroundProperty, "Hybrid.LogBg");
        _list.SetResourceReference(Control.ForegroundProperty, "Hybrid.LogText");
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(_list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
        _list.ItemContainerStyle = RowStyle();
        _list.ItemTemplate = LineTemplate();
        _list.ContextMenu = BuildContextMenu();
        _list.SelectionChanged += (_, _) => UpdateActionState();
        _list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScroll));
        _list.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _dragging = true));
        _list.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDragCompleted));
        _list.PreviewMouseLeftButtonDown += OnListMouseLeftButtonDown;
        _list.PreviewMouseMove += OnListMouseMove;
        _list.PreviewMouseLeftButtonUp += OnListMouseLeftButtonUp;
        _list.PreviewMouseRightButtonDown += OnListMouseRightButtonDown;

        _count = new TextBlock { FontSize = 11, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _count.SetResourceReference(TextBlock.ForegroundProperty, "Hybrid.Muted");

        _copySelectedButton = ActionButton("复制选中", CopySelected);
        _copySelectedButton.IsEnabled = false;
        _copySelectedButton.Margin = new Thickness(0, 0, 8, 0);
        _copyAllButton = ActionButton("复制全部", CopyAllFiltered);
        _copyAllButton.IsEnabled = false;

        _copyStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _copyStatusTimer.Tick += (_, _) => ClearCopyStatus();

        CommandBindings.Add(new CommandBinding(
            ApplicationCommands.Copy,
            (_, e) => { CopySelected(); e.Handled = true; },
            (_, e) => { e.CanExecute = _list.SelectedItems.Count > 0; e.Handled = true; }));
        CommandBindings.Add(new CommandBinding(
            ApplicationCommands.SelectAll,
            (_, e) => { SelectAllLines(); e.Handled = true; },
            (_, e) => { e.CanExecute = _matched > 0; e.Handled = true; }));
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Deactivated += (_, _) => _dragSelecting = false;

        Content = Build();
        Loaded += (_, _) =>
        {
            ThemeService.ColorModeChanged += OnThemeChanged;
            Dispatcher.BeginInvoke(() => RenderLog(true), DispatcherPriority.Background);
        };
        Closed += (_, _) =>
        {
            _copyStatusTimer.Stop();
            ThemeService.ColorModeChanged -= OnThemeChanged;
        };
    }

    private void OnThemeChanged(bool _, PCL.Core.App.ColorTheme __) => _list.Items.Refresh();

    public void Refresh() => RenderLog(reset: false);

    private UIElement Build()
    {
        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        actions.Children.Add(_copySelectedButton);
        actions.Children.Add(_copyAllButton);
        header.Children.Add(actions);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(Toggle("DEBUG", false, "Hybrid.LogDebug", value => { _debug = value; RenderLog(true); }));
        bar.Children.Add(Toggle("INFO", true, "Hybrid.LogText", value => { _info = value; RenderLog(true); }));
        bar.Children.Add(Toggle("WARN", true, "Hybrid.LogWarn", value => { _warn = value; RenderLog(true); }));
        bar.Children.Add(Toggle("ERROR", true, "Hybrid.LogError", value => { _error = value; RenderLog(true); }));
        bar.Children.Add(_count);
        header.Children.Add(bar);

        root.Children.Add(header);
        root.Children.Add(_list);
        return root;
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        var copySelected = new MyMenuItem { Header = "复制选中 (Ctrl+C)" };
        copySelected.Click += (_, _) => CopySelected();
        var copyAll = new MyMenuItem { Header = "复制全部" };
        copyAll.Click += (_, _) => CopyAllFiltered();
        var selectAll = new MyMenuItem { Header = "全选 (Ctrl+A)" };
        selectAll.Click += (_, _) => SelectAllLines();
        menu.Items.Add(copySelected);
        menu.Items.Add(copyAll);
        menu.Items.Add(selectAll);
        menu.Opened += (_, _) =>
        {
            copySelected.IsEnabled = _list.SelectedItems.Count > 0;
            copyAll.IsEnabled = _matched > 0;
            selectAll.IsEnabled = _matched > 0;
        };
        return menu;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 在 ListBox.OnKeyDown 之前拦截 Ctrl+A，避免漏选尚未分页加载的日志行。
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SelectAllLines();
            e.Handled = true;
        }
    }

    private void OnListMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragSelecting = false;
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (FindItem(e.OriginalSource as DependencyObject) is not { DataContext: LogEntry entry }) return;
        _dragSelecting = true;
        _dragSelectAnchor = entry.Index;
        _dragSelectLast = entry.Index;
    }

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragSelecting) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragSelecting = false;
            return;
        }
        var point = e.GetPosition(_list);
        var width = Math.Max(0, _list.ActualWidth - 1);
        var height = Math.Max(0, _list.ActualHeight - 1);
        point = new Point(Math.Clamp(point.X, 0, width), Math.Clamp(point.Y, 0, height));
        if (_list.InputHitTest(point) is not DependencyObject hit) return;
        if (FindItem(hit) is not { DataContext: LogEntry entry }) return;
        if (entry.Index == _dragSelectLast) return;
        _dragSelectLast = entry.Index;
        _follow = false;
        _list.SelectRange(_dragSelectAnchor, entry.Index);
    }

    private void OnListMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragSelecting = false;
    }

    private void OnListMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindItem(e.OriginalSource as DependencyObject) is not { DataContext: LogEntry entry } item) return;
        if (!item.IsSelected)
        {
            _list.SelectedItems.Clear();
            item.IsSelected = true;
            _list.Focus();
            _dragSelectAnchor = entry.Index;
            _dragSelectLast = entry.Index;
        }
    }

    private void RenderLog(bool reset, bool loadAll = false)
    {
        if (_rendering) return;
        _rendering = true;
        try
        {
            if (reset) _shown = 0;
            IReadOnlyList<string?> source;
            try { source = _lines() ?? []; }
            catch (Exception) { source = []; }
            var matched = 0;
            var batch = new List<LogEntry>(loadAll ? Math.Max(0, source.Count - _shown) : PageSize);
            var previous = GameLogKind.Info;
            foreach (var raw in source)
            {
                var kind = GameLogFilter.Classify(raw, previous);
                previous = kind;
                if (!GameLogFilter.Allows(kind, _debug, _info, _warn, _error)) continue;
                var index = matched;
                matched++;
                if (matched <= _shown) continue;
                if (loadAll || batch.Count < PageSize) batch.Add(new LogEntry(index, raw ?? "", kind));
            }
            if (reset) _list.Items.Clear();
            foreach (var line in batch) _list.Items.Add(line);
            _shown += batch.Count;
            _matched = matched;
            _countText = matched == 0 ? "没有匹配的日志" : _shown < matched ? _shown + " / " + matched : matched + " 行";
            if (!_showingCopyStatus) _count.Text = _countText;
            UpdateActionState();
            if (!loadAll && _follow && !_dragging && _list.Items.Count > 0)
                Dispatcher.BeginInvoke(FollowTail, DispatcherPriority.Background);
        }
        finally { _rendering = false; }
    }

    private void SelectAllLines()
    {
        if (_matched == 0) return;
        _follow = false;
        if (_shown < _matched) RenderLog(reset: false, loadAll: true);
        _list.SelectAll();
        _list.Focus();
        UpdateActionState();
    }

    private void CopySelected()
    {
        var selected = _list.SelectedItems.OfType<LogEntry>().Select(entry => (entry.Index, entry.Text)).ToList();
        if (selected.Count == 0) return;
        var text = GameLogFilter.JoinSelected(selected);
        ModBase.ClipboardSet(text, showSuccessHint: false);
        ShowCopyStatus(selected.Count);
    }

    private void CopyAllFiltered()
    {
        IReadOnlyList<string?> source;
        try { source = _lines() ?? []; }
        catch (Exception) { source = []; }
        var (text, count) = GameLogFilter.ExportFiltered(source, _debug, _info, _warn, _error);
        if (count == 0) return;
        ModBase.ClipboardSet(text, showSuccessHint: false);
        ShowCopyStatus(count);
    }

    private void ShowCopyStatus(int lineCount)
    {
        _showingCopyStatus = true;
        _count.Text = $"已复制 {lineCount} 行";
        _count.SetResourceReference(TextBlock.ForegroundProperty, "Hybrid.Accent");
        _copyStatusTimer.Stop();
        _copyStatusTimer.Start();
    }

    private void ClearCopyStatus()
    {
        _copyStatusTimer.Stop();
        _showingCopyStatus = false;
        _count.Text = _countText;
        _count.SetResourceReference(TextBlock.ForegroundProperty, "Hybrid.Muted");
    }

    private void UpdateActionState()
    {
        _copySelectedButton.IsEnabled = _list.SelectedItems.Count > 0;
        _copyAllButton.IsEnabled = _matched > 0;
    }

    private void FollowTail()
    {
        if (!_follow || _dragging || _list.Items.Count == 0) return;
        var viewer = Viewer();
        if (viewer is null) _list.ScrollIntoView(_list.Items[^1]);
        else viewer.ScrollToVerticalOffset(viewer.ExtentHeight);
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _dragging = false;
        var viewer = Viewer();
        if (viewer is null) return;
        _follow = viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 24;
        if (_follow) RenderLog(reset: false);
    }

    private void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        var viewer = e.OriginalSource as ScrollViewer ?? Viewer();
        if (viewer is null) return;
        if (_dragging || viewer.IsMouseCaptureWithin) return;
        if (e.ExtentHeightChange != 0) return;
        _follow = viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 24;
        if (_follow) RenderLog(reset: false);
    }

    private ScrollViewer? Viewer()
    {
        if (_viewer is not null) return _viewer;
        _viewer = FindViewer(_list);
        return _viewer;
    }

    private static ScrollViewer? FindViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;
            var nested = FindViewer(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static ListBoxItem? FindItem(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ListBoxItem item) return item;
            if (source is ScrollBar) return null;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private static Style RowStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 18d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        var template = new ControlTemplate(typeof(ListBoxItem));
        var root = new FrameworkElementFactory(typeof(Grid));
        root.SetValue(Panel.BackgroundProperty, Brushes.Transparent);

        var hoverBg = new FrameworkElementFactory(typeof(Border), "HoverBg");
        hoverBg.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        hoverBg.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        hoverBg.SetValue(UIElement.IsHitTestVisibleProperty, false);
        hoverBg.SetResourceReference(Border.BackgroundProperty, "Hybrid.ControlHover");

        var selectedBg = new FrameworkElementFactory(typeof(Border), "SelectedBg");
        selectedBg.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        selectedBg.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        selectedBg.SetValue(UIElement.IsHitTestVisibleProperty, false);
        selectedBg.SetResourceReference(Border.BackgroundProperty, "Hybrid.GearHoverBg");

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0));

        root.AppendChild(hoverBg);
        root.AppendChild(selectedBg);
        root.AppendChild(presenter);
        template.VisualTree = root;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "HoverBg"));
        template.Triggers.Add(hoverTrigger);

        var selectedTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selectedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "SelectedBg"));
        template.Triggers.Add(selectedTrigger);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static DataTemplate LineTemplate()
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(LogEntry.Text)));
        text.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(LogEntry.Kind)) { Converter = LogColor.Instance });
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        text.SetValue(TextBlock.FontSizeProperty, 12d);
        text.SetValue(TextBlock.MarginProperty, new Thickness(0, 1, 8, 1));
        return new DataTemplate { VisualTree = text };
    }

    private static Button ActionButton(string label, Action onClick)
    {
        var template = new ControlTemplate(typeof(Button));
        var root = new FrameworkElementFactory(typeof(Grid));

        var frame = new FrameworkElementFactory(typeof(Border), "Frame");
        frame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        frame.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        frame.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        frame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        frame.AppendChild(presenter);

        var hoverBorder = new FrameworkElementFactory(typeof(Border), "HoverBorder");
        hoverBorder.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        hoverBorder.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        hoverBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        hoverBorder.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        hoverBorder.SetValue(UIElement.IsHitTestVisibleProperty, false);
        hoverBorder.SetResourceReference(Border.BorderBrushProperty, "Hybrid.Accent");

        root.AppendChild(frame);
        root.AppendChild(hoverBorder);
        template.VisualTree = root;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "HoverBorder"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.75d, "Frame"));
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.75d, "HoverBorder"));
        template.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.42d, "Frame"));
        disabled.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Arrow, "Frame"));
        template.Triggers.Add(disabled);

        var button = new Button
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(10, 3, 10, 3),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Template = template
        };
        button.SetResourceReference(Control.BackgroundProperty, "Hybrid.ControlBg");
        button.SetResourceReference(Control.ForegroundProperty, "Hybrid.Text");
        button.SetResourceReference(Control.BorderBrushProperty, "Hybrid.ControlBorder");
        button.Click += (_, _) => onClick();
        return button;
    }

    private static CheckBox Toggle(string label, bool on, string brushKey, Action<bool> changed)
    {
        var text = new TextBlock { Text = label, FontSize = 12 };
        text.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        var box = new CheckBox
        {
            Content = text,
            IsChecked = on,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        box.SetResourceReference(Control.ForegroundProperty, brushKey);
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        return box;
    }

    private static SolidColorBrush BrushOf(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private sealed class LogEntry(int index, string text, GameLogKind kind)
    {
        public int Index { get; } = index;
        public string Text { get; } = text;
        public GameLogKind Kind { get; } = kind;
    }

    private sealed class LogListBox : ListBox
    {
        public void SelectRange(int from, int to)
        {
            if (Items.Count == 0) return;
            var start = Math.Clamp(Math.Min(from, to), 0, Items.Count - 1);
            var end = Math.Clamp(Math.Max(from, to), 0, Items.Count - 1);
            var range = new List<object>(end - start + 1);
            for (var i = start; i <= end; i++) range.Add(Items[i]);
            SetSelectedItems(range);
        }
    }

    private sealed class LogColor : System.Windows.Data.IValueConverter
    {
        public static readonly LogColor Instance = new();
        private static readonly SolidColorBrush DebugDark = BrushOf(124, 132, 144);
        private static readonly SolidColorBrush InfoDark = BrushOf(201, 206, 214);
        private static readonly SolidColorBrush WarnDark = BrushOf(255, 185, 66);
        private static readonly SolidColorBrush ErrorDark = BrushOf(255, 107, 107);
        private static readonly SolidColorBrush FatalDark = BrushOf(255, 77, 106);

        private static readonly SolidColorBrush DebugLight = BrushOf(102, 111, 125);
        private static readonly SolidColorBrush InfoLight = BrushOf(31, 38, 48);
        private static readonly SolidColorBrush WarnLight = BrushOf(154, 96, 13);
        private static readonly SolidColorBrush ErrorLight = BrushOf(182, 57, 52);
        private static readonly SolidColorBrush FatalLight = BrushOf(158, 30, 42);

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var dark = UnifiedDesktopPalette.CurrentIsDarkMode;
            return value is GameLogKind kind ? kind switch
            {
                GameLogKind.Debug => dark ? DebugDark : DebugLight,
                GameLogKind.Warn => dark ? WarnDark : WarnLight,
                GameLogKind.Error => dark ? ErrorDark : ErrorLight,
                GameLogKind.Fatal => dark ? FatalDark : FatalLight,
                _ => dark ? InfoDark : InfoLight
            } : (dark ? InfoDark : InfoLight);
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
