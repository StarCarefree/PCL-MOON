using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL.Core.App;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

internal sealed partial class PackUpdateDownloadWindow
{
    internal sealed record NetdiskListItem(NetdiskShareEntry Entry)
    {
        public string DisplayName => Entry.Name;
        public bool IsDirectory => Entry.Directory;
        public string MetaText => Entry.Directory
            ? "双击进入 ›"
            : (Entry.Size > 0 ? FormatSize(Entry.Size) : "大小未知");

        public override string ToString()
        {
            if (Entry.Directory) return $"[文件夹]  {Entry.Name}";
            var size = Entry.Size > 0 ? FormatSize(Entry.Size) : "大小未知";
            return $"{Entry.Name}  ·  {size}";
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.##} MB";
            if (bytes >= 1024L) return $"{bytes / 1024d:0.##} KB";
            return $"{bytes} B";
        }
    }

    private sealed record SourceChoice(
        string DisplayName,
        PackDownloadProject? PlatformProject = null,
        McmodPack? McmodPack = null,
        string WebsiteUrl = "")
    {
        public override string ToString() => DisplayName;
    }

    private static readonly HttpClient NetdiskHttp = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromMinutes(30) };
    private static readonly HttpClient QrImageHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly QuarkOpenSessionStore _quarkStore = new(Basics.ExecutableDirectory);
    private readonly Pan123SessionStore _pan123Store = new(Basics.ExecutableDirectory);
    private readonly BaiduSessionStore _baiduStore = new(Basics.ExecutableDirectory);
    private readonly List<McmodQualifiedLink> _mcmodNetdiskLinks = [];
    private readonly Stack<string> _netdiskPathStack = new();

    private NetdiskShareLink? _activeNetdiskLink;
    private string _activeNetdiskPath = "";
    private bool _netdiskMode;

    private LauncherLibrary? _fallbackLibrary;

    private NetdiskShareFile? SelectedNetdiskFile =>
        (_netdiskList.SelectedItem as NetdiskListItem)?.Entry is { Directory: false } entry ? entry.ShareFile : null;

    private LauncherLibrary GetSharedLibrary() =>
        ModMain.frmMain?.WebUi?.Library ?? (_fallbackLibrary ??= new LauncherLibrary());

    private void SetMode(bool netdiskMode)
    {
        if (_work is not null) return;
        _netdiskMode = netdiskMode;
        _platformPanel.Visibility = netdiskMode ? Visibility.Collapsed : Visibility.Visible;
        _versions.Visibility = netdiskMode ? Visibility.Collapsed : Visibility.Visible;
        _netdiskPanel.Visibility = netdiskMode ? Visibility.Visible : Visibility.Collapsed;
        _netdiskList.Visibility = netdiskMode ? Visibility.Visible : Visibility.Collapsed;
        _btnModePlatform.SetResourceReference(FrameworkElement.StyleProperty, netdiskMode ? "Server.SegmentButton" : "Server.SegmentButtonActive");
        _btnModeNetdisk.SetResourceReference(FrameworkElement.StyleProperty, netdiskMode ? "Server.SegmentButtonActive" : "Server.SegmentButton");
        if (netdiskMode) RefreshNetdiskAccountBar();
        UpdateControls();
    }

    private void PopulateMcmodNetdiskShortcuts()
    {
        _netdiskShortcuts.Children.Clear();
        if (_mcmodNetdiskLinks.Count == 0)
        {
            _netdiskShortcuts.Visibility = Visibility.Collapsed;
            return;
        }
        _netdiskShortcuts.Visibility = Visibility.Visible;
        var label = ServerUi.Text("快捷入口：", 12, muted: true);
        label.Margin = new Thickness(0, 0, 6, 4);
        label.VerticalAlignment = VerticalAlignment.Center;
        _netdiskShortcuts.Children.Add(label);
        foreach (var link in _mcmodNetdiskLinks)
        {
            var captured = link;
            var rawLabel = (captured.Label ?? "").Trim();
            var providerTag = captured.Kind switch
            {
                McmodDownloadLinkKind.Pan123 => "123",
                McmodDownloadLinkKind.Baidu => "百度",
                _ => "夸克"
            };
            var hasKeyword = rawLabel.Contains("夸克", StringComparison.OrdinalIgnoreCase)
                || rawLabel.Contains("123", StringComparison.OrdinalIgnoreCase)
                || rawLabel.Contains("百度", StringComparison.OrdinalIgnoreCase);
            var caption = string.IsNullOrEmpty(rawLabel)
                ? $"{providerTag}网盘"
                : (hasKeyword ? rawLabel : $"{rawLabel} ({providerTag})");
            var btn = ServerUi.Button(caption, async (_, _) =>
            {
                if (!TryParseNetdiskInput(captured.Url, captured.Description, captured.Label, out var parsed)) return;
                _netdiskUrl.Text = parsed.CanonicalUrl;
                _netdiskPasscode.Text = parsed.Passcode;
                await LoadNetdiskDirectoryAsync(parsed, "", pushHistory: false);
            });
            btn.SetResourceReference(FrameworkElement.StyleProperty, "Server.ChipButton");
            btn.Margin = new Thickness(0, 0, 6, 4);
            if (!string.IsNullOrWhiteSpace(captured.Description)) btn.ToolTip = captured.Description;
            _netdiskShortcuts.Children.Add(btn);
        }
    }

    private static bool TryParseNetdiskInput(string? raw, string? description, string? label, out NetdiskShareLink link)
    {
        link = null!;
        if (!NetdiskLinkParser.TryParse(raw, out var parsed)
            || parsed.Kind is not (NetdiskProviderKind.Quark or NetdiskProviderKind.Pan123 or NetdiskProviderKind.Baidu))
            return false;
        if (string.IsNullOrEmpty(parsed.Passcode))
        {
            var pwd = NetdiskLinkParser.ExtractPasscode(description);
            if (string.IsNullOrEmpty(pwd)) pwd = NetdiskLinkParser.ExtractPasscode(label);
            if (!string.IsNullOrEmpty(pwd)) parsed = parsed.WithPasscode(pwd);
        }
        link = parsed;
        return true;
    }

    private static string NetdiskLabel(NetdiskProviderKind kind) => kind switch
    {
        NetdiskProviderKind.Quark => "夸克网盘",
        NetdiskProviderKind.Pan123 => "123 网盘",
        NetdiskProviderKind.Baidu => "百度网盘",
        _ => "网盘"
    };

    private bool IsAuthorized(NetdiskProviderKind kind) => kind switch
    {
        NetdiskProviderKind.Quark => _quarkStore.Load()?.IsReusable == true,
        NetdiskProviderKind.Pan123 => _pan123Store.Load()?.IsReusable == true,
        NetdiskProviderKind.Baidu => _baiduStore.Load()?.HasCookie == true,
        _ => false
    };

    private void RefreshNetdiskAccountBar()
    {
        var kind = _activeNetdiskLink?.Kind
            ?? (NetdiskLinkParser.TryParse(_netdiskUrl.Text, out var parsed) ? parsed.Kind : NetdiskProviderKind.None);
        if (kind is not (NetdiskProviderKind.Quark or NetdiskProviderKind.Pan123 or NetdiskProviderKind.Baidu))
        {
            _netdiskAccountText.Text = "请输入夸克 / 123 / 百度网盘分享链接。";
            _netdiskStatusDot.SetResourceReference(Border.BackgroundProperty, "Hybrid.Muted");
            _netdiskBaiduBanner.Visibility = Visibility.Collapsed;
            _btnNetdiskAuth.IsEnabled = false;
            return;
        }
        _netdiskBaiduBanner.Visibility = kind == NetdiskProviderKind.Baidu ? Visibility.Visible : Visibility.Collapsed;
        _btnNetdiskAuth.IsEnabled = _work is null;
        if (IsAuthorized(kind))
        {
            var cached = kind switch
            {
                NetdiskProviderKind.Quark => _quarkStore.LoadCachedAccountInfo()?.Nickname,
                NetdiskProviderKind.Pan123 => _pan123Store.LoadCachedAccountInfo()?.Nickname,
                NetdiskProviderKind.Baidu => _baiduStore.LoadCachedAccountInfo()?.Nickname,
                _ => null
            };
            _netdiskStatusDot.SetResourceReference(Border.BackgroundProperty, "Hybrid.Ok");
            _netdiskAccountText.Text = string.IsNullOrWhiteSpace(cached)
                ? $"{NetdiskLabel(kind)}：已登录"
                : $"{NetdiskLabel(kind)}：已登录（{cached}）";
            _btnNetdiskAuth.Content = "切换 / 重新登录";
        }
        else
        {
            _netdiskStatusDot.SetResourceReference(Border.BackgroundProperty, "Hybrid.Accent");
            _netdiskAccountText.Text = $"{NetdiskLabel(kind)}：未登录（下载时需登录）";
            _btnNetdiskAuth.Content = $"登录{NetdiskLabel(kind)}";
        }
    }

    private async Task SearchNetdiskFromInputAsync()
    {
        if (!NetdiskLinkParser.TryParse(_netdiskUrl.Text, out var link)
            || link.Kind is not (NetdiskProviderKind.Quark or NetdiskProviderKind.Pan123 or NetdiskProviderKind.Baidu))
        {
            _status.Text = "未识别到有效的夸克 / 123 / 百度分享链接。";
            return;
        }
        var pwd = _netdiskPasscode.Text.Trim();
        if (!string.IsNullOrEmpty(pwd)) link = link.WithPasscode(pwd);
        else if (!string.IsNullOrEmpty(link.Passcode)) _netdiskPasscode.Text = link.Passcode;
        _netdiskPathStack.Clear();
        await LoadNetdiskDirectoryAsync(link, "", pushHistory: false);
    }

    private async Task LoadNetdiskDirectoryAsync(NetdiskShareLink link, string path, bool pushHistory)
    {
        if (_work is not null) return;
        _work = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = _work.Token;
        if (pushHistory) _netdiskPathStack.Push(_activeNetdiskPath);
        _activeNetdiskLink = link;
        _activeNetdiskPath = path;
        RefreshNetdiskAccountBar();
        UpdateControls();
        _progress.IsIndeterminate = true;
        _status.Text = string.IsNullOrEmpty(path) ? $"正在读取{NetdiskLabel(link.Kind)}分享根目录……" : $"正在读取目录：{path}……";
        try
        {
            var listing = await ListNetdiskDirectoryCoreAsync(link, path, token);
            _netdiskList.Items.Clear();
            var visible = listing.Entries
                .Where(e => e.Directory
                    || e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || e.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var entry in visible) _netdiskList.Items.Add(new NetdiskListItem(entry));
            var firstFile = _netdiskList.Items.OfType<NetdiskListItem>().FirstOrDefault(i => !i.Entry.Directory);
            if (firstFile is not null) _netdiskList.SelectedItem = firstFile;
            _status.Text = visible.Count == 0
                ? "此目录下没有 .zip 或 .mrpack 整合包文件。"
                : $"当前目录：{(string.IsNullOrEmpty(path) ? "/" : path)} · 共 {visible.Count} 项（双击文件夹进入，选中整合包后点击「下载并更新」）。";
        }
        catch (NetdiskException nex) when (nex.ErrorKind is NetdiskErrorKind.PasscodeRequired or NetdiskErrorKind.InvalidPasscode)
        {
            _status.Text = nex.ErrorKind == NetdiskErrorKind.InvalidPasscode
                ? "提取码错误，请在上方「提取码」框重新输入后点击「读取目录」。"
                : "该分享需要提取码，请在上方「提取码」框输入后点击「读取目录」。";
            _netdiskPasscode.Focus();
            _netdiskPasscode.SelectAll();
        }
        catch (OperationCanceledException) { _status.Text = "读取目录已取消或超时，可重试。"; }
        catch (Exception ex) { Failed("读取网盘目录失败", ex); }
        finally { EndWork(); }
    }

    private async Task<NetdiskShareListing> ListNetdiskDirectoryCoreAsync(NetdiskShareLink link, string path, CancellationToken ct)
    {
        if (link.Kind == NetdiskProviderKind.Quark)
        {
            var session = _quarkStore.Load();
            if (session?.IsReusable == true)
            {
                try
                {
                    var adapter = new QuarkNetdiskAdapter(new QuarkOpenClient(NetdiskHttp), new QuarkPackClient(NetdiskHttp), _quarkStore);
                    return await adapter.ListShareAsync(link, path, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
            var raw = await new QuarkPackClient(NetdiskHttp).ListAsync(link.CanonicalUrl, path, ct).ConfigureAwait(false);
            var entries = raw.Entries.Select(e => new NetdiskShareEntry(
                e.Name, e.Path, e.Directory, e.Size,
                e.ShareFile is { } sf
                    ? new NetdiskShareFile(NetdiskProviderKind.Quark, link.CanonicalUrl, sf.PwdId, link.Passcode, sf.Fid, sf.FileName, sf.Size, path: e.Path, stoken: sf.Stoken, shareFidToken: sf.ShareFidToken)
                    : null)).ToArray();
            return new NetdiskShareListing(NetdiskProviderKind.Quark, raw.Path, raw.Truncated, entries);
        }
        if (link.Kind == NetdiskProviderKind.Pan123)
        {
            var client = new Pan123Client(NetdiskHttp);
            client.SessionRefreshed += _pan123Store.Save;
            return await client.ListShareAsync(link, path, _pan123Store.Load(), ct).ConfigureAwait(false);
        }
        if (link.Kind == NetdiskProviderKind.Baidu)
        {
            var client = new BaiduNetdiskClient(NetdiskHttp);
            return await client.ListShareAsync(link, path, _baiduStore.Load(), ct).ConfigureAwait(false);
        }
        throw new InvalidDataException("不支持的网盘类型。");
    }

    private async Task DownloadNetdiskSelectionAsync()
    {
        if (_work is not null || _activeNetdiskLink is null || SelectedNetdiskFile is not { } file) return;
        if (!IsAuthorized(_activeNetdiskLink.Kind))
        {
            if (!ShowNetdiskLoginDialog(_activeNetdiskLink.Kind)) return;
            RefreshNetdiskAccountBar();
            if (!IsAuthorized(_activeNetdiskLink.Kind)) return;
        }
        await DownloadNetdiskFileAsync(_activeNetdiskLink, file);
    }

    private async Task DownloadNetdiskFileAsync(NetdiskShareLink link, NetdiskShareFile file)
    {
        if (_work is not null || _closeRequested) return;
        _work = new CancellationTokenSource(TimeSpan.FromHours(2));
        var token = _work.Token;
        var readyToUpdate = false;
        var shouldCloseWithSuccess = false;
        SelectedArchive = null; DownloadedIdentity = null; ManagedArchiveRoot = null;
        _progress.IsIndeterminate = true; _progress.Value = 0;
        UpdateControls();
        NetdiskResolvedDownload? resolved = null;
        PackUpdateDownloadTarget? target = null;
        try
        {
            _status.Text = $"正在从{NetdiskLabel(link.Kind)}转存并获取下载直链……";
            Func<CancellationToken, Task<NetdiskResolvedDownload>>? refreshAsync = null;
            Func<string, bool>? isExpiring = null;

            if (link.Kind == NetdiskProviderKind.Quark)
            {
                var session = _quarkStore.Load() ?? throw new NetdiskException(NetdiskProviderKind.Quark, NetdiskErrorKind.AuthRequired, "请先授权夸克网盘。");
                var qFile = new QuarkShareFile(file.ShareId, file.Stoken, file.FileId, file.ShareFidToken, file.FileName, file.Size);
                var client = new QuarkOpenClient(NetdiskHttp);
                client.SessionRefreshed += _quarkStore.Save;
                var owned = await client.ResolveOwnedAsync(session, qFile, token);
                _quarkStore.Save(owned.Session);
                resolved = new NetdiskResolvedDownload(
                    NetdiskProviderKind.Quark, owned.Download.Url, owned.Download.FileName, owned.ExpectedSize,
                    owned.Download.Headers, expectedMd5: null, savedToDrive: owned.SavedToDrive,
                    reusedExisting: owned.ReusedExisting, cleanupToken: owned.OwnedFid, refreshToken: owned.OwnedFid, profile: "quark");
                var cur = owned.Session;
                isExpiring = static url => QuarkOpenClient.IsDownloadUrlExpiringSoon(url);
                if (!string.IsNullOrEmpty(owned.OwnedFid))
                {
                    refreshAsync = async ct =>
                    {
                        var next = await client.RefreshDownloadAsync(cur, owned.OwnedFid, owned.Download.FileName, owned.ExpectedSize, ct).ConfigureAwait(false);
                        cur = next.Session;
                        _quarkStore.Save(cur);
                        return new NetdiskResolvedDownload(
                            NetdiskProviderKind.Quark, next.Download.Url, next.Download.FileName, next.ExpectedSize,
                            next.Download.Headers, expectedMd5: null, savedToDrive: false,
                            reusedExisting: true, cleanupToken: owned.OwnedFid, refreshToken: owned.OwnedFid, profile: "quark");
                    };
                }
            }
            else if (link.Kind == NetdiskProviderKind.Pan123)
            {
                var session = _pan123Store.Load() ?? throw new NetdiskException(NetdiskProviderKind.Pan123, NetdiskErrorKind.AuthRequired, "请先登录 123 网盘。");
                var client = new Pan123Client(NetdiskHttp);
                client.SessionRefreshed += _pan123Store.Save;
                resolved = await client.ResolveDownloadAsync(session, file, token);
                var last = resolved;
                if (!string.IsNullOrEmpty(resolved.RefreshToken))
                {
                    refreshAsync = async ct =>
                    {
                        var next = await client.RefreshDownloadAsync(_pan123Store.Load() ?? session, last, ct).ConfigureAwait(false);
                        last = next;
                        return next;
                    };
                }
            }
            else
            {
                var session = _baiduStore.Load() ?? throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "请先登录百度网盘。");
                var client = new BaiduNetdiskClient(NetdiskHttp);
                resolved = await client.ResolveDownloadAsync(session, file, token);
                var last = resolved;
                if (!string.IsNullOrEmpty(resolved.RefreshToken))
                {
                    refreshAsync = async ct =>
                    {
                        var next = await client.RefreshDownloadAsync(_baiduStore.Load() ?? session, last, ct).ConfigureAwait(false);
                        last = next;
                        return next;
                    };
                }
            }

            var shareKey = !string.IsNullOrEmpty(file.FileId) ? file.FileId : $"{link.ShareId}|{file.Path}";
            target = PackUpdateDownloadPaths.BuildNetdiskTarget(
                LauncherLibrary.PackDownloadRoot(),
                link.Kind,
                shareKey,
                resolved.FileName,
                resolved.ExpectedSize);
            Directory.CreateDirectory(target.SubDir);

            PackClues? clues = null;
            var reused = false;
            if (PackUpdateDownloadPaths.CanReuseNetdiskFile(target.FilePath, resolved.ExpectedSize, resolved.ExpectedMd5))
            {
                _progress.IsIndeterminate = false;
                _progress.Value = 1;
                _status.Text = "检测到已下载的安装包，正在验证格式……";
                try
                {
                    clues = await Task.Run(() => PackCluesReader.Read(target.FilePath), token).WaitAsync(token);
                    reused = true;
                }
                catch (OperationCanceledException) { throw; }
                catch { TryDeleteCorruptCacheFile(target.FilePath, target.ManagedRoot); }
            }

            if (!reused)
            {
                _progress.IsIndeterminate = false;
                var task = NetdiskNativeDownload.Create(file.FileName, target.FilePath, resolved, refreshAsync, isExpiring);
                task.Start(target.FilePath);
                var waitTask = NetdiskNativeDownload.WaitAsync(task, token);
                while (!waitTask.IsCompleted)
                {
                    _progress.Value = Math.Clamp(task.Progress, 0, 1);
                    _status.Text = $"正在下载 {file.FileName} · {_progress.Value:P0}";
                    await Task.Delay(120, token);
                }
                await waitTask;
            }

            if (LauncherLibrary.DeleteNetdiskSavedAfterDownload && resolved is { SavedToDrive: true, ReusedExisting: false }
                && !string.IsNullOrWhiteSpace(resolved.CleanupToken))
            {
                await CleanupTempBestEffortAsync(link.Kind, resolved.CleanupToken);
            }

            if (!reused)
            {
                _progress.Value = 1;
                _status.Text = "下载完成，正在验证整合包格式……";
                try
                {
                    clues = await Task.Run(() => PackCluesReader.Read(target.FilePath), token).WaitAsync(token);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    TryDeleteCorruptCacheFile(target.FilePath, target.ManagedRoot);
                    throw;
                }
            }

            if (!_closeRequested && !token.IsCancellationRequested && clues is not null)
            {
                SelectedArchive = target.FilePath;
                ManagedArchiveRoot = target.ManagedRoot;
                DownloadedIdentity = (_identity ?? new PackIdentity()) with
                {
                    Source = NetdiskLabel(link.Kind),
                    Version = clues.Version.Length > 0 ? clues.Version : "",
                    MinecraftVersion = clues.MinecraftVersion.Length > 0 ? clues.MinecraftVersion : (_identity?.MinecraftVersion ?? ""),
                    Website = link.CanonicalUrl
                };
                _status.Text = "下载和校验完成，正在开始更新……";
                readyToUpdate = true;
            }
        }
        catch (OperationCanceledException) { _status.Text = "下载已取消，可重试。"; }
        catch (Exception ex)
        {
            SelectedArchive = null; DownloadedIdentity = null; ManagedArchiveRoot = null;
            Failed("网盘下载失败", ex);
        }
        finally
        {
            shouldCloseWithSuccess = readyToUpdate && !_closeRequested && !token.IsCancellationRequested;
            EndWork();
            if (shouldCloseWithSuccess) DialogResult = true;
        }
    }

    private async Task CleanupTempBestEffortAsync(NetdiskProviderKind kind, string cleanupToken)
    {
        try
        {
            if (kind == NetdiskProviderKind.Quark)
            {
                var active = _quarkStore.Load();
                if (active?.IsReusable != true) return;
                var client = new QuarkOpenClient(NetdiskHttp);
                client.SessionRefreshed += _quarkStore.Save;
                await client.DeleteOwnedFileAsync(active, cleanupToken, CancellationToken.None).ConfigureAwait(false);
            }
            else if (kind == NetdiskProviderKind.Pan123)
            {
                var active = _pan123Store.Load();
                if (active?.IsReusable != true) return;
                var client = new Pan123Client(NetdiskHttp);
                client.SessionRefreshed += _pan123Store.Save;
                await client.DeleteTemporaryFolderAsync(active, cleanupToken, CancellationToken.None).ConfigureAwait(false);
            }
            else if (kind == NetdiskProviderKind.Baidu)
            {
                var active = _baiduStore.Load();
                if (active?.HasCookie != true) return;
                var client = new BaiduNetdiskClient(NetdiskHttp);
                await client.DeleteTemporaryFolderAsync(active, cleanupToken, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"{NetdiskLabel(kind)}临时转存自动清理失败（不影响下载结果）", ModBase.LogLevel.Debug);
        }
    }

    private bool ShowNetdiskLoginDialog(NetdiskProviderKind kind)
    {
        var lib = GetSharedLibrary();
        var dialog = new Window
        {
            Owner = this, Title = $"登录 {NetdiskLabel(kind)}",
            Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        ServerUi.ApplyTheme(dialog);
        CancellationTokenSource? cts = new();
        var dialogClosed = false;
        CancellationTokenSource? ResetCts(bool createNew)
        {
            if (createNew && dialogClosed) return null;
            var next = createNew ? new CancellationTokenSource() : null;
            var prev = Interlocked.Exchange(ref cts, next);
            if (prev is not null)
            {
                try { prev.Cancel(); } catch { }
                prev.Dispose();
            }
            return next;
        }
        var body = new StackPanel { Margin = new Thickness(24) };
        var status = ServerUi.Text("请按提示完成登录。", 12, muted: true);
        body.Children.Add(ServerUi.Text($"登录 {NetdiskLabel(kind)}", 18));
        body.Children.Add(status);

        if (kind == NetdiskProviderKind.Pan123)
        {
            var userBox = ServerUi.Field(body, "手机号 / 邮箱", "");
            body.Children.Add(ServerUi.Text("密码", 12, muted: true));
            var pwdBox = new PasswordBox { Margin = new Thickness(0, 0, 0, 10) };
            body.Children.Add(pwdBox);
            var remember = new CheckBox { Content = "记住密码以自动续期（DPAPI 加密保存）", IsChecked = true, Margin = new Thickness(0, 0, 0, 10) };
            body.Children.Add(remember);
            var loginBtn = ServerUi.Button("登录", async (_, _) =>
            {
                var current = Volatile.Read(ref cts);
                if (dialogClosed || current is null) return;
                status.Text = "正在登录……";
                try
                {
                    await lib.LoginPan123PasswordAsync(userBox.Text.Trim(), pwdBox.Password, remember.IsChecked == true, current.Token);
                    pwdBox.Clear();
                    if (!dialogClosed) dialog.DialogResult = true;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!dialogClosed) status.Text = ex.Message; }
            }, primary: true);
            body.Children.Add(loginBtn);
            var exp = new Expander { Header = "遇到安全验证？粘贴网页 authorToken 登录", Margin = new Thickness(0, 8, 0, 0) };
            var tokPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var tokBox = ServerUi.Field(tokPanel, "authorToken", "");
            tokPanel.Children.Add(ServerUi.Button("提交 authorToken", async (_, _) =>
            {
                var current = Volatile.Read(ref cts);
                if (dialogClosed || current is null) return;
                status.Text = "正在校验……";
                try
                {
                    await lib.LoginPan123TokenAsync(tokBox.Text.Trim(), current.Token);
                    tokBox.Clear();
                    if (!dialogClosed) dialog.DialogResult = true;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!dialogClosed) status.Text = ex.Message; }
            }));
            exp.Content = tokPanel;
            body.Children.Add(exp);
            dialog.Closed += (_, _) => { dialogClosed = true; pwdBox.Clear(); tokBox.Clear(); ResetCts(createNew: false); };
        }
        else if (kind == NetdiskProviderKind.Baidu)
        {
            var qrImage = new Image { Width = 180, Height = 180 };
            var qrFrame = new Border
            {
                Background = Brushes.White,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 12),
                Child = qrImage
            };
            body.Children.Add(qrFrame);
            async Task RunQrAsync()
            {
                var current = ResetCts(createNew: true);
                if (current is null) return;
                var tok = current.Token;
                try
                {
                    status.Text = "正在获取登录二维码……";
                    var qr = await lib.StartBaiduQrAsync(tok);
                    if (BaiduQrLoginClient.IsTrustedQrImageUrl(qr.ImageUrl))
                    {
                        var bytes = await QrImageHttp.GetByteArrayAsync(qr.ImageUrl, tok);
                        var bmp = new BitmapImage();
                        using (var ms = new MemoryStream(bytes))
                        {
                            bmp.BeginInit(); bmp.StreamSource = ms; bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
                        }
                        if (!tok.IsCancellationRequested && !dialogClosed) qrImage.Source = bmp;
                    }
                    if (tok.IsCancellationRequested || dialogClosed) return;
                    status.Text = "请使用百度网盘 App 扫码并确认登录……";
                    while (!tok.IsCancellationRequested && !dialogClosed)
                    {
                        var poll = await lib.PollBaiduQrAsync(qr, tok);
                        if (tok.IsCancellationRequested || dialogClosed) return;
                        if (poll.State == BaiduQrPollState.Scanned) status.Text = "已扫码，请在手机百度网盘 App 中确认……";
                        else if (poll.State == BaiduQrPollState.Expired) { status.Text = "二维码已过期，请点击刷新。"; return; }
                        else if (poll.State == BaiduQrPollState.Confirmed)
                        {
                            status.Text = "正在完成登录……";
                            await lib.CompleteBaiduQrAsync(poll, tok);
                            if (!dialogClosed) dialog.DialogResult = true;
                            return;
                        }
                        await Task.Delay(2000, tok);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!dialogClosed) status.Text = ex.Message; }
            }
            body.Children.Add(ServerUi.Button("刷新二维码", async (_, _) => await RunQrAsync()));
            var exp = new Expander { Header = "或手动粘贴百度网盘 Cookie（需包含 BDUSS）", Margin = new Thickness(0, 8, 0, 0) };
            var ckPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var ckBox = ServerUi.Field(ckPanel, "Cookie", "", multiline: true);
            ckPanel.Children.Add(ServerUi.Button("提交 Cookie", async (_, _) =>
            {
                var current = Volatile.Read(ref cts);
                if (dialogClosed || current is null) return;
                status.Text = "正在校验 Cookie……";
                try
                {
                    await lib.LoginBaiduCookieAsync(ckBox.Text.Trim(), current.Token);
                    ckBox.Clear();
                    if (!dialogClosed) dialog.DialogResult = true;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!dialogClosed) status.Text = ex.Message; }
            }));
            exp.Content = ckPanel;
            body.Children.Add(exp);
            dialog.Loaded += async (_, _) => await RunQrAsync();
            dialog.Closed += (_, _) => { dialogClosed = true; qrImage.Source = null; ckBox.Clear(); ResetCts(createNew: false); };
        }
        else
        {
            QuarkAuthorizeStart? start = null;
            var codePanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var codeBox = ServerUi.Field(codePanel, "授权码（如未能自动完成可手动粘贴）", "");
            var submitBtn = ServerUi.Button("提交授权码", async (_, _) =>
            {
                var current = Volatile.Read(ref cts);
                if (start is null || dialogClosed || current is null) return;
                status.Text = "正在校验授权码……";
                try
                {
                    await lib.CompleteQuarkAuthCodeAsync(start, codeBox.Text.Trim(), current.Token);
                    codeBox.Clear();
                    if (!dialogClosed) dialog.DialogResult = true;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!dialogClosed) status.Text = ex.Message; }
            });
            codePanel.Children.Add(submitBtn);
            body.Children.Add(codePanel);
            dialog.Loaded += async (_, _) =>
            {
                var current = Volatile.Read(ref cts);
                if (dialogClosed || current is null) return;
                var tok = current.Token;
                try
                {
                    status.Text = "正在打开夸克授权页……";
                    start = await lib.BeginQuarkAuthorizeAsync(tok);
                    if (tok.IsCancellationRequested || dialogClosed) return;
                    QuarkClientLaunch.TryOpenAuthorizePage(start.PageUrl);
                    status.Text = "请在浏览器中完成夸克授权……";
                    var deadline = DateTime.UtcNow.AddMinutes(3);
                    while (DateTime.UtcNow < deadline && !tok.IsCancellationRequested && !dialogClosed)
                    {
                        var sess = await lib.PollQuarkAuthorizeAsync(start, tok);
                        if (sess is not null) { if (!dialogClosed) dialog.DialogResult = true; return; }
                        await Task.Delay(2000, tok);
                    }
                    if (!tok.IsCancellationRequested && !dialogClosed) status.Text = "授权超时，可关闭重试或手动粘贴授权码。";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!dialogClosed) status.Text = ex.Message; }
            };
            dialog.Closed += (_, _) => { dialogClosed = true; codeBox.Clear(); ResetCts(createNew: false); };
        }

        dialog.Content = body;
        return dialog.ShowDialog() == true;
    }
}
