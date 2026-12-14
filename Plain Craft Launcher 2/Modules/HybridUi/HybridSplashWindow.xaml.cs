using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace PCL;

/// <summary>
/// 运行在独立 STA 线程上的星遥主题启动加载窗口，在主线程初始化期间保持流畅星月动画并与主窗口无缝接力。
/// </summary>
public partial class HybridSplashWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private bool _dismissing;
    private DispatcherTimer? _dismissTimer;

    public HybridSplashWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            EmblemRoot.Opacity = 1;
            EmblemScale.ScaleX = 1;
            EmblemScale.ScaleY = 1;
            OrbitScale.ScaleX = 1;
            OrbitScale.ScaleY = 1;
            MoonRotation.Angle = 0;
            StarPath.Opacity = 1;
            StarScale.ScaleX = 1;
            StarScale.ScaleY = 1;
            StarRotation.Angle = 0;
            return;
        }

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeQuartOut = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var easeSine = new SineEase { EasingMode = EasingMode.EaseInOut };

        EmblemRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });
        var rootScaleIn = new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = easeQuartOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        EmblemScale.BeginAnimation(ScaleTransform.ScaleXProperty, rootScaleIn);
        EmblemScale.BeginAnimation(ScaleTransform.ScaleYProperty, rootScaleIn.Clone());

        var orbitScaleIn = new DoubleAnimation(0.95, 1, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = easeQuartOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        OrbitScale.BeginAnimation(ScaleTransform.ScaleXProperty, orbitScaleIn);
        OrbitScale.BeginAnimation(ScaleTransform.ScaleYProperty, orbitScaleIn.Clone());

        MoonRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-6, 0, TimeSpan.FromMilliseconds(360))
        {
            EasingFunction = easeQuartOut,
            FillBehavior = FillBehavior.HoldEnd
        });

        var starDelay = TimeSpan.FromMilliseconds(60);
        StarPath.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            BeginTime = starDelay,
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });
        var starScaleIn = new DoubleAnimation(0.65, 1, TimeSpan.FromMilliseconds(280))
        {
            BeginTime = starDelay,
            EasingFunction = easeQuartOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        StarScale.BeginAnimation(ScaleTransform.ScaleXProperty, starScaleIn);
        StarScale.BeginAnimation(ScaleTransform.ScaleYProperty, starScaleIn.Clone());
        StarRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(320))
        {
            BeginTime = starDelay,
            EasingFunction = easeQuartOut,
            FillBehavior = FillBehavior.HoldEnd
        });

        OrbitRotation.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(-24, 336, TimeSpan.FromMilliseconds(2600))
            {
                RepeatBehavior = RepeatBehavior.Forever
            });

        var breatheDelay = TimeSpan.FromMilliseconds(360);
        StarPath.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.86, TimeSpan.FromMilliseconds(1500))
        {
            BeginTime = breatheDelay,
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easeSine
        }, HandoffBehavior.Compose);
        var starBreathe = new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(1500))
        {
            BeginTime = breatheDelay,
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easeSine
        };
        StarScale.BeginAnimation(ScaleTransform.ScaleXProperty, starBreathe, HandoffBehavior.Compose);
        StarScale.BeginAnimation(ScaleTransform.ScaleYProperty, starBreathe.Clone(), HandoffBehavior.Compose);
    }

    internal void DismissAnimated(double speedScale)
    {
        if (_dismissing) return;
        _dismissing = true;

        if (!SystemParameters.ClientAreaAnimation)
        {
            CloseAndShutdown();
            return;
        }

        var scale = double.IsFinite(speedScale) && speedScale > 0 ? Math.Clamp(speedScale, 0.25, 4.0) : 1.0;
        var durationMs = Math.Max(70, (int)Math.Round(180 / scale));
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        var currentOpacity = Math.Clamp(EmblemRoot.Opacity, 0, 1);
        var currentScale = double.IsFinite(EmblemScale.ScaleX) && EmblemScale.ScaleX > 0.5 ? EmblemScale.ScaleX : 1.0;
        var currentOrbit = double.IsFinite(OrbitRotation.Angle) ? OrbitRotation.Angle : 0.0;

        EmblemRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(currentOpacity, 0, duration)
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });
        var scaleOut = new DoubleAnimation(currentScale, 1.05, duration)
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        EmblemScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleOut);
        EmblemScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleOut.Clone());
        OrbitRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(currentOrbit, currentOrbit + 20, duration)
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        });

        _dismissTimer?.Stop();
        _dismissTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(durationMs + 24)
        };
        _dismissTimer.Tick += (_, _) => CloseAndShutdown();
        _dismissTimer.Start();
    }

    internal void CloseAndShutdown()
    {
        _dismissTimer?.Stop();
        _dismissTimer = null;
        try
        {
            if (IsVisible) Hide();
            Close();
        }
        catch
        {
            // 忽略退出竞态异常
        }
        finally
        {
            Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}

/// <summary>
/// 管理独立 STA 线程上的星遥启动加载闪屏，防止与主 UI 线程相互阻塞。
/// </summary>
internal static class HybridSplashHost
{
    private static readonly object Sync = new();
    private static bool _started;
    private static bool _dismissed;
    private static double _pendingSpeed = 1.0;
    private static bool _closeImmediately;
    private static Dispatcher? _dispatcher;
    private static HybridSplashWindow? _window;

    /// <summary>
    /// 当前是否由星月加载闪屏接管了启动阶段。
    /// </summary>
    public static bool WasShown
    {
        get
        {
            lock (Sync) return _started;
        }
    }

    /// <summary>
    /// 在独立 STA 后台线程上立即显示星遥启动加载卡片。
    /// </summary>
    public static void Show()
    {
        lock (Sync)
        {
            if (_started || _dismissed) return;
            _started = true;
        }

        var thread = new Thread(() =>
        {
            try
            {
                lock (Sync)
                {
                    if (_dismissed) return;
                }

                var dispatcher = Dispatcher.CurrentDispatcher;
                var window = new HybridSplashWindow();
                var immediateClose = false;
                var shouldDismiss = false;
                var dismissSpeed = 1.0;

                lock (Sync)
                {
                    _dispatcher = dispatcher;
                    _window = window;
                    if (_dismissed)
                    {
                        shouldDismiss = true;
                        immediateClose = _closeImmediately;
                        dismissSpeed = _pendingSpeed;
                    }
                }

                if (immediateClose)
                {
                    window.CloseAndShutdown();
                    return;
                }

                window.Show();
                if (shouldDismiss)
                    window.DismissAnimated(dismissSpeed);

                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "星遥启动加载窗口运行异常", ModBase.LogLevel.Debug);
            }
            finally
            {
                lock (Sync)
                {
                    _window = null;
                    _dispatcher = null;
                }
            }
        })
        {
            Name = "PCL-MOON Splash",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>
    /// 平滑退场关闭加载闪屏，返回此次启动前是否展示过该闪屏。
    /// </summary>
    public static bool Dismiss(double speedScale = 1.0)
    {
        Dispatcher? dispatcher;
        HybridSplashWindow? window;
        bool wasShown;

        lock (Sync)
        {
            wasShown = _started;
            if (_dismissed) return wasShown;
            _dismissed = true;
            _pendingSpeed = speedScale;
            dispatcher = _dispatcher;
            window = _window;
        }

        if (dispatcher is not null && window is not null && !dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(() => window.DismissAnimated(speedScale));

        return wasShown;
    }

    /// <summary>
    /// 异常或强制退出时立刻关闭闪屏，避免遮挡错误弹窗。
    /// </summary>
    public static void CloseImmediately()
    {
        Dispatcher? dispatcher;
        HybridSplashWindow? window;

        lock (Sync)
        {
            _dismissed = true;
            _closeImmediately = true;
            dispatcher = _dispatcher;
            window = _window;
        }

        if (dispatcher is not null && window is not null && !dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(() => window.CloseAndShutdown());
    }
}
