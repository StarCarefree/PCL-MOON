using System;
using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace PCL;

public sealed class HoverMarqueeText : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(HoverMarqueeText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure, OnTextChanged));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(HoverMarqueeText),
        new FrameworkPropertyMetadata(false, OnIsActiveChanged));

    public static readonly DependencyProperty FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner(typeof(HoverMarqueeText));

    public static readonly DependencyProperty FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner(typeof(HoverMarqueeText));

    public static readonly DependencyProperty FontWeightProperty =
        TextElement.FontWeightProperty.AddOwner(typeof(HoverMarqueeText));

    public static readonly DependencyProperty ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner(typeof(HoverMarqueeText));

    private readonly TextBlock _textBlock;
    private readonly TranslateTransform _translate = new();
    private DispatcherTimer? _delayTimer;
    private double _fullTextWidth;
    private double _viewportWidth;
    private bool _isTruncatedInMeasure;
    private bool _isMarqueeMode;
    private bool _isRewinding;
    private int _generation;

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index)
        => index == 0 ? _textBlock : throw new ArgumentOutOfRangeException(nameof(index));

    protected override IEnumerator LogicalChildren => new object[] { _textBlock }.GetEnumerator();

    public HoverMarqueeText()
    {
        ClipToBounds = true;
        _textBlock = new TextBlock
        {
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            RenderTransform = _translate
        };
        AddVisualChild(_textBlock);
        AddLogicalChild(_textBlock);

        Loaded += (_, _) =>
        {
            SyncTextProperties();
            EnsureActiveScheduled();
        };
        Unloaded += (_, _) => HardReset();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                HardReset();
            else
                EnsureActiveScheduled();
        };
        SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
            {
                HardReset();
                if (IsActive) ScheduleStart();
            }
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        SyncTextProperties();
    }

    private void SyncTextProperty(DependencyProperty prop)
    {
        // DataTemplate 中的属性来源是 ParentTemplate 而非 Local，不能用 ReadLocalValue 判断
        var source = DependencyPropertyHelper.GetValueSource(this, prop).BaseValueSource;
        if (source is not (BaseValueSource.Default or BaseValueSource.Inherited))
            _textBlock.SetValue(prop, GetValue(prop));
        else
            _textBlock.ClearValue(prop);
    }

    private void SyncTextProperties()
    {
        SyncTextProperty(FontSizeProperty);
        SyncTextProperty(FontFamilyProperty);
        SyncTextProperty(FontWeightProperty);
        SyncTextProperty(ForegroundProperty);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_textBlock is null) return;
        if (e.Property != FontSizeProperty &&
            e.Property != FontFamilyProperty &&
            e.Property != FontWeightProperty &&
            e.Property != ForegroundProperty)
            return;

        SyncTextProperty(e.Property);
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (HoverMarqueeText)d;
        control._textBlock.Text = e.NewValue as string ?? string.Empty;
        control.HardReset();
        control.InvalidateMeasure();
        if (control.IsActive)
        {
            var gen = control._generation;
            control.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (gen == control._generation && control.IsActive)
                    control.EnsureActiveScheduled();
            });
        }
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (HoverMarqueeText)d;
        if ((bool)e.NewValue)
            control.ScheduleStart();
        else
            control.StopAndReset();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // 测量期间不切换 TextTrimming，避免触发二次脏标记循环
        _textBlock.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var measuredUnconstrained = _textBlock.DesiredSize.Width;
        var height = _textBlock.DesiredSize.Height;

        _isTruncatedInMeasure = false;
        if (!_isMarqueeMode && !double.IsInfinity(availableSize.Width))
        {
            _textBlock.Measure(availableSize);
            var constrainedWidth = _textBlock.DesiredSize.Width;
            if (measuredUnconstrained > availableSize.Width + 0.05 ||
                (measuredUnconstrained > 0 && constrainedWidth < measuredUnconstrained - 0.05))
                _isTruncatedInMeasure = true;
        }

        // UseLayoutRounding 可能将 DesiredSize 向下舍入最多 0.5px，临界宽度用 FormattedText 校验真实字宽
        _fullTextWidth = !double.IsInfinity(availableSize.Width) && Math.Abs(measuredUnconstrained - availableSize.Width) <= 2.0
            ? Math.Max(measuredUnconstrained, MeasureExactTextWidth())
            : measuredUnconstrained;

        var width = double.IsInfinity(availableSize.Width)
            ? _fullTextWidth
            : Math.Min(availableSize.Width, _fullTextWidth);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _viewportWidth = finalSize.Width;
        var arrangeWidth = _isMarqueeMode
            ? Math.Max(finalSize.Width, Math.Ceiling(_fullTextWidth) + 2)
            : finalSize.Width;
        _textBlock.Arrange(new Rect(0, 0, arrangeWidth, finalSize.Height));
        EnsureActiveScheduled();
        return finalSize;
    }

    private double MeasureExactTextWidth()
    {
        var text = _textBlock.Text;
        if (string.IsNullOrEmpty(text)) return 0;

        CultureInfo culture;
        try { culture = _textBlock.Language?.GetSpecificCulture() ?? CultureInfo.CurrentCulture; }
        catch (CultureNotFoundException) { culture = CultureInfo.CurrentCulture; }

        var dpi = VisualTreeHelper.GetDpi(_textBlock);
        var pixelsPerDip = dpi.PixelsPerDip > 0 ? dpi.PixelsPerDip : 1.0;
        var typeface = new Typeface(_textBlock.FontFamily, _textBlock.FontStyle, _textBlock.FontWeight, _textBlock.FontStretch);
        var formatted = new FormattedText(
            text,
            culture,
            _textBlock.FlowDirection,
            typeface,
            _textBlock.FontSize,
            Brushes.Transparent,
            null,
            TextOptions.GetTextFormattingMode(_textBlock),
            pixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    private bool IsDelayPending => _delayTimer is { IsEnabled: true };

    private bool IsOverflowing =>
        _viewportWidth > 0 && (_fullTextWidth > _viewportWidth + 0.05 || _isTruncatedInMeasure);

    private void EnsureActiveScheduled()
    {
        if (!IsActive || !IsLoaded || !IsVisible || !IsOverflowing) return;
        if ((_isMarqueeMode && !_isRewinding) || IsDelayPending) return;
        ScheduleStart();
    }

    private void ScheduleStart()
    {
        CancelTimer();
        if (!IsLoaded || !IsVisible || !IsOverflowing) return;

        _isRewinding = false;
        var gen = ++_generation;
        _delayTimer ??= new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        _delayTimer.Tick -= OnDelayTimerTick;
        _delayTimer.Tick += OnDelayTimerTick;
        _delayTimer.Tag = gen;
        _delayTimer.Start();
    }

    private void OnDelayTimerTick(object? sender, EventArgs e)
    {
        var tag = _delayTimer?.Tag;
        CancelTimer();
        if (tag is not int gen || gen != _generation) return;
        if (!IsActive || !IsLoaded || !IsVisible || !IsOverflowing) return;
        StartMarquee(gen);
    }

    private void StartMarquee(int gen)
    {
        var exactWidth = MeasureExactTextWidth();
        if (exactWidth > _fullTextWidth)
            _fullTextWidth = exactWidth;
        if (!IsOverflowing) return;

        _isRewinding = false;
        _isMarqueeMode = true;
        _textBlock.TextTrimming = TextTrimming.None;
        InvalidateMeasure();
        InvalidateArrange();

        var distance = Math.Ceiling(Math.Max(_fullTextWidth - _viewportWidth, 0)) + 6;
        var forwardSec = Math.Clamp(distance / 36.0, 0.9, 8.0);
        var pauseEndSec = 1.0;
        var backSec = Math.Clamp(distance / 52.0, 0.5, 4.0);
        var pauseStartSec = 0.8;

        var t1 = TimeSpan.FromSeconds(forwardSec);
        var t2 = TimeSpan.FromSeconds(forwardSec + pauseEndSec);
        var t3 = TimeSpan.FromSeconds(forwardSec + pauseEndSec + backSec);
        var t4 = TimeSpan.FromSeconds(forwardSec + pauseEndSec + backSec + pauseStartSec);

        var animation = new DoubleAnimationUsingKeyFrames
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.Zero));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(-distance, t1));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(-distance, t2));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, t3, new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, t4));

        if (gen == _generation)
            _translate.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void StopAndReset()
    {
        CancelTimer();
        var gen = ++_generation;
        if (!_isMarqueeMode) return;

        if (!IsVisible || Math.Abs(_translate.X) < 0.5)
        {
            ApplyHardResetState();
            return;
        }

        _isRewinding = true;
        var rewind = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        rewind.Completed += (_, _) =>
        {
            if (gen == _generation)
                ApplyHardResetState();
        };
        _translate.BeginAnimation(TranslateTransform.XProperty, rewind, HandoffBehavior.SnapshotAndReplace);
    }

    private void HardReset()
    {
        CancelTimer();
        _generation++;
        _isRewinding = false;
        if (_isMarqueeMode || Math.Abs(_translate.X) > 0.01)
            ApplyHardResetState();
    }

    private void ApplyHardResetState()
    {
        _translate.BeginAnimation(TranslateTransform.XProperty, null);
        _translate.X = 0;
        _isMarqueeMode = false;
        _isRewinding = false;
        _textBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        InvalidateMeasure();
        InvalidateArrange();
    }

    private void CancelTimer()
    {
        if (_delayTimer is null) return;
        _delayTimer.Stop();
        _delayTimer.Tick -= OnDelayTimerTick;
        _delayTimer.Tag = null;
    }
}
