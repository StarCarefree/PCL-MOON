using System;
using System.Collections;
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
    private bool _isMarqueeMode;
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

        Loaded += (_, _) => SyncTextProperties();
        Unloaded += (_, _) => HardReset();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) HardReset();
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
                    control.ScheduleStart();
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
        _fullTextWidth = _textBlock.DesiredSize.Width;
        var height = _textBlock.DesiredSize.Height;

        if (!_isMarqueeMode && !double.IsInfinity(availableSize.Width))
            _textBlock.Measure(availableSize);

        var width = double.IsInfinity(availableSize.Width)
            ? _fullTextWidth
            : Math.Min(availableSize.Width, _fullTextWidth);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _viewportWidth = finalSize.Width;
        var arrangeWidth = _isMarqueeMode
            ? Math.Max(finalSize.Width, _fullTextWidth)
            : finalSize.Width;
        _textBlock.Arrange(new Rect(0, 0, arrangeWidth, finalSize.Height));
        return finalSize;
    }

    private bool IsOverflowing => _viewportWidth > 0 && _fullTextWidth > _viewportWidth + 1.5;

    private void ScheduleStart()
    {
        CancelTimer();
        if (!IsLoaded || !IsVisible || !IsOverflowing) return;

        var gen = ++_generation;
        _delayTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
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
        CancelTimer();
        if (_delayTimer?.Tag is not int gen || gen != _generation) return;
        if (!IsActive || !IsLoaded || !IsVisible || !IsOverflowing) return;
        StartMarquee(gen);
    }

    private void StartMarquee(int gen)
    {
        _isMarqueeMode = true;
        _textBlock.TextTrimming = TextTrimming.None;
        InvalidateMeasure();
        InvalidateArrange();

        var distance = Math.Ceiling(_fullTextWidth - _viewportWidth) + 6;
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
        if (_isMarqueeMode || Math.Abs(_translate.X) > 0.01)
            ApplyHardResetState();
    }

    private void ApplyHardResetState()
    {
        _translate.BeginAnimation(TranslateTransform.XProperty, null);
        _translate.X = 0;
        _isMarqueeMode = false;
        _textBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        InvalidateMeasure();
        InvalidateArrange();
    }

    private void CancelTimer()
    {
        if (_delayTimer is null) return;
        _delayTimer.Stop();
        _delayTimer.Tick -= OnDelayTimerTick;
    }
}
