using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace PCL.Mac.Controls;

public sealed class MacWkWebViewHost : NativeControlHost
{
    public static readonly StyledProperty<string?> InitialDirectoryProperty =
        AvaloniaProperty.Register<MacWkWebViewHost, string?>(nameof(InitialDirectory));

    public string? InitialDirectory
    {
        get => GetValue(InitialDirectoryProperty);
        set => SetValue(InitialDirectoryProperty, value);
    }

    public bool IsNativeWebViewSupported => OperatingSystem.IsMacOS();
    public event Action<string>? WebMessageReceived;

    private nint _wkWebView;
    private nint _userContentController;
    private nint _messageHandler;

    public void PostMessageJson(string json)
    {
        if (!OperatingSystem.IsMacOS() || _wkWebView == 0 || string.IsNullOrWhiteSpace(json))
            return;

        var escaped = JsonSerializer.Serialize(json);
        var script = $"window.__pclDispatchMessage && window.__pclDispatchMessage({escaped});";
        var nsScript = ObjC.CreateNsString(script);
        if (nsScript == 0) return;

        try
        {
            ObjC.Send(_wkWebView, ObjC.SelEvaluateJavaScript, nsScript, 0);
        }
        finally
        {
            ObjC.Release(nsScript);
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsMacOS())
            return base.CreateNativeControlCore(parent);

        ObjC.EnsureFrameworksLoaded();

        var config = ObjC.Send(ObjC.Alloc("WKWebViewConfiguration"), ObjC.SelInit);
        var ucc = ObjC.Send(config, ObjC.SelUserContentController);
        _userContentController = ObjC.Retain(ucc);

        var bridgeScript = ObjC.CreateNsString(ShimScript);
        var userScript = ObjC.Send(
            ObjC.Alloc("WKUserScript"),
            ObjC.SelInitWithSource,
            bridgeScript,
            0, // WKUserScriptInjectionTimeAtDocumentStart
            1);
        ObjC.Send(ucc, ObjC.SelAddUserScript, userScript);
        ObjC.Release(bridgeScript);
        ObjC.Release(userScript);

        var handlerCls = ObjC.EnsureMessageHandlerClass();
        _messageHandler = ObjC.Send(ObjC.Send(handlerCls, ObjC.SelAlloc), ObjC.SelInit);
        ObjC.HandlerMap[_messageHandler] = new WeakReference<MacWkWebViewHost>(this);

        var handlerName = ObjC.CreateNsString("pclBridge");
        ObjC.Send(ucc, ObjC.SelAddScriptMessageHandler, _messageHandler, handlerName);
        ObjC.Release(handlerName);

        var webView = ObjC.SendRect(
            ObjC.Alloc("WKWebView"),
            ObjC.SelInitWithFrameConfig,
            new ObjC.CGRect(0, 0, 860, 560),
            config);
        _wkWebView = webView;
        ObjC.Release(config);

        var wwwDir = InitialDirectory;
        if (!string.IsNullOrWhiteSpace(wwwDir))
        {
            var indexPath = Path.Combine(wwwDir, "index.html");
            if (File.Exists(indexPath))
            {
                var fileUrl = ObjC.CreateFileUrl(indexPath);
                var dirUrl = ObjC.CreateFileUrl(wwwDir);
                ObjC.Send(webView, ObjC.SelLoadFileUrl, fileUrl, dirUrl);
                ObjC.Release(fileUrl);
                ObjC.Release(dirUrl);
            }
        }

        return new PlatformHandle(webView, "NSView");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (!OperatingSystem.IsMacOS())
        {
            base.DestroyNativeControlCore(control);
            return;
        }

        if (_userContentController != 0)
        {
            var handlerName = ObjC.CreateNsString("pclBridge");
            ObjC.Send(_userContentController, ObjC.SelRemoveScriptMessageHandler, handlerName);
            ObjC.Release(handlerName);
            ObjC.Release(_userContentController);
            _userContentController = 0;
        }

        if (_messageHandler != 0)
        {
            ObjC.HandlerMap.TryRemove(_messageHandler, out _);
            ObjC.Release(_messageHandler);
            _messageHandler = 0;
        }

        if (_wkWebView != 0)
        {
            ObjC.Release(_wkWebView);
            _wkWebView = 0;
        }
    }

    internal void RaiseWebMessage(string payload) => WebMessageReceived?.Invoke(payload);

    private const string ShimScript = """
        (function() {
          if (!window.chrome) window.chrome = {};
          const listeners = new Set();
          window.__pclDispatchMessage = function(payload) {
            const data = typeof payload === 'string' ? JSON.parse(payload) : payload;
            const ev = { data: data };
            listeners.forEach(function(fn) { try { fn(ev); } catch (e) {} });
          };
          window.chrome.webview = {
            postMessage: function(msg) {
              const json = typeof msg === 'string' ? msg : JSON.stringify(msg);
              if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.pclBridge) {
                window.webkit.messageHandlers.pclBridge.postMessage(json);
              }
            },
            addEventListener: function(type, fn) {
              if (type === 'message' && typeof fn === 'function') listeners.add(fn);
            },
            removeEventListener: function(type, fn) {
              if (type === 'message') listeners.delete(fn);
            }
          };
        })();
        """;

    private static class ObjC
    {
        private const string LibObjC = "/usr/lib/libobjc.dylib";
        private static readonly object InitLock = new();
        private static bool _frameworksLoaded;
        private static nint _handlerClass;

        public static readonly ConcurrentDictionary<nint, WeakReference<MacWkWebViewHost>> HandlerMap = new();

        public static readonly nint SelAlloc = sel_registerName("alloc");
        public static readonly nint SelInit = sel_registerName("init");
        public static readonly nint SelRetain = sel_registerName("retain");
        public static readonly nint SelRelease = sel_registerName("release");
        public static readonly nint SelUserContentController = sel_registerName("userContentController");
        public static readonly nint SelInitWithSource = sel_registerName("initWithSource:injectionTime:forMainFrameOnly:");
        public static readonly nint SelAddUserScript = sel_registerName("addUserScript:");
        public static readonly nint SelAddScriptMessageHandler = sel_registerName("addScriptMessageHandler:name:");
        public static readonly nint SelRemoveScriptMessageHandler = sel_registerName("removeScriptMessageHandlerForName:");
        public static readonly nint SelInitWithFrameConfig = sel_registerName("initWithFrame:configuration:");
        public static readonly nint SelLoadFileUrl = sel_registerName("loadFileURL:allowingReadAccessToURL:");
        public static readonly nint SelEvaluateJavaScript = sel_registerName("evaluateJavaScript:completionHandler:");
        public static readonly nint SelStringWithUtf8 = sel_registerName("stringWithUTF8String:");
        public static readonly nint SelFileUrlWithPath = sel_registerName("fileURLWithPath:");
        public static readonly nint SelBody = sel_registerName("body");
        public static readonly nint SelUtf8String = sel_registerName("UTF8String");
        public static readonly nint SelDescription = sel_registerName("description");

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct CGRect(double x, double y, double width, double height)
        {
            public readonly double X = x;
            public readonly double Y = y;
            public readonly double Width = width;
            public readonly double Height = height;
        }

        [DllImport(LibObjC)]
        private static extern nint objc_getClass(string name);

        [DllImport(LibObjC)]
        private static extern nint sel_registerName(string name);

        [DllImport(LibObjC)]
        private static extern nint objc_allocateClassPair(nint superclass, string name, nint extraBytes);

        [DllImport(LibObjC)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool class_addMethod(nint cls, nint name, nint imp, string types);

        [DllImport(LibObjC)]
        private static extern void objc_registerClassPair(nint cls);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint Send(nint receiver, nint selector);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint Send(nint receiver, nint selector, nint arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint Send(nint receiver, nint selector, nint arg1, nint arg2);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint Send(nint receiver, nint selector, nint arg1, nint arg2, byte arg3);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint SendRect(nint receiver, nint selector, CGRect rect, nint arg2);

        public static void EnsureFrameworksLoaded()
        {
            lock (InitLock)
            {
                if (_frameworksLoaded) return;
                NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _);
                NativeLibrary.TryLoad("/System/Library/Frameworks/WebKit.framework/WebKit", out _);
                _frameworksLoaded = true;
            }
        }

        public static nint Alloc(string className) => Send(objc_getClass(className), SelAlloc);

        public static nint Retain(nint obj) => obj != 0 ? Send(obj, SelRetain) : 0;

        public static void Release(nint obj)
        {
            if (obj != 0) Send(obj, SelRelease);
        }

        public static nint CreateNsString(string text)
        {
            var ptr = Marshal.StringToCoTaskMemUTF8(text);
            try
            {
                var nsStr = Send(objc_getClass("NSString"), SelStringWithUtf8, ptr);
                return Retain(nsStr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }

        public static nint CreateFileUrl(string path)
        {
            var nsPath = CreateNsString(path);
            try
            {
                var url = Send(objc_getClass("NSURL"), SelFileUrlWithPath, nsPath);
                return Retain(url);
            }
            finally
            {
                Release(nsPath);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ScriptMessageCallback(nint self, nint cmd, nint userContentController, nint message);

        private static readonly ScriptMessageCallback CallbackDelegate = OnScriptMessage;
        private static readonly nint CallbackPointer = Marshal.GetFunctionPointerForDelegate(CallbackDelegate);

        public static nint EnsureMessageHandlerClass()
        {
            lock (InitLock)
            {
                if (_handlerClass != 0) return _handlerClass;
                var nsObject = objc_getClass("NSObject");
                var cls = objc_allocateClassPair(nsObject, "PclMacWebUiMessageHandler", 0);
                var sel = sel_registerName("userContentController:didReceiveScriptMessage:");
                class_addMethod(cls, sel, CallbackPointer, "v@:@@");
                objc_registerClassPair(cls);
                _handlerClass = cls;
                return cls;
            }
        }

        private static void OnScriptMessage(nint self, nint cmd, nint userContentController, nint message)
        {
            try
            {
                var body = Send(message, SelBody);
                if (body == 0) return;
                var utf8Ptr = Send(body, SelUtf8String);
                if (utf8Ptr == 0)
                {
                    var desc = Send(body, SelDescription);
                    utf8Ptr = Send(desc, SelUtf8String);
                }
                var payload = Marshal.PtrToStringUTF8(utf8Ptr);
                if (string.IsNullOrEmpty(payload)) return;

                if (HandlerMap.TryGetValue(self, out var weakHost) && weakHost.TryGetTarget(out var host))
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => host.RaiseWebMessage(payload));
            }
            catch
            {
            }
        }
    }
}
