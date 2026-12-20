using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace PCL;

/// <summary>
/// 星遥主题窗口启闭过渡光幕（星月启幕 / 星月归寂），平时隐藏且不拦截鼠标事件。
/// </summary>
public partial class HybridWindowTransition : UserControl
{
    private const double RevealCoreRatio = 0.72;
    private int _generation;
    private bool _isThemeTransitionActive;
    private DispatcherTimer? _finishTimer;

    public bool IsThemeTransitionActive => _isThemeTransitionActive;

    public HybridWindowTransition()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 暂时覆盖切换前的窗口画面，等待新主题资源就位后由 <see cref="RevealThemeSnapshot"/> 播完揭幕过渡。
    /// </summary>
    public int HoldThemeSnapshot(ImageSource snapshot, double speedScale)
    {
        var generation = ResetForPlay();
        var scale = ClampSpeed(speedScale);
        _isThemeTransitionActive = true;
        Visibility = Visibility.Visible;

        Veil.Opacity = 0;
        Emblem.Opacity = 0;
        TopBeam.Opacity = 0;
        ThemeHalo.Opacity = 0;
        ThemeHalo.Fill = null;
        ThemeHalo.Visibility = Visibility.Collapsed;

        ThemeSnapshot.OpacityMask = null;
        ThemeSnapshot.Opacity = 1;
        ThemeSnapshot.Source = snapshot;
        ThemeSnapshot.Visibility = Visibility.Visible;

        // 兜底保护：ContextIdle 优先级低于 CommitThemeTransition 的 Loaded，防止重载帧期间兜底提前取消揭幕
        ScheduleFinish(generation, TimeSpan.FromMilliseconds(2000), Stop, DispatcherPriority.ContextIdle);
        return generation;
    }

    /// <summary>
    /// 从触发原点以月晕羽化波纹揭幕新主题，并辅以顶缘主题流光扫过。
    /// </summary>
    public void RevealThemeSnapshot(int generation, Point origin, Size viewportSize, bool targetIsDark, double speedScale)
    {
        if (generation != _generation || ThemeSnapshot.Source is null) return;

        var scale = ClampSpeed(speedScale);
        var width = Math.Max(1d, viewportSize.Width);
        var height = Math.Max(1d, viewportSize.Height);
        var clampedOrigin = new Point(Math.Clamp(origin.X, 0d, width), Math.Clamp(origin.Y, 0d, height));
        var endRadius = ComputeRevealEndRadius(clampedOrigin, new Size(width, height));

        var revealEase = new PowerEase { Power = 2.6, EasingMode = EasingMode.EaseOut };
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeInOut = new SineEase { EasingMode = EasingMode.EaseInOut };

        var maskBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Pad,
            Center = clampedOrigin,
            GradientOrigin = clampedOrigin,
            RadiusX = 1d,
            RadiusY = 1d
        };
        maskBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00));
        maskBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), RevealCoreRatio));
        maskBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF), 0.86));
        maskBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 1.00));
        ThemeSnapshot.OpacityMask = maskBrush;

        var haloBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Pad,
            Center = clampedOrigin,
            GradientOrigin = clampedOrigin,
            RadiusX = 1d,
            RadiusY = 1d
        };
        if (targetIsDark)
        {
            // 切向晦夜月金：沉暖流金微晕收拢入夜
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xB9, 0x42), 0.64));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x42, 0xFF, 0xB9, 0x42), 0.78));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x1E, 0xC9, 0x8B, 0x2E), 0.88));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x11, 0x13, 0x15), 1.00));
        }
        else
        {
            // 切向霜月清晖：清晖暖月白交融淡霜蓝外晕
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.64));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x46, 0xFF, 0xF6, 0xE5), 0.78));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x28, 0xDC, 0xE8, 0xF8), 0.88));
            haloBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xDC, 0xE8, 0xF8), 1.00));
        }
        ThemeHalo.Fill = haloBrush;
        ThemeHalo.Opacity = 0;
        ThemeHalo.Visibility = Visibility.Visible;

        var radiusAnim = new DoubleAnimation(1d, endRadius, Duration(520, scale))
        {
            EasingFunction = revealEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        maskBrush.BeginAnimation(RadialGradientBrush.RadiusXProperty, radiusAnim);
        maskBrush.BeginAnimation(RadialGradientBrush.RadiusYProperty, radiusAnim.Clone());
        haloBrush.BeginAnimation(RadialGradientBrush.RadiusXProperty, radiusAnim.Clone());
        haloBrush.BeginAnimation(RadialGradientBrush.RadiusYProperty, radiusAnim.Clone());

        // 尾段轻淡收束，防止极端宽高比下角落残影
        ThemeSnapshot.BeginAnimation(OpacityProperty, new DoubleAnimation(1d, 0d, Duration(140, scale))
        {
            BeginTime = Delay(380, scale),
            EasingFunction = easeInOut,
            FillBehavior = FillBehavior.HoldEnd
        });

        var haloOpacity = new DoubleAnimationUsingKeyFrames();
        haloOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        haloOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(Delay(65, scale)), easeOut));
        haloOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.65, KeyTime.FromTimeSpan(Delay(340, scale))));
        haloOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Delay(520, scale)), easeInOut));
        ThemeHalo.BeginAnimation(OpacityProperty, haloOpacity);

        // 顶缘 1.5px 主题光轨：浅色从左向右拂晓，深色从右向左归夜
        ApplyTopBeamPalette(isFrostMoon: !targetIsDark);
        TopBeamScale.ScaleX = 1;
        var beamFrom = targetIsDark ? 1d : -1d;
        var beamTo = targetIsDark ? -1d : 1d;
        TopBeamShift.X = beamFrom;
        TopBeam.Opacity = 0;
        TopBeamShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(beamFrom, beamTo, Duration(460, scale))
        {
            EasingFunction = easeInOut
        });
        var beamOpacity = new DoubleAnimationUsingKeyFrames();
        beamOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        beamOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0.9, KeyTime.FromTimeSpan(Delay(100, scale)), easeOut));
        beamOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Delay(460, scale)), easeInOut));
        TopBeam.BeginAnimation(OpacityProperty, beamOpacity);

        ScheduleFinish(generation, Delay(540, scale), Stop);
    }

    internal static double ComputeRevealEndRadius(Point origin, Size viewportSize)
    {
        var dx = Math.Max(origin.X, Math.Max(0d, viewportSize.Width - origin.X));
        var dy = Math.Max(origin.Y, Math.Max(0d, viewportSize.Height - origin.Y));
        var maxDistance = Math.Sqrt(dx * dx + dy * dy);
        return (maxDistance + 24d) / RevealCoreRatio;
    }

    /// <summary>
    /// 播放启动器启动时的星月启幕或闪屏接力流光。
    /// </summary>
    /// <param name="speedScale">动画速度倍率。</param>
    /// <param name="hadSplash">此前是否已由独立星月闪屏承接加载阶段；若为 true 则以轻盈流金扫光接力，避免重复叠显第二个星月徽记。</param>
    /// <param name="onCompleted">动画结束回调。</param>
    public void PlayStartup(double speedScale, bool hadSplash = false, Action? onCompleted = null)
    {
        var generation = ResetForPlay();
        var scale = ClampSpeed(speedScale);
        ApplyTopBeamPalette(isFrostMoon: false);
        Visibility = Visibility.Visible;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeQuintOut = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var easeInOut = new SineEase { EasingMode = EasingMode.EaseInOut };

        if (hadSplash)
        {
            Emblem.Opacity = 0;

            Veil.Opacity = 0.14;
            Veil.BeginAnimation(OpacityProperty, new DoubleAnimation(0.14, 0, Duration(320, scale))
            {
                EasingFunction = easeOut,
                FillBehavior = FillBehavior.HoldEnd
            });

            TopBeamScale.ScaleX = 1;
            TopBeamShift.X = -1;
            TopBeam.Opacity = 0;
            TopBeamShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-1, 1, Duration(540, scale))
            {
                EasingFunction = easeInOut
            });
            var beamOpacity = new DoubleAnimationUsingKeyFrames();
            beamOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            beamOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(Delay(120, scale)), easeOut));
            beamOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Delay(540, scale)), easeInOut));
            TopBeam.BeginAnimation(OpacityProperty, beamOpacity);

            ScheduleFinish(generation, Delay(560, scale), () =>
            {
                Stop();
                onCompleted?.Invoke();
            });
            return;
        }

        // 无闪屏直启模式：在主窗体内呈现完整的星月启幕与顶缘流金扫光
        Veil.Opacity = 0.88;
        Veil.BeginAnimation(OpacityProperty, new DoubleAnimation(0.88, 0, Duration(320, scale))
        {
            BeginTime = Delay(170, scale),
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });

        TopBeamScale.ScaleX = 1;
        TopBeamShift.X = -1;
        TopBeam.Opacity = 0;
        TopBeamShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-1, 1, Duration(560, scale))
        {
            EasingFunction = easeInOut
        });
        var fullBeamOpacity = new DoubleAnimationUsingKeyFrames();
        fullBeamOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fullBeamOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0.96, KeyTime.FromTimeSpan(Delay(130, scale)), easeOut));
        fullBeamOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Delay(560, scale)), easeInOut));
        TopBeam.BeginAnimation(OpacityProperty, fullBeamOpacity);

        Emblem.Opacity = 0;
        EmblemScale.ScaleX = 0.90;
        EmblemScale.ScaleY = 0.90;
        EmblemOffset.Y = 6;
        OrbitRotation.Angle = -28;

        var emblemOpacity = new DoubleAnimationUsingKeyFrames();
        emblemOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        emblemOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(Delay(140, scale)), easeOut));
        emblemOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(Delay(240, scale))));
        emblemOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Delay(470, scale)), easeInOut));
        Emblem.BeginAnimation(OpacityProperty, emblemOpacity);

        var scaleAnim = new DoubleAnimation(0.90, 1.07, Duration(470, scale))
        {
            EasingFunction = easeQuintOut
        };
        EmblemScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        EmblemScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim.Clone());
        EmblemOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, -5, Duration(470, scale))
        {
            EasingFunction = easeOut
        });
        OrbitRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-28, 28, Duration(500, scale))
        {
            EasingFunction = easeQuintOut
        });

        ScheduleFinish(generation, Delay(580, scale), () =>
        {
            Stop();
            onCompleted?.Invoke();
        });
    }

    /// <summary>
    /// 播放启动器关闭时的星月归寂与顶缘流金收敛。
    /// </summary>
    public void PlayShutdown(double speedScale)
    {
        ResetForPlay();
        var scale = ClampSpeed(speedScale);
        ApplyTopBeamPalette(isFrostMoon: false);
        Visibility = Visibility.Visible;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        // 夜幕：柔和合拢覆上深炭微光
        Veil.Opacity = 0;
        Veil.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.72, Duration(190, scale))
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });

        // 顶缘流金光轨：居中点亮并向中心收束消散
        TopBeamShift.X = 0;
        TopBeamScale.ScaleX = 1;
        TopBeam.Opacity = 0.85;
        TopBeamScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.14, Duration(240, scale))
        {
            EasingFunction = easeIn,
            FillBehavior = FillBehavior.HoldEnd
        });
        TopBeam.BeginAnimation(OpacityProperty, new DoubleAnimation(0.85, 0, Duration(240, scale))
        {
            EasingFunction = easeIn,
            FillBehavior = FillBehavior.HoldEnd
        });

        // 星月徽记：浮现并缓缓回旋微缩归寂
        Emblem.Opacity = 0;
        EmblemScale.ScaleX = 1.05;
        EmblemScale.ScaleY = 1.05;
        EmblemOffset.Y = -4;
        OrbitRotation.Angle = 18;

        var emblemOpacity = new DoubleAnimationUsingKeyFrames();
        emblemOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        emblemOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(Delay(110, scale)), easeOut));
        emblemOpacity.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Delay(275, scale)), easeIn));
        Emblem.BeginAnimation(OpacityProperty, emblemOpacity);

        var scaleAnim = new DoubleAnimation(1.05, 0.88, Duration(275, scale))
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        EmblemScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        EmblemScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim.Clone());
        EmblemOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4, 6, Duration(275, scale))
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });
        OrbitRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(18, -16, Duration(275, scale))
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });
    }

    /// <summary>
    /// 立即停止所有过渡动画并隐藏光幕。
    /// </summary>
    public void Stop()
    {
        _generation++;
        _isThemeTransitionActive = false;
        _finishTimer?.Stop();
        _finishTimer = null;
        ClearAnimations();
        ClearThemeSnapshot();
        Veil.Opacity = 0;
        TopBeam.Opacity = 0;
        TopBeamScale.ScaleX = 1;
        TopBeamShift.X = -1;
        Emblem.Opacity = 0;
        EmblemScale.ScaleX = 1;
        EmblemScale.ScaleY = 1;
        EmblemOffset.Y = 0;
        OrbitRotation.Angle = 0;
        Visibility = Visibility.Collapsed;
    }

    private int ResetForPlay()
    {
        _generation++;
        _isThemeTransitionActive = false;
        _finishTimer?.Stop();
        _finishTimer = null;
        ClearAnimations();
        ClearThemeSnapshot();
        return _generation;
    }

    private void ClearThemeSnapshot()
    {
        ThemeSnapshot.BeginAnimation(OpacityProperty, null);
        ThemeSnapshot.Opacity = 0;
        ThemeSnapshot.OpacityMask = null;
        ThemeSnapshot.Source = null;
        ThemeSnapshot.Visibility = Visibility.Collapsed;
        ThemeHalo.BeginAnimation(OpacityProperty, null);
        ThemeHalo.Opacity = 0;
        ThemeHalo.Fill = null;
        ThemeHalo.Visibility = Visibility.Collapsed;
    }

    private void ApplyTopBeamPalette(bool isFrostMoon)
    {
        if (isFrostMoon)
        {
            TopBeamStop0.Color = Color.FromArgb(0x00, 0xC9, 0x8B, 0x2E);
            TopBeamStop1.Color = Color.FromArgb(0x9E, 0xC9, 0x8B, 0x2E);
            TopBeamStop2.Color = Color.FromArgb(0xF2, 0xFF, 0xF8, 0xEA);
            TopBeamStop3.Color = Color.FromArgb(0x9E, 0x9F, 0xB6, 0xD4);
            TopBeamStop4.Color = Color.FromArgb(0x00, 0x9F, 0xB6, 0xD4);
        }
        else
        {
            TopBeamStop0.Color = Color.FromArgb(0x00, 0xD6, 0xB4, 0x78);
            TopBeamStop1.Color = Color.FromArgb(0xA8, 0xD6, 0xB4, 0x78);
            TopBeamStop2.Color = Color.FromArgb(0xEC, 0xEA, 0xD5, 0xA8);
            TopBeamStop3.Color = Color.FromArgb(0xA8, 0xD6, 0xB4, 0x78);
            TopBeamStop4.Color = Color.FromArgb(0x00, 0xD6, 0xB4, 0x78);
        }
    }

    private void ClearAnimations()
    {
        Veil.BeginAnimation(OpacityProperty, null);
        TopBeam.BeginAnimation(OpacityProperty, null);
        TopBeamScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        TopBeamShift.BeginAnimation(TranslateTransform.XProperty, null);
        Emblem.BeginAnimation(OpacityProperty, null);
        EmblemScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        EmblemScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        EmblemOffset.BeginAnimation(TranslateTransform.YProperty, null);
        OrbitRotation.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private void ScheduleFinish(int generation, TimeSpan delay, Action callback, DispatcherPriority priority = DispatcherPriority.Render)
    {
        _finishTimer?.Stop();
        _finishTimer = new DispatcherTimer(priority, Dispatcher) { Interval = delay };
        _finishTimer.Tick += (_, _) =>
        {
            _finishTimer?.Stop();
            _finishTimer = null;
            if (generation == _generation) callback();
        };
        _finishTimer.Start();
    }

    private static double ClampSpeed(double speedScale)
        => double.IsFinite(speedScale) && speedScale > 0 ? Math.Clamp(speedScale, 0.25, 4.0) : 1.0;

    private static TimeSpan Delay(int baseMs, double speedScale)
        => TimeSpan.FromMilliseconds(Math.Max(16, Math.Round(baseMs / speedScale)));

    private static Duration Duration(int baseMs, double speedScale)
        => new(Delay(baseMs, speedScale));
}
