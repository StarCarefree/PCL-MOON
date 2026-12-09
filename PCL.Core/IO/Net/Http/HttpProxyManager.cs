using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
#if WINDOWS
using Microsoft.Win32;
#else
using System.Diagnostics;
#endif
using PCL.Core.Logging;
using PCL.Core.Utils.Exts;
using PCL.Core.Utils.OS;

namespace PCL.Core.IO.Net.Http;

public class HttpProxyManager : IWebProxy, IDisposable
{
    public static readonly HttpProxyManager Instance = new();

    public enum ProxyMode
    {
        NoProxy,
        SystemProxy,
        CustomProxy
    }

    private readonly object _lock = new();
    private ProxyMode _mode = ProxyMode.SystemProxy;
    private readonly WebProxy _customWebProxy = new() { BypassProxyOnLocal = true };
    private readonly WebProxy _systemWebProxy = new() { BypassProxyOnLocal = true };
    private const string ProxyRegPathFull = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string ProxyRegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
#if WINDOWS
    private readonly RegistryChangeMonitor _proxyMonitor = new(ProxyRegPath);
#endif

    private HttpProxyManager()
    {
        RefreshSystemProxy(); // 初始化系统代理
#if WINDOWS
        _proxyMonitor.Changed += _OnSystemProxyChanged;
#endif
    }

#if WINDOWS
    private void _OnSystemProxyChanged(object? sender, EventArgs e)
    {
        RefreshSystemProxy();
    }
#endif

    private enum ProxyProtocol
    {
        Http,
        Socks
    }

    private sealed record ProxyItem(ProxyProtocol Protocol, string Address);

    private static ProxyItem[] _GetProxyFromString(string? proxyString)
    {
        if (proxyString.IsNullOrWhiteSpace()) return [];

        // 含 '=' 的形式：http=192.168.1.100:8080;socks=192.168.1.100:1080;ftp=127.0.0.1:124
        // 也可以是 http=http://127.0.0.1:10808
        if (proxyString.Contains('='))
        {
            var items = new List<ProxyItem>();
            foreach (var segment in proxyString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (_ParseKeyValueSegment(segment) is { } item)
                    items.Add(item);
            }
            return [.. items];
        }

        // 形式：http://127.0.0.1:1145/ 或者单纯 127.0.0.1:1145
        var proxy = _ParseAddress(proxyString.Trim());
        return proxy is null ? [] : [proxy];
    }

    /// <summary>解析 <c>protocol=address</c> 形式的段；格式非法时返回 null 以便忽略该段</summary>
    private static ProxyItem? _ParseKeyValueSegment(string segment)
    {
        var eqIndex = segment.IndexOf('=');
        // 缺少 '='、协议名或地址的段视为非法，直接忽略
        if (eqIndex <= 0 || eqIndex >= segment.Length - 1) return null;

        return _ParseAddress(
            segment[(eqIndex + 1)..].Trim(),
            _ParseProtocol(segment[..eqIndex].Trim()));
    }

    /// <summary>解析单个代理地址：支持带 scheme 的地址（如 http://127.0.0.1:10808）与纯 host:port 地址（如 127.0.0.1:1145）</summary>
    private static ProxyItem? _ParseAddress(string address, ProxyProtocol? protocol = null)
    {
        if (address.IsNullOrWhiteSpace()) return null;

        // 能解析出主机名的地址，规范化为 host:port
        if (Uri.TryCreate(address, new UriCreationOptions(), out var uri) && !uri.Host.IsNullOrEmpty())
        {
            var hostPort = uri.Port > 0 ? $"{uri.Host}:{uri.Port}" : uri.Host;
            return new ProxyItem(protocol ?? _ParseProtocol(uri.Scheme), hostPort);
        }

        // 纯 host:port 地址（无法作为 URI 解析），按指定协议（默认 Http）原样使用
        return new ProxyItem(protocol ?? ProxyProtocol.Http, address);
    }

    private static ProxyProtocol _ParseProtocol(string scheme)
    {
        return scheme.ToLowerInvariant() switch
        {
            "socks" or "socks4" or "socks5" => ProxyProtocol.Socks,
            _ => ProxyProtocol.Http
        };
    }

    /// <summary>刷新系统代理设置</summary>
    public void RefreshSystemProxy()
    {
        lock (_lock)
        {
            try
            {
#if WINDOWS
                // read from reg
                var isSystemProxyEnabled = (int)(Registry.GetValue(ProxyRegPathFull, "ProxyEnable", 0) ?? 0);
                var systemProxyString = Registry.GetValue(ProxyRegPathFull, "ProxyServer", string.Empty) as string;

                // parse
                var proxies = _GetProxyFromString(systemProxyString);

                // 仅当系统代理已启用且存在有效的 HTTP 代理时才应用
                var selectedProxy = proxies.FirstOrDefault(static x => x.Protocol == ProxyProtocol.Http);
                _systemWebProxy.Address = selectedProxy is null
                    || selectedProxy.Address.IsNullOrEmpty()
                    || isSystemProxyEnabled == 0
                        ? null
                        : new Uri($"http://{selectedProxy.Address}");

                LogWrapper.Info("Proxy",
                    $"已从操作系统更新代理设置，系统代理状态：{isSystemProxyEnabled}|{systemProxyString}");
#else
                _systemWebProxy.Address = _ResolveUnixSystemProxy();
                LogWrapper.Info("Proxy",
                    $"已从操作系统更新代理设置，系统代理状态：{(_systemWebProxy.Address is null ? "0|none" : $"1|{_systemWebProxy.Address}")}");
#endif
            }
            catch (Exception ex)
            {
                LogWrapper.Error(ex, "Proxy", "获取系统代理时出现异常");
            }
        }
    }

#if !WINDOWS
    private static Uri? _ResolveUnixSystemProxy()
    {
        if (OperatingSystem.IsMacOS() && _TryReadMacOsProxy() is { } macProxy)
            return macProxy;

        foreach (var varName in new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy" })
        {
            var raw = Environment.GetEnvironmentVariable(varName);
            if (!string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
                return uri;
        }
        return null;
    }

    private static Uri? _TryReadMacOsProxy()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "scutil",
                Arguments = "--proxy",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1500);

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.Trim();
                var sep = line.IndexOf(':');
                if (sep <= 0) continue;
                values[line[..sep].Trim()] = line[(sep + 1)..].Trim();
            }

            if (values.GetValueOrDefault("HTTPEnable") == "1" &&
                values.TryGetValue("HTTPProxy", out var httpHost) &&
                !string.IsNullOrWhiteSpace(httpHost))
            {
                return int.TryParse(values.GetValueOrDefault("HTTPPort"), out var httpPort) && httpPort > 0
                    ? new Uri($"http://{httpHost}:{httpPort}")
                    : new Uri($"http://{httpHost}");
            }
            if (values.GetValueOrDefault("HTTPSEnable") == "1" &&
                values.TryGetValue("HTTPSProxy", out var httpsHost) &&
                !string.IsNullOrWhiteSpace(httpsHost))
            {
                return int.TryParse(values.GetValueOrDefault("HTTPSPort"), out var httpsPort) && httpsPort > 0
                    ? new Uri($"http://{httpsHost}:{httpsPort}")
                    : new Uri($"http://{httpsHost}");
            }
        }
        catch { /* Ignore */ }
        return null;
    }
#endif

    public ProxyMode Mode
    {
        get { lock (_lock) return _mode; }
        set { lock (_lock) _mode = value; }
    }

    public Uri? CustomProxyAddress
    {
        get { lock (_lock) return _customWebProxy.Address; }
        set { lock (_lock) _customWebProxy.Address = value; }
    }

    public ICredentials? CustomProxyCredentials
    {
        get { lock (_lock) return _customWebProxy.Credentials; }
        set { lock (_lock) _customWebProxy.Credentials = value; }
    }

    public bool BypassOnLocal
    {
        get { lock (_lock) return field; }
        set
        {
            lock (_lock)
            {
                field = value;
                _systemWebProxy.BypassProxyOnLocal = value;
            }
        }
    } = true;

    public Uri? GetProxy(Uri destination)
    {
        lock (_lock)
        {
            return _mode switch
            {
                ProxyMode.NoProxy => null, // 返回 null 表明没有代理
                ProxyMode.SystemProxy => _systemWebProxy.GetProxy(destination),
                ProxyMode.CustomProxy => _customWebProxy.GetProxy(destination),
                _ => null
            };
        }
    }

    public bool IsBypassed(Uri host)
    {
        lock (_lock)
        {
            return _mode switch
            {
                ProxyMode.NoProxy => true,
                ProxyMode.SystemProxy => _systemWebProxy.IsBypassed(host),
                ProxyMode.CustomProxy => _customWebProxy.IsBypassed(host),
                _ => true
            };
        }
    }

    public ICredentials? Credentials
    {
        get
        {
            lock (_lock)
            {
                // 仅 CustomProxy 模式返回凭据
                return _mode == ProxyMode.CustomProxy
                    ? _customWebProxy.Credentials
                    : null;
            }
        }
        set
        {
            lock (_lock)
            {
                _customWebProxy.Credentials = value;
            }
        }
    }

    public void Dispose()
    {
#if WINDOWS
        _proxyMonitor.Dispose();
#endif
        GC.SuppressFinalize(this);
    }
}
