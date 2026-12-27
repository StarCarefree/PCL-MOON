using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PCL.Core.UI;
using PCL.Core.UI.WebHost;

namespace PCL;

/// <summary>纯原生 WPF 浏览页控制器，完全替代 WebView2 多进程宿主。</summary>
internal sealed class NativeBrowseController : IDisposable
{
    private HybridBrowseView? _view;
    private LauncherLibrary? _library;
    private BrowseDataService? _service;
    private FormMain? _form;
    private DispatcherTimer? _timer;
    private CancellationTokenSource? _idleTrimCts;
    private bool _hostBackground;
    private bool _disposed;

    public bool IsAttached => _view is not null;
    public bool IsPresented { get; private set; }
    public bool IsQuarkOverlayPresented { get; private set; }
    internal LauncherLibrary Library { get { _library ??= new LauncherLibrary(); return _library; } }
    public bool HasKeyboardFocus => (IsPresented || IsQuarkOverlayPresented) && (_view?.IsKeyboardFocusWithin ?? false);

    public static bool RequestedByArguments(System.Collections.Generic.IEnumerable<string> args) =>
        WebView2RuntimePlan.UseWebUi(args.ToArray());

    public Task AttachAsync(FormMain form)
    {
        if (_disposed) return Task.CompletedTask;
        _form = form;
        _library ??= new LauncherLibrary();
        _service ??= new BrowseDataService();
        CancelIdleTrim();

        if (_view is null)
        {
            _view = new HybridBrowseView();
            _view.Bind(form, _library, _service);
            form.PanBrowse.Children.Add(_view);
            form.Closed += OnClosed;
        }

        IsPresented = true;
        IsQuarkOverlayPresented = false;
        form.SetBrowseVisible(true);
        _view.OnPresented();
        _view.Focus();

        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, form.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled && !_hostBackground) _timer.Start();
        return Task.CompletedTask;
    }

    public Task OpenExternalQuarkAsync(FormMain form, PCL.Core.Minecraft.Launcher.McmodPack pack, string canonicalShareUrl)
    {
        if (PCL.Core.Minecraft.Launcher.NetdiskLinkParser.TryParseQuark(canonicalShareUrl, out var parsed))
            return OpenExternalNetdiskAsync(form, pack, parsed);
        var fallback = new PCL.Core.Minecraft.Launcher.NetdiskShareLink(
            PCL.Core.Minecraft.Launcher.NetdiskProviderKind.Quark, canonicalShareUrl, "");
        return OpenExternalNetdiskAsync(form, pack, fallback);
    }

    public Task OpenExternalNetdiskAsync(
        FormMain form,
        PCL.Core.Minecraft.Launcher.McmodPack pack,
        PCL.Core.Minecraft.Launcher.NetdiskShareLink link)
    {
        if (_disposed) return Task.CompletedTask;
        _form = form;
        _library ??= new LauncherLibrary();
        _service ??= new BrowseDataService();
        CancelIdleTrim();

        if (_view is null)
        {
            _view = new HybridBrowseView();
            _view.Bind(form, _library, _service);
            form.PanBrowse.Children.Add(_view);
            form.Closed += OnClosed;
        }

        IsQuarkOverlayPresented = true;
        form.SetBrowseOverlayVisible(true);
        var label = link.Kind switch
        {
            PCL.Core.Minecraft.Launcher.NetdiskProviderKind.Pan123 => "123 网盘",
            PCL.Core.Minecraft.Launcher.NetdiskProviderKind.Baidu => "百度网盘",
            _ => "夸克网盘"
        };
        var item = BrowseItem.FromMcmodPack(pack with
        {
            Links = [.. pack.Links, new PCL.Core.Minecraft.Launcher.McmodLink(label, link.CanonicalUrl)]
        }, isDetail: true);
        _view.OpenStandaloneNetdisk(item, link);
        return Task.CompletedTask;
    }

    public Task OpenStandaloneNetdiskFileAsync(
        FormMain form,
        PCL.Core.Minecraft.Launcher.NetdiskShareLink link,
        string targetFolder)
    {
        if (_disposed) return Task.CompletedTask;
        _form = form;
        _library ??= new LauncherLibrary();
        _service ??= new BrowseDataService();
        CancelIdleTrim();

        if (_view is null)
        {
            _view = new HybridBrowseView();
            _view.Bind(form, _library, _service);
            form.PanBrowse.Children.Add(_view);
            form.Closed += OnClosed;
        }

        IsQuarkOverlayPresented = true;
        form.SetBrowseOverlayVisible(true);
        _view.OpenStandaloneNetdiskFile(link, targetFolder);
        return Task.CompletedTask;
    }

    internal void HideStandaloneQuarkOverlay()
    {
        IsQuarkOverlayPresented = false;
        if (!IsPresented)
        {
            _form?.SetBrowseOverlayVisible(false);
            ScheduleIdleTrim(deep: true, TimeSpan.FromSeconds(15));
        }
    }

    public async Task OpenServerPluginsAsync(FormMain form, string minecraftVersion)
    {
        await AttachAsync(form);
        _view?.OpenPluginBrowse(minecraftVersion);
    }

    public void Hide()
    {
        IsPresented = false;
        CancelIdleTrim();
        _timer?.Stop();
        _view?.OnHidden();
        _form?.SetBrowseVisible(false);
        ScheduleIdleTrim(deep: false, TimeSpan.FromSeconds(45));
    }

    public bool TryHandleEscape() => (IsPresented || IsQuarkOverlayPresented) && (_view?.TryHandleEscape() ?? false);

    public void OnHostVisibilityChanged(bool isBackground)
    {
        if (_disposed) return;
        _hostBackground = isBackground;
        if (isBackground)
        {
            _timer?.Stop();
            ScheduleIdleTrim(deep: true, TimeSpan.FromSeconds(60));
        }
        else if (IsPresented)
        {
            CancelIdleTrim();
            _timer?.Start();
            _view?.RefreshFromHost();
        }
    }

    public void SyncTheme() => _view?.SyncTheme();

    public async Task CheckPackUpdatesOnceAsync()
    {
        if (_disposed) return;
        _library ??= new LauncherLibrary();
        await _library.CheckManagedOnceAsync();
    }

    public bool TryTakeCheckNotice(out string text, out HintType type)
    {
        text = "";
        type = HintType.Info;
        return _library?.TryTakeCheckNotice(out text, out type) == true;
    }

    internal void RefreshNow() => _view?.RefreshFromHost();

    /// <summary>分层回收：浅回收仅释放视觉树与位图，深回收连同文本缓存一并清空。</summary>
    public void TrimMemory() => TrimMemory(deep: true);

    public void TrimMemory(bool deep)
    {
        if (_disposed || (IsPresented && !_hostBackground)) return;
        _view?.TrimVisualTrees(clearDataSnapshot: deep);
        if (deep)
        {
            _service?.CancelPending();
            _service?.TrimCaches();
            BrowseImageLoader.TrimMemoryCache();
        }
    }

    private void ScheduleIdleTrim(bool deep, TimeSpan delay)
    {
        CancelIdleTrim();
        if (_disposed || _view is null) return;
        var cts = new CancellationTokenSource();
        _idleTrimCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
                if (token.IsCancellationRequested || _disposed || _form is null) return;
                await _form.Dispatcher.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested && !_disposed && ((!IsPresented && !IsQuarkOverlayPresented) || _hostBackground))
                        TrimMemory(deep);
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private void CancelIdleTrim()
    {
        _idleTrimCts?.Cancel();
        _idleTrimCts?.Dispose();
        _idleTrimCts = null;
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsPresented || _form is not { } form ||
            form.WindowState == WindowState.Minimized || form.Hidden ||
            form.PanMsgBackground.Visibility == Visibility.Visible)
            return;
        try
        {
            _view?.RefreshFromHost();
            if (_library is not null) await _library.RefreshIfNeededAsync(form);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "刷新原生浏览页失败", ModBase.LogLevel.Debug);
        }
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelIdleTrim();
        if (_timer is not null) { _timer.Stop(); _timer.Tick -= OnTick; _timer = null; }
        if (_form is not null)
        {
            _form.Closed -= OnClosed;
            if (_view is not null) _form.PanBrowse.Children.Remove(_view);
        }
        _view?.DisposeResources();
        _view = null;
        _service?.Dispose();
        _service = null;
        _library?.Dispose();
        _library = null;
        _form = null;
    }
}
