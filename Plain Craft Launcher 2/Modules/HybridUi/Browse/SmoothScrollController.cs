using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace PCL;

internal sealed class SmoothScrollController : IDisposable
{
    private readonly ScrollViewer _viewer;
    private readonly double _dampingRate;
    private readonly double _scale;
    private readonly DragStartedEventHandler _dragStartedHandler;
    private readonly DragCompletedEventHandler _dragCompletedHandler;
    private readonly MouseButtonEventHandler _previewMouseDownHandler;
    private readonly KeyEventHandler _previewKeyDownHandler;

    private double _current;
    private double _prevCurrent;
    private double _target;
    private double _lastAppliedOffset;
    private bool _animating;
    private long _lastTick;
    private bool _userDraggingBar;
    private bool _disposed;

    public bool IsAnimating => _animating;
    public bool IsScrollingFast => _animating && Math.Abs(_target - _current) > 8.0;

    public SmoothScrollController(ScrollViewer viewer, double scale = 1.0, double dampingRate = 15.0)
    {
        _viewer = viewer;
        _scale = scale;
        _dampingRate = dampingRate;
        _current = _prevCurrent = _target = _lastAppliedOffset = viewer.VerticalOffset;

        _dragStartedHandler = OnThumbDragStarted;
        _dragCompletedHandler = OnThumbDragCompleted;
        _previewMouseDownHandler = OnPreviewMouseDown;
        _previewKeyDownHandler = OnPreviewKeyDown;

        _viewer.ScrollChanged += OnScrollChanged;
        _viewer.AddHandler(Thumb.DragStartedEvent, _dragStartedHandler, handledEventsToo: true);
        _viewer.AddHandler(Thumb.DragCompletedEvent, _dragCompletedHandler, handledEventsToo: true);
        _viewer.AddHandler(UIElement.PreviewMouseDownEvent, _previewMouseDownHandler, handledEventsToo: true);
        _viewer.AddHandler(UIElement.PreviewKeyDownEvent, _previewKeyDownHandler, handledEventsToo: true);
    }

    public void AddWheelDelta(int wheelDelta)
    {
        if (_disposed || _userDraggingBar || wheelDelta == 0) return;
        var max = _viewer.ScrollableHeight;
        if (max <= 0) return;

        var lines = SystemParameters.WheelScrollLines;
        if (lines <= 0) lines = 3;
        var pixelsPerNotch = Math.Clamp(lines * 34.0, 68.0, 204.0) * _scale;
        var deltaPx = -(wheelDelta / 120.0) * pixelsPerNotch;

        if (!_animating)
            _current = _prevCurrent = _target = _lastAppliedOffset = _viewer.VerticalOffset;

        _target = SnapOffset(_target + deltaPx, max);
        if (!_animating)
        {
            if (Math.Abs(_target - _current) < 0.01) return;
            _animating = true;
            _lastTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRendering;
        }
    }

    public void JumpTo(double offset)
    {
        if (_disposed) return;
        Stop();
        var max = Math.Max(0.0, _viewer.ScrollableHeight);
        var snapped = SnapOffset(offset, max);
        _viewer.ScrollToVerticalOffset(snapped);
        _current = _prevCurrent = _target = _lastAppliedOffset = snapped;
    }

    public void Stop()
    {
        if (_animating)
        {
            _animating = false;
            CompositionTarget.Rendering -= OnRendering;
        }
        _current = _prevCurrent = _target = _lastAppliedOffset = _viewer.VerticalOffset;
    }

    private double GetDpiScaleY()
    {
        var scale = VisualTreeHelper.GetDpi(_viewer).PixelsPerDip;
        return scale > 0 && !double.IsNaN(scale) && !double.IsInfinity(scale) ? scale : 1.0;
    }

    private double SnapOffset(double dip, double max)
    {
        var clamped = Math.Clamp(dip, 0.0, max);
        if (clamped <= 0.0) return 0.0;
        var scale = GetDpiScaleY();
        if (max - clamped < 0.01) return Math.Floor(max * scale) / scale;
        var snapped = Math.Round(clamped * scale) / scale;
        return Math.Clamp(snapped, 0.0, max);
    }

    private void ApplyOffset(double snapped)
    {
        if (Math.Abs(snapped - _lastAppliedOffset) < 1e-6 && Math.Abs(_viewer.VerticalOffset - snapped) < 1e-6)
            return;
        _lastAppliedOffset = snapped;
        _viewer.ScrollToVerticalOffset(snapped);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_animating) return;

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - _lastTick) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastTick = now;

        var max = Math.Max(0.0, _viewer.ScrollableHeight);
        _target = Math.Clamp(_target, 0.0, max);
        var diff = _target - _current;

        if (Math.Abs(diff) < 0.35)
        {
            var finalOffset = SnapOffset(_target, max);
            _prevCurrent = _current;
            _current = finalOffset;
            _target = finalOffset;
            ApplyOffset(finalOffset);
            Stop();
            return;
        }

        var alpha = 1.0 - Math.Exp(-dt * _dampingRate);
        _prevCurrent = _current;
        _current += diff * alpha;
        ApplyOffset(SnapOffset(_current, max));
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_disposed || !ReferenceEquals(e.OriginalSource, _viewer)) return;
        if (!_animating)
        {
            _current = _prevCurrent = _target = _lastAppliedOffset = _viewer.VerticalOffset;
            return;
        }

        // 仅在非布局尺寸变化且实际偏移同时偏离当前帧与上一帧时，才视为外部接管并停止动画
        if (Math.Abs(e.ExtentHeightChange) < 0.5 && Math.Abs(e.ViewportHeightChange) < 0.5)
        {
            var actual = _viewer.VerticalOffset;
            if (Math.Abs(actual - _lastAppliedOffset) > 2.0 && Math.Abs(actual - _current) > 2.0 && Math.Abs(actual - _prevCurrent) > 2.0)
                Stop();
        }
    }

    private void OnThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (!IsOwnScrollBar(e.OriginalSource as DependencyObject)) return;
        _userDraggingBar = true;
        Stop();
    }

    private void OnThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!IsOwnScrollBar(e.OriginalSource as DependencyObject)) return;
        _userDraggingBar = false;
        var max = Math.Max(0.0, _viewer.ScrollableHeight);
        var snapped = SnapOffset(_viewer.VerticalOffset, max);
        if (Math.Abs(snapped - _viewer.VerticalOffset) > 1e-4)
            _viewer.ScrollToVerticalOffset(snapped);
        _current = _prevCurrent = _target = _lastAppliedOffset = snapped;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOwnScrollBar(e.OriginalSource as DependencyObject))
            Stop();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Up or Key.Down)
            Stop();
    }

    private bool IsOwnScrollBar(DependencyObject? source)
    {
        var cur = source;
        ScrollBar? bar = null;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, _viewer)) return bar is not null;
            if (cur is ScrollViewer) return false;
            if (bar is null && cur is ScrollBar sb) bar = sb;
            cur = cur is Visual or Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _viewer.ScrollChanged -= OnScrollChanged;
        _viewer.RemoveHandler(Thumb.DragStartedEvent, _dragStartedHandler);
        _viewer.RemoveHandler(Thumb.DragCompletedEvent, _dragCompletedHandler);
        _viewer.RemoveHandler(UIElement.PreviewMouseDownEvent, _previewMouseDownHandler);
        _viewer.RemoveHandler(UIElement.PreviewKeyDownEvent, _previewKeyDownHandler);
    }
}
