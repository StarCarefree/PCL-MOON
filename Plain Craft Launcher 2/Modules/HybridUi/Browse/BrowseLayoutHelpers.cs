using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCL;

// 背景容器不参与父级 Measure 尺寸撑开，避免 1:1 远程图把 Hero 拉高
internal sealed class PassiveBackdropHost : Panel
{
    protected override Size MeasureOverride(Size availableSize) => default;

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rect = new Rect(finalSize);
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(finalSize);
            child.Arrange(rect);
        }
        return finalSize;
    }
}

internal static class RoundedClip
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius",
        typeof(double),
        typeof(RoundedClip),
        new PropertyMetadata(0.0, OnRadiusChanged));

    public static double GetRadius(DependencyObject obj) => (double)obj.GetValue(RadiusProperty);

    public static void SetRadius(DependencyObject obj, double value) => obj.SetValue(RadiusProperty, value);

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        fe.SizeChanged -= OnSizeChanged;
        var radius = (double)e.NewValue;
        if (radius > 0)
        {
            fe.SizeChanged += OnSizeChanged;
            ApplyClip(fe, radius);
        }
        else
        {
            fe.Clip = null;
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe)
            ApplyClip(fe, GetRadius(fe));
    }

    private static void ApplyClip(FrameworkElement fe, double radius)
    {
        if (radius <= 0 || fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return;
        var geo = new RectangleGeometry(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight), radius, radius);
        geo.Freeze();
        fe.Clip = geo;
    }
}
