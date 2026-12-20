using System;
using System.Collections.Generic;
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
    private struct ScrollImpulse
    {
        public double Delta;
        public double Elapsed;
        public double Duration;
    }

    private readonly ScrollViewer _viewer;
    private readonly double _scale;
    private readonly double _durationSeconds;
    private readonly List<ScrollImpulse> _impulses = new(16);
    private readonly DragStartedEventHandler _dragStartedHandler;
    private readonly DragCompletedEventHandler _dragCompletedHandler;
    private readonly MouseButtonEventHandler _previewMouseDownHandler;
    private readonly KeyEventHandler _previewKeyDownHandler;

    private double _current;
    private double _target;
    private double _lastAppliedOffset;
    private double _minAppliedInAnim;
    private double _maxAppliedInAnim;
    private double _velocity;
    private bool _animating;
    private long _lastTick;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private bool _userDraggingBar;
    private bool _disposed;

    public bool IsAnimating => _animating;
    public bool IsScrollingFast => _animating && (_velocity > 120.0 || Math.Abs(_target - _current) > 4.0);

    public SmoothScrollController(ScrollViewer viewer, double scale = 1.0, double durationSeconds = 0.26)
    {
        _viewer = viewer;
        _scale = scale;
        _durationSeconds = durationSeconds;
        _current = _target = _lastAppliedOffset = _minAppliedInAnim = _maxAppliedInAnim = viewer.VerticalOffset;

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
        var pixelsPerNotch = Math.Clamp(lines * 36.0, 72.0, 216.0) * _scale;
        var deltaPx = -(wheelDelta / 120.0) * pixelsPerNotch;

        if (!_animating)
        {
            _current = _target = _lastAppliedOffset = _minAppliedInAnim = _maxAppliedInAnim = _viewer.VerticalOffset;
            _impulses.Clear();
        }
        else if (_impulses.Count > 0 && Math.Sign(deltaPx) != Math.Sign(_target - _current) && Math.Abs(_target - _current) > 1.0)
        {
            _impulses.Clear();
            _target = _current;
        }

        var nextTarget = SnapOffset(_target + deltaPx, max);
        var actualDelta = nextTarget - _target;
        if (Math.Abs(actualDelta) < 1e-4) return;

        _target = nextTarget;
        _impulses.Add(new ScrollImpulse
        {
            Delta = actualDelta,
            Elapsed = 0.0,
            Duration = _durationSeconds
        });

        if (!_animating)
        {
            _animating = true;
            _lastTick = Stopwatch.GetTimestamp();
            _lastRenderingTime = TimeSpan.MinValue;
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
        _current = _target = _lastAppliedOffset = _minAppliedInAnim = _maxAppliedInAnim = snapped;
    }

    public void Stop(bool syncFromViewer = true)
    {
        if (_animating)
        {
            _animating = false;
            CompositionTarget.Rendering -= OnRendering;
        }
        _impulses.Clear();
        _velocity = 0.0;
        _lastRenderingTime = TimeSpan.MinValue;
        if (syncFromViewer)
            _current = _target = _lastAppliedOffset = _minAppliedInAnim = _maxAppliedInAnim = _viewer.VerticalOffset;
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

    private static double EaseOutQuart(double u)
    {
        if (u <= 0.0) return 0.0;
        if (u >= 1.0) return 1.0;
        var inv = 1.0 - u;
        var inv2 = inv * inv;
        return 1.0 - inv2 * inv2;
    }

    private void ApplyOffset(double offset)
    {
        if (Math.Abs(offset - _lastAppliedOffset) < 1e-6 && Math.Abs(_viewer.VerticalOffset - offset) < 1e-6)
            return;
        _lastAppliedOffset = offset;
        if (offset < _minAppliedInAnim) _minAppliedInAnim = offset;
        if (offset > _maxAppliedInAnim) _maxAppliedInAnim = offset;
        _viewer.ScrollToVerticalOffset(offset);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_animating) return;

        double dt;
        if (e is RenderingEventArgs args)
        {
            if (args.RenderingTime == _lastRenderingTime) return;
            dt = _lastRenderingTime == TimeSpan.MinValue
                ? Math.Clamp((Stopwatch.GetTimestamp() - _lastTick) / (double)Stopwatch.Frequency, 0.004, 0.016)
                : Math.Clamp((args.RenderingTime - _lastRenderingTime).TotalSeconds, 0.001, 0.04);
            _lastRenderingTime = args.RenderingTime;
        }
        else
        {
            var now = Stopwatch.GetTimestamp();
            dt = Math.Clamp((now - _lastTick) / (double)Stopwatch.Frequency, 0.001, 0.04);
            _lastTick = now;
        }

        var max = Math.Max(0.0, _viewer.ScrollableHeight);
        _target = Math.Clamp(_target, 0.0, max);

        double step = 0.0;
        for (var i = _impulses.Count - 1; i >= 0; i--)
        {
            var imp = _impulses[i];
            var u0 = imp.Elapsed / imp.Duration;
            imp.Elapsed += dt;
            var u1 = imp.Elapsed / imp.Duration;
            step += imp.Delta * (EaseOutQuart(u1) - EaseOutQuart(u0));
            if (imp.Elapsed >= imp.Duration)
                _impulses.RemoveAt(i);
            else
                _impulses[i] = imp;
        }

        _current = Math.Clamp(_current + step, 0.0, max);
        _velocity = Math.Abs(step) / dt;

        // 运动中保持连续亚像素平滑平移，仅在终点停稳时对齐物理整像素以保证静止锐利
        if (_impulses.Count == 0 || Math.Abs(_target - _current) < 0.08)
        {
            var finalOffset = SnapOffset(_target, max);
            _current = finalOffset;
            _target = finalOffset;
            ApplyOffset(finalOffset);
            Stop(syncFromViewer: false);
            return;
        }

        ApplyOffset(_current);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_disposed || !ReferenceEquals(e.OriginalSource, _viewer)) return;
        if (!_animating)
        {
            _current = _target = _lastAppliedOffset = _minAppliedInAnim = _maxAppliedInAnim = _viewer.VerticalOffset;
            return;
        }

        // 仅在真正超出本次动画写入范围时视为外部接管，避免高刷屏异步回传误杀滚动
        if (Math.Abs(e.ExtentHeightChange) < 0.5 && Math.Abs(e.ViewportHeightChange) < 0.5)
        {
            var actual = _viewer.VerticalOffset;
            if (actual < _minAppliedInAnim - 4.0 || actual > _maxAppliedInAnim + 4.0)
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
        _current = _target = _lastAppliedOffset = _minAppliedInAnim = _maxAppliedInAnim = snapped;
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
