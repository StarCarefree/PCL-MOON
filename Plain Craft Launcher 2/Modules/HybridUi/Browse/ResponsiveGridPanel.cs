using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCL;

/// <summary>按 minmax(MinItemWidth, 1fr) 等分列宽并保持同行卡片等高。</summary>
internal sealed class ResponsiveGridPanel : Panel
{
    public double MinItemWidth { get; set; } = 290;
    public double HorizontalGap { get; set; } = 12;
    public double VerticalGap { get; set; } = 12;

    private int _cols = 1;
    private readonly List<double> _rowHeights = [];

    private double GetDpiScale()
    {
        var scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return scale > 0 && !double.IsNaN(scale) && !double.IsInfinity(scale) ? scale : 1.0;
    }

    private static double RoundToPixel(double value, double scale) => Math.Round(value * scale) / scale;
    private static double CeilToPixel(double value, double scale) => Math.Ceiling(value * scale) / scale;

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return default;
        var scale = GetDpiScale();
        var width = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? MinItemWidth
            : availableSize.Width;
        _cols = Math.Max(1, (int)Math.Floor((width + HorizontalGap) / (MinItemWidth + HorizontalGap)));
        var rawColWidth = Math.Max(1, (width - HorizontalGap * (_cols - 1)) / _cols);
        var measureColWidth = Math.Max(1, RoundToPixel(rawColWidth, scale));
        _rowHeights.Clear();

        double totalHeight = 0;
        for (var i = 0; i < count; i += _cols)
        {
            double rowMax = 0;
            var end = Math.Min(count, i + _cols);
            for (var j = i; j < end; j++)
            {
                var child = InternalChildren[j];
                if (child.Visibility == Visibility.Collapsed) continue;
                child.Measure(new Size(measureColWidth, double.PositiveInfinity));
                if (child.DesiredSize.Height > rowMax) rowMax = child.DesiredSize.Height;
            }
            rowMax = CeilToPixel(rowMax, scale);
            _rowHeights.Add(rowMax);
            totalHeight += rowMax + (i > 0 ? VerticalGap : 0);
        }
        return new Size(width, CeilToPixel(totalHeight, scale));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return finalSize;
        var scale = GetDpiScale();
        var cols = Math.Max(1, _cols);
        var rawColWidth = Math.Max(1, (finalSize.Width - HorizontalGap * (cols - 1)) / cols);
        double y = 0;
        var rowIdx = 0;
        for (var i = 0; i < count; i += cols, rowIdx++)
        {
            var rowH = rowIdx < _rowHeights.Count ? _rowHeights[rowIdx] : 0;
            var end = Math.Min(count, i + cols);
            for (var c = 0; i + c < end; c++)
            {
                var x = RoundToPixel(c * (rawColWidth + HorizontalGap), scale);
                var right = c == cols - 1
                    ? RoundToPixel(finalSize.Width, scale)
                    : RoundToPixel(c * (rawColWidth + HorizontalGap) + rawColWidth, scale);
                var w = Math.Max(1.0 / scale, right - x);
                InternalChildren[i + c].Arrange(new Rect(x, y, w, rowH));
            }
            y = RoundToPixel(y + rowH + VerticalGap, scale);
        }
        return new Size(finalSize.Width, Math.Max(0, y - VerticalGap));
    }
}
