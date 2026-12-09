namespace PCL.Core.UI.WebHost;

/// <summary>
/// Windows 页面层嵌入系统已安装的 WebView2 Runtime。exe 只带加载器，不打包浏览器。
/// </summary>
public sealed record WebHostCapability(
    string Os,
    string EmbeddedEngine,
    bool CanEmbedWebView2,
    bool CanEmbedSystemChrome,
    bool CanOpenSystemChrome,
    bool UsesSystemBrowser,
    bool ShipsBrowserRuntime,
    bool PageLayerPortable,
    bool NativeWpfShellPortable,
    string ChromePath,
    string EdgePath,
    string Summary)
{
    public static WebHostCapability Evaluate(WebHostOs os, string? chromePath, bool systemWebView2Installed = false)
    {
        var chrome = chromePath ?? "";
        var canOpenChrome = chrome.Length > 0;
        var canEmbed = SystemWebView2Plan.PlatformCanHost(os) && systemWebView2Installed;
        return os switch
        {
            WebHostOs.Windows => new WebHostCapability(
                "windows",
                canEmbed ? "SystemWebView2" : "None",
                canEmbed,
                CanEmbedSystemChrome: false,
                canOpenChrome,
                UsesSystemBrowser: canEmbed,
                ShipsBrowserRuntime: false,
                PageLayerPortable: true,
                NativeWpfShellPortable: true,
                chrome,
                "",
                canEmbed
                    ? "Windows 页面层嵌入系统已安装的 WebView2 Runtime，不把运行时打进 exe。系统 Chrome 只打开外链。"
                    : "Windows 可以嵌入系统 WebView2，但这台机器还没安装 WebView2 Runtime。不会改用 Chrome，也不会打包浏览器。"),
            WebHostOs.MacOS => new WebHostCapability(
                "macos",
                "None",
                CanEmbedWebView2: false,
                CanEmbedSystemChrome: false,
                canOpenChrome,
                UsesSystemBrowser: false,
                ShipsBrowserRuntime: false,
                PageLayerPortable: true,
                NativeWpfShellPortable: false,
                chrome,
                "",
                "macOS 没有系统 WebView2。同一套 HTML 和 JSON bridge 可以以后放进 WKWebView；系统 Chrome 仍然只能开外链。当前 WPF 壳是 net10.0-windows，不能在 Mac 上运行。"),
            WebHostOs.Linux => new WebHostCapability(
                "linux",
                "None",
                CanEmbedWebView2: false,
                CanEmbedSystemChrome: false,
                canOpenChrome,
                UsesSystemBrowser: false,
                ShipsBrowserRuntime: false,
                PageLayerPortable: true,
                NativeWpfShellPortable: false,
                chrome,
                "",
                "Linux 没有系统 WebView2。页面文件可移植，WPF 壳不能运行。"),
            _ => new WebHostCapability(
                "unknown",
                "None",
                CanEmbedWebView2: false,
                CanEmbedSystemChrome: false,
                canOpenChrome,
                UsesSystemBrowser: false,
                ShipsBrowserRuntime: false,
                PageLayerPortable: true,
                NativeWpfShellPortable: false,
                chrome,
                "",
                "未知系统。没有系统 WebView2 可用。")
        };
    }

    /// <summary>
    /// 评估跨平台 Avalonia 宿主的页面宿主能力（保留 <see cref="Evaluate"/> 的旧版 WebView2 语义）。
    /// </summary>
    public static WebHostCapability EvaluateCrossPlatform(
        WebHostOs os,
        string? chromePath,
        bool systemWebView2Installed = false,
        bool macWkWebViewAvailable = true)
    {
        if (os == WebHostOs.Windows)
            return Evaluate(os, chromePath, systemWebView2Installed);

        var chrome = chromePath ?? "";
        var canOpenChrome = chrome.Length > 0;
        return os switch
        {
            WebHostOs.MacOS => new WebHostCapability(
                "macos",
                macWkWebViewAvailable ? "AvaloniaWkWebView" : "AvaloniaFallback",
                CanEmbedWebView2: false,
                CanEmbedSystemChrome: false,
                canOpenChrome,
                UsesSystemBrowser: macWkWebViewAvailable,
                ShipsBrowserRuntime: false,
                PageLayerPortable: true,
                NativeWpfShellPortable: false,
                chrome,
                "",
                macWkWebViewAvailable
                    ? "macOS 跨平台外壳通过 Avalonia NativeControlHost 嵌入系统 WebKit WKWebView，并与 MacWebUiBridge 双向 JSON 通信，不打包任何浏览器运行时。"
                    : "macOS 当前已回退到 Avalonia 原生资源探索面板，复用同一套 MacWebUiBridge 数据协议。"),
            WebHostOs.Linux => new WebHostCapability(
                "linux",
                "AvaloniaFallback",
                CanEmbedWebView2: false,
                CanEmbedSystemChrome: false,
                canOpenChrome,
                UsesSystemBrowser: false,
                ShipsBrowserRuntime: false,
                PageLayerPortable: true,
                NativeWpfShellPortable: false,
                chrome,
                "",
                "Linux 跨平台外壳使用 Avalonia 原生资源探索面板，页面文件可移植。"),
            _ => Evaluate(os, chromePath, systemWebView2Installed)
        };
    }
}
