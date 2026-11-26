using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PCL.Core.App.IoC;
using PCL.Core.UI.Animation.Animatable;
using PCL.Core.UI.Animation.Clock;
using PCL.Core.UI.Animation.UIAccessProvider;
using PCL.Core.UI.Animation.ValueProcessor;
using PCL.Core.Utils.Threading;

namespace PCL.Core.UI.Animation.Core;

[LifecycleService(LifecycleState.WindowCreating)]
public sealed class AnimationService : GeneralService
{
    #region Lifecycle

    private static LifecycleContext? _context;
    private static LifecycleContext Context => _context!;

    private AnimationService() : base("animation", "动画")
    {
        _context = ServiceContext;
    }
    
    public override void Start()
    {
        _Initialize();
    }

    public override void Stop()
    {
        _Uninitialize();
    }

    #endregion

    private static void _RegisterValueProcessors()
    {
        // 在这里注册所有的 ValueProcessor
        ValueProcessorManager.Register(new DoubleValueProcessor());
        ValueProcessorManager.Register(new MatrixValueProcessor());
        ValueProcessorManager.Register(new NColorValueProcessor());
        ValueProcessorManager.Register(new NRotateTransformValueProcessor());
        ValueProcessorManager.Register(new NScaleTransformValueProcessor());
        ValueProcessorManager.Register(new PointValueProcessor());
        ValueProcessorManager.Register(new ThicknessValueProcessor());
    }

    private static Channel<(IAnimation Animation, IAnimatable Target)> _animationChannel = null!;
    private static Channel<(IAnimationFrame Frame, IAnimation Source)> _frameChannel = null!;
    private static ConcurrentDictionary<string, IAnimation> _namedAnimations = new();
    private static IClock? _clock;
    private static AsyncCountResetEvent _resetEvent = null!;
    private static int _taskCount;
    private static CancellationTokenSource _cts = null!;
    private static readonly object _StartLock = new();
    private static readonly object _ClockLock = new();
    private static bool _workersStarted;
    private static int _activeAnimations;

    public static int Fps { get; set; } = 60;
    public static double Scale { get; set; } = 0.1d;

    public static IUIAccessProvider UIAccessProvider { get; private set; } = null!;

    private static void _Initialize()
    {
        _animationChannel = Channel.CreateUnbounded<(IAnimation, IAnimatable)>();
        _frameChannel = Channel.CreateUnbounded<(IAnimationFrame, IAnimation)>();
        _cts = new CancellationTokenSource();
        _resetEvent = new AsyncCountResetEvent();
        _workersStarted = false;
        _activeAnimations = 0;
        _clock = null;

        _RegisterValueProcessors();

        UIAccessProvider = new WpfUIAccessProvider(Lifecycle.CurrentApplication.Dispatcher);
    }

    private static void _EnsureWorkersStarted()
    {
        if (Volatile.Read(ref _workersStarted)) return;

        lock (_StartLock)
        {
            if (_workersStarted || _cts is null || _cts.IsCancellationRequested) return;

            // 限制动画计算并发度，避免在多核机器上空转过多线程池线程
            _taskCount = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);
            Context.Info($"以最多 {_taskCount} 个线程初始化动画计算 Task");

            var token = _cts.Token;
            _clock = new WinMMClock(Fps);
            _clock.Tick += ClockOnTick;

            _ = UIAccessProvider.InvokeAsync(async () =>
            {
                try
                {
                    while (await _frameChannel.Reader.WaitToReadAsync(token))
                    {
                        while (_frameChannel.Reader.TryRead(out var item))
                        {
                            if (item.Source.Status == AnimationStatus.Canceled)
                                continue;

                            item.Frame.GetAction()();
                        }

                        await Task.Yield();
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            });

            for (var i = 0; i < _taskCount; i++)
            {
                _ = Task.Run(() => _AnimationComputeTaskAsync(token));
            }

            Volatile.Write(ref _workersStarted, true);
        }
    }

    private static void _SyncClockState()
    {
        lock (_ClockLock)
        {
            if (_clock is null) return;
            if (Volatile.Read(ref _activeAnimations) > 0)
            {
                if (!_clock.IsRunning) _clock.Start();
            }
            else if (_clock.IsRunning)
            {
                _clock.Stop();
            }
        }
    }

    private static void _Uninitialize()
    {
        lock (_StartLock)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null!;

            lock (_ClockLock)
            {
                if (_clock is not null)
                {
                    _clock.Tick -= ClockOnTick;
                    _clock.Stop();
                    if (_clock is IDisposable disposableClock) disposableClock.Dispose();
                    _clock = null;
                }
            }

            _resetEvent?.Dispose();
            _resetEvent = null!;

            _namedAnimations.Clear();
            Volatile.Write(ref _activeAnimations, 0);
            Volatile.Write(ref _workersStarted, false);
        }
    }

    private static void ClockOnTick(object? sender, long e)
    {
        _resetEvent.Set(_taskCount);
    }

    private static async Task _AnimationComputeTaskAsync(CancellationToken token)
    {
        var animationList = new List<(IAnimation Animation, IAnimatable Target)>(8);

        try
        {
            while (!token.IsCancellationRequested)
            {
                while (_animationChannel.Reader.TryRead(out var animation))
                {
                    animationList.Add(animation);
                }

                // 无活跃动画时挂起在 Channel 上，避免被 60Hz 时钟空唤醒
                if (animationList.Count == 0)
                {
                    if (!await _animationChannel.Reader.WaitToReadAsync(token)) break;
                    continue;
                }

                for (var i = animationList.Count - 1; i >= 0; i--)
                {
                    var animationEntry = animationList[i];

                    if (animationEntry.Animation.Status is AnimationStatus.Canceled or AnimationStatus.Completed)
                    {
                        animationEntry.Animation.RaiseCompleted();

                        if (!string.IsNullOrEmpty(animationEntry.Animation.Name))
                        {
                            ((ICollection<KeyValuePair<string, IAnimation>>)_namedAnimations)
                                .Remove(new KeyValuePair<string, IAnimation>(animationEntry.Animation.Name, animationEntry.Animation));
                        }

                        animationList.RemoveAt(i);
                        if (Interlocked.Decrement(ref _activeAnimations) <= 0)
                        {
                            Interlocked.Exchange(ref _activeAnimations, 0);
                            _SyncClockState();
                        }
                        continue;
                    }

                    var frame = animationEntry.Animation.ComputeNextFrame(animationEntry.Target);
                    if (frame is null) continue;
                    _frameChannel.Writer.TryWrite((frame, animationEntry.Animation));
                    animationEntry.Animation.CurrentFrame++;
                }

                if (animationList.Count > 0)
                {
                    await _resetEvent.WaitAsync();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private static void _HandleNamedAnimationConflict(IAnimation animation)
    {
        if (string.IsNullOrEmpty(animation.Name)) return;

        _namedAnimations.AddOrUpdate(
            animation.Name,
            animation,
            (_, existingAnimation) =>
            {
                existingAnimation.Cancel();
                return animation;
            });
    }

    internal static Task PushAnimationAsync(IAnimation animation, IAnimatable target)
    {
        _EnsureWorkersStarted();
        _HandleNamedAnimationConflict(animation);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        animation.Completed += (_, _) => tcs.SetResult();

        if (Interlocked.Increment(ref _activeAnimations) == 1) _SyncClockState();
        _animationChannel.Writer.TryWrite((animation, target));
        return tcs.Task;
    }

    internal static void PushAnimationFireAndForget(IAnimation animation, IAnimatable target)
    {
        _EnsureWorkersStarted();
        _HandleNamedAnimationConflict(animation);

        if (Interlocked.Increment(ref _activeAnimations) == 1) _SyncClockState();
        _animationChannel.Writer.TryWrite((animation, target));
    }

    public static void CancelAnimationByName(string name)
    {
        if (_namedAnimations.TryRemove(name, out var animation))
        {
            animation.Cancel();
        }
    }
}