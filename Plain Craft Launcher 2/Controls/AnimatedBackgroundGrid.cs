using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCL;

public class AnimatedBackgroundGrid : Grid
{
    public static readonly DependencyProperty BackgroundBrushProperty = DependencyProperty.Register("BackgroundBrush",
        typeof(SolidColorBrush), typeof(AnimatedBackgroundGrid),
        new PropertyMetadata(new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)), _BackgroundBrushChanged));

    private readonly DependencyProperty _animatableBrushProperty;
    private int _backgroundGeneration;

    public readonly int uuid = ModBase.GetUuid();

    public AnimatedBackgroundGrid(DependencyProperty brushDp)
    {
        _animatableBrushProperty = brushDp;
        Loaded += (_, _) => Init();
    }

    public AnimatedBackgroundGrid() : this(BackgroundProperty)
    {
    }

    protected virtual FrameworkElement AnimatableElement => this;

    protected virtual SolidColorBrush AnimatableBrush
    {
        get => (SolidColorBrush)Background;
        set => Background = value;
    }

    protected bool IsAnimating
    {
        get => field;
        private set => field = value;
    }

    public SolidColorBrush BackgroundBrush
    {
        get => (SolidColorBrush)GetValue(BackgroundBrushProperty);
        set => SetValue(BackgroundBrushProperty, value);
    }

    private static void _BackgroundBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var grid = (AnimatedBackgroundGrid)d;
        var brush = (SolidColorBrush)e.NewValue;
        var generation = ++grid._backgroundGeneration;
        // 统一调色板由窗口级月晕快照承接过渡，容器底色需同步落定以免 300ms 延迟回调竞态覆写旧色
        if (PCL.Core.UI.Theme.ThemeService.UseUnifiedDesktopPalette || !(grid.IsLoaded && grid.IsVisible))
        {
            ModAnimation.AniStop("MyCard Theme " + grid.uuid);
            grid.AnimatableBrush = brush;
            grid.IsAnimating = false;
            return;
        }

        grid.Dispatcher.BeginInvoke(new Func<Task>(async () =>
        {
            if (generation != grid._backgroundGeneration) return;
            grid.IsAnimating = true;
            ModAnimation.AniStart(
                new[]
                {
                    ModAnimation.AaColor(grid.AnimatableElement, grid._animatableBrushProperty,
                        new ModBase.MyColor(brush) - grid.AnimatableBrush, 300)
                }, "MyCard Theme " + grid.uuid);
            await Task.Delay(300);
            if (generation != grid._backgroundGeneration) return;
            grid.AnimatableBrush = brush;
            grid.IsAnimating = false;
        }));
    }

    private void Init()
    {
        AnimatableBrush = BackgroundBrush;
    }
}
