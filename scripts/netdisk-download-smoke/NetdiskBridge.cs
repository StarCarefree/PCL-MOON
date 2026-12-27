using System.Reflection;
using PCL;
using PCL.Core.Minecraft.Launcher;
using PCL.Network;
using PCL.Network.Loaders;

namespace NetdiskDownloadSmoke;

internal static class NetdiskBridge
{
    private static readonly Type Bridge = typeof(DownloadFile).Assembly.GetType("PCL.NetdiskNativeDownload", throwOnError: true)!;
    private static readonly Type OptionsType = Bridge.GetNestedType("TransferOptions", BindingFlags.NonPublic)!;

    internal static object BuildOptions(NetdiskProviderKind kind, params (string Name, object Value)[] overrides)
    {
        var baseOpts = OptionsType.GetMethod("ForProvider", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [kind])!;
        var clone = OptionsType.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance)!.Invoke(baseOpts, null)!;
        foreach (var (name, value) in overrides)
        {
            var prop = OptionsType.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"Unknown TransferOptions property: {name}");
            prop.SetValue(clone, value);
        }
        return clone;
    }

    internal static ModLoader.LoaderCombo<string> Create(
        string name,
        string archive,
        NetdiskResolvedDownload resolved,
        Func<CancellationToken, Task<NetdiskResolvedDownload>>? refreshAsync = null,
        Func<string, bool>? isUrlExpiringSoon = null) =>
        (ModLoader.LoaderCombo<string>)Bridge.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [name, archive, resolved, refreshAsync, isUrlExpiringSoon])!;

    internal static ModLoader.LoaderCombo<string> CreateWithOptions(
        string name,
        string archive,
        NetdiskResolvedDownload resolved,
        Func<CancellationToken, Task<NetdiskResolvedDownload>>? refreshAsync,
        object? options,
        Func<string, bool>? isUrlExpiringSoon = null) =>
        (ModLoader.LoaderCombo<string>)Bridge.GetMethod("CreateWithOptions", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [name, archive, resolved, refreshAsync, options, isUrlExpiringSoon])!;

    internal static Task WaitAsync(ModLoader.LoaderCombo<string> task, CancellationToken token = default) =>
        (Task)Bridge.GetMethod("WaitAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [task, token])!;

    internal static string PartPath(string archive) =>
        (string)Bridge.GetMethod("PartPath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [archive])!;

    internal static string ChunksPath(string archive) =>
        (string)Bridge.GetMethod("ChunksPath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [archive])!;

    internal static string DeterministicCacheDir(string root, string providerKey, string shareKey, string fileName, long expectedSize) =>
        (string)Bridge.GetMethod("DeterministicCacheDir", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [root, providerKey, shareKey, fileName, expectedSize])!;

    internal static int HostThrottleCount =>
        (int)Bridge.GetProperty("HostThrottleCount", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    internal static void ResetHostThrottle(string? authority = null) =>
        Bridge.GetMethod("ResetHostThrottle", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [authority]);

    internal static int GetHostEffectiveLimit(string url, int maxConcurrency) =>
        (int)Bridge.GetMethod("GetHostEffectiveLimit", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [url, maxConcurrency])!;

    internal static void TouchHostThrottleForTest(string url) =>
        Bridge.GetMethod("GetHostThrottle", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [url]);
}
