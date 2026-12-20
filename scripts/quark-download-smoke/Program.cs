using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using PCL;
using PCL.Core.Minecraft.Launcher;
using PCL.Network;
using PCL.Network.Loaders;

internal static class Program
{
    private const string Secret = "smoke-private-token";
    private const string RefreshedSecret = "smoke-refreshed-token";
    private const string Signature = "smoke-signed-query";
    private static int _checks;
    private static void Check(bool condition, string message) { _checks++; if (!condition) throw new Exception(message); }
    private static readonly Type Bridge = typeof(DownloadFile).Assembly.GetType("PCL.QuarkNativeDownload", throwOnError: true)!;
    private static ModLoader.LoaderCombo<string> Create(string name, string path, QuarkOwnedDownload owned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync = null) =>
        (ModLoader.LoaderCombo<string>)Bridge.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [name, path, owned, refreshAsync])!;
    private static string PartPath(string path) =>
        (string)Bridge.GetMethod("PartPath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [path])!;
    private static string DeterministicCacheDir(string root, string key, string fileName, long size) =>
        (string)Bridge.GetMethod("DeterministicCacheDir", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [root, key, fileName, size])!;
    private static Task Wait(ModLoader.LoaderCombo<string> task, CancellationToken token = default) =>
        (Task)Bridge.GetMethod("WaitAsync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [task, token])!;
    private static Task GetIoCompletion(LoaderDownload loader)
    {
        var prop = loader.GetType().GetProperty("IoCompletion", BindingFlags.Instance | BindingFlags.NonPublic);
        return prop is not null ? (Task)prop.GetValue(loader)! : loader.Completion;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        var launcher = Path.GetFullPath(args[0]);
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var path = Path.Combine(launcher, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        try { Run(args).GetAwaiter().GetResult(); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task Run(string[] args)
    {
        var scratch = Path.GetFullPath(args[1]);
        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
        Directory.CreateDirectory(scratch);
        foreach (var key in new[] { "PCL_PATH", "PCL_PATH_SHARED", "PCL_PATH_LOCAL", "PCL_PATH_TEMP" })
            Environment.SetEnvironmentVariable(key, Path.Combine(scratch, key));
        InitializeDefaults();
        // Native completion refreshes the download button; no real launcher/window is started.
        ModMain.frmMain = (FormMain)RuntimeHelpers.GetUninitializedObject(typeof(FormMain));
        typeof(FormMain).GetField("BtnExtraDownload", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(ModMain.frmMain, RuntimeHelpers.GetUninitializedObject(typeof(MyExtraButton)));
        typeof(PCL.Core.IO.Net.NetworkService).GetMethod("_Start", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        using var server = new FixtureServer();
        var headers = new Dictionary<string, string> { ["Cookie"] = "x_pan_access_token=" + Secret, ["Referer"] = "https://pan.quark.cn/" };
        var session = new QuarkOpenSession("dummy-access", "dummy-refresh", "dummy-device", 0, 0);
        const int size = 8 * 1024 * 1024;
        var path = Path.Combine(scratch, "native-download.bin");
        var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "protected?sig=" + Signature, "pack.zip", headers), session, expectedSize: size);
        var task = Create("测试单文件", path, owned);
        var downloader = task.GetLoaderList().OfType<LoaderDownload>().Single();
        var file = downloader.files.Single();
        Check(file.Check!.actualSize == size && !file.Check.canUseExistsFile, "Native file must enforce expected size and reject stale local files");
        headers["Cookie"] = "mutated";
        Check(file.RequestHeaders["Cookie"].EndsWith(Secret, StringComparison.Ordinal), "Request headers must be an immutable snapshot");
        task.Start(path); ModLoader.LoaderTaskbarAdd(task);
        var waiting = Wait(task); var sawProgress = false; var sawSpeed = false;
        while (!waiting.IsCompleted)
        {
            sawProgress |= task.Progress > 0.05 && task.Progress < 0.99 && file.DownloadedBytes > 0;
            sawSpeed |= file.Speed > 0;
            await Task.Delay(20);
        }
        await waiting;
        Console.WriteLine("Native states: task=" + task.State + " loader=" + downloader.State + " file=" + file.State + " bytes=" + file.DownloadedBytes + " exists=" + File.Exists(path));
        Check(task.State == ModBase.LoadState.Finished && file.State == NetState.Finished, "Native task must finish");
        Check(sawProgress && sawSpeed, "Native task must expose live percentage, bytes and speed");
        Check(new FileInfo(path).Length == size && !File.Exists(PartPath(path)), "Native download must write exact expected bytes and remove .part");
        Check(ModLoader.loaderTaskbar.Contains(task), "Real native task must be registered in the task list");
        ModLoader.loaderTaskbar.Remove(task);
        Check(server.Cookies.TryGetValue("/protected", out var cookie) && cookie == "x_pan_access_token=" + Secret, "Session cookie must reach the selected CDN request");
        Check(server.Count("/protected") == 1, "Private transfer must avoid unauthenticated Range probes");

        // P2: Deterministic cache directory
        var dirA = DeterministicCacheDir(scratch, "share-1", "pack.zip", 1024);
        var dirB = DeterministicCacheDir(scratch, "share-1", "pack.zip", 1024);
        var dirC = DeterministicCacheDir(scratch, "share-1", "pack.zip", 2048);
        Check(dirA == dirB && dirA != dirC, "DeterministicCacheDir must be stable for identical inputs and vary with size");

        // P2: HTTP 403 auto-refresh + Range resume from existing .part file
        var resumePath = Path.Combine(scratch, "resume-403.bin");
        var resumePart = PartPath(resumePath);
        const int partialBytes = 256 * 1024;
        var seed = new byte[partialBytes];
        Array.Fill<byte>(seed, 42);
        File.WriteAllBytes(resumePart, seed);
        var refreshCalls = 0;
        var refreshedHeaders = new Dictionary<string, string> { ["Cookie"] = "x_pan_access_token=" + RefreshedSecret };
        var resumeOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "expired?sig=" + Signature, "pack.zip", file.RequestHeaders), session, expectedSize: size, ownedFid: "fid-1");
        var resumeTask = Create("测试刷新续传", resumePath, resumeOwned, ct =>
        {
            refreshCalls++;
            return Task.FromResult(new QuarkOwnedDownload(new QuarkDownload(server.Url + "resumed?sig=fresh", "pack.zip", refreshedHeaders), session, expectedSize: size, ownedFid: "fid-1"));
        });
        resumeTask.Start(resumePath);
        await Wait(resumeTask);
        Check(refreshCalls == 1, "HTTP 403 must trigger URL refresh callback once");
        Check(server.RangeHeaders.TryGetValue("/resumed", out var range) && range == $"bytes={partialBytes}-", "Refreshed request must resume via Range header");
        Check(server.Cookies["/resumed"] == "x_pan_access_token=" + RefreshedSecret, "Refreshed headers must be sent to new URL");
        Check(new FileInfo(resumePath).Length == size && !File.Exists(resumePart), "Resumed file must reach exact expected size and remove .part");

        // P2: Pre-emptive refresh when auth_key is already expired
        var expiringPath = Path.Combine(scratch, "expiring.bin");
        var expiringCalls = 0;
        var pastTs = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        var expiringOwned = new QuarkOwnedDownload(
            new QuarkDownload(server.Url + $"protected?auth_key={pastTs}-0-0-abc", "pack.zip", file.RequestHeaders),
            session, expectedSize: size, ownedFid: "fid-2");
        var expiringTask = Create("测试预刷新", expiringPath, expiringOwned, ct =>
        {
            expiringCalls++;
            return Task.FromResult(new QuarkOwnedDownload(new QuarkDownload(server.Url + "resumed?sig=pre", "pack.zip", refreshedHeaders), session, expectedSize: size, ownedFid: "fid-2"));
        });
        expiringTask.Start(expiringPath);
        await Wait(expiringTask);
        Check(expiringCalls == 1, "Expiring auth_key URL must refresh pre-emptively before requesting CDN");
        Check(new FileInfo(expiringPath).Length == size, "Pre-refreshed download must write exact expected size");

        // Public download must not inherit private Quark cookie
        var publicPath = Path.Combine(scratch, "public.bin");
        var publicFile = new DownloadFile([server.Url + "public"], publicPath, new ModBase.FileChecker(actualSize: 1024));
        await FileDownloader.DownloadAsync(publicFile.Urls, publicPath, enableParallelChunks: false, trackedFile: publicFile);
        Check(server.Cookies["/public"] == "", "A later public file must not inherit the Quark session cookie");

        // Denied (412) and redirect (302) via QuarkNativeDownload
        foreach (var endpoint in new[] { "denied", "redirect" })
        {
            var target = Path.Combine(scratch, endpoint + ".bin");
            var privateOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + endpoint + "?sig=" + Signature, "pack.zip", file.RequestHeaders), session, expectedSize: 1024);
            var privateTask = Create("测试拒绝-" + endpoint, target, privateOwned);
            privateTask.Start(target);
            try { await Wait(privateTask); throw new Exception("Expected rejection"); }
            catch (HttpRequestException ex)
            {
                Check(ex.StatusCode == (endpoint == "denied" ? HttpStatusCode.PreconditionFailed : HttpStatusCode.Redirect), "Native failure must retain HTTP status");
                Check(!ex.ToString().Contains(Secret) && !ex.ToString().Contains(Signature), "Native errors must redact authorization and signed URLs");
            }
            Check(!File.Exists(target) && !File.Exists(PartPath(target)), "Rejected download must leave no archive or .part file");
            Check(server.Count("/" + endpoint) == 1, "Refused private request must not be retried repeatedly");
        }
        Check(server.Count("/leak") == 0, "Private headers must never follow a redirect");

        // Wrong-sized payload via QuarkNativeDownload
        var mismatch = Path.Combine(scratch, "mismatch.bin");
        var mismatchOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "public", "pack.zip", file.RequestHeaders), session, expectedSize: 2048);
        var mismatchTask = Create("测试大小不符", mismatch, mismatchOwned);
        mismatchTask.Start(mismatch);
        try { await Wait(mismatchTask); throw new Exception("Expected size mismatch"); }
        catch (IOException) { Check(!File.Exists(mismatch) && !File.Exists(PartPath(mismatch)), "Wrong-sized payload must never become an installed archive or leave .part"); }

        // Cancellation preserves .part for resume and aborts the native task cleanly
        foreach (var nativeAbort in new[] { false, true })
        {
            var cancelPath = Path.Combine(scratch, nativeAbort ? "native-abort.bin" : "token-abort.bin");
            var cancelOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "slow?sig=" + Signature, "pack.zip", file.RequestHeaders), session, expectedSize: size);
            var cancelTask = Create("测试取消", cancelPath, cancelOwned);
            var tracked = cancelTask.GetLoaderList().OfType<LoaderDownload>().Single().files.Single();
            using var cts = new CancellationTokenSource();
            cancelTask.Start(cancelPath); var pending = Wait(cancelTask, cts.Token);
            await Until(() => tracked.DownloadedBytes > 0, "Download did not begin before cancellation");
            if (nativeAbort) cancelTask.Abort(); else cts.Cancel();
            try { await pending; throw new Exception("Cancellation must stop installation handoff"); }
            catch (OperationCanceledException) { Check(cancelTask.State == ModBase.LoadState.Aborted, "Cancellation must abort the real native task"); }
            Check(!File.Exists(cancelPath), "Cancelled download must never produce a final archive");
        }

        // Sticky cancellation race protection
        var latePath = Path.Combine(scratch, "late-start.bin");
        var lateOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "late", "pack.zip", file.RequestHeaders), session, expectedSize: 1024);
        var lateTask = Create("测试取消竞态", latePath, lateOwned);
        var lateLoader = lateTask.GetLoaderList().OfType<LoaderDownload>().Single();
        lateTask.Abort();
        lateTask.State = ModBase.LoadState.Finished;
        try { await Wait(lateTask); throw new Exception("A late Finished state must not undo cancellation"); }
        catch (OperationCanceledException) { Check(true, "Sticky cancellation wins over a late Finished state"); }
        lateLoader.Start();
        await GetIoCompletion(lateLoader).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Check(server.Count("/late") == 0 && !File.Exists(latePath), "A cancelled task must not start delayed native IO");

        // Large file (>=16 MiB) must use 4 MiB chunked Range requests and report NetManager.FileRemain + DownloadSpeed
        const int chunkedSize = 20 * 1024 * 1024;
        var chunkedPath = Path.Combine(scratch, "chunked-20m.bin");
        var chunkedOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "chunked?sig=" + Signature, "big.zip", file.RequestHeaders), session, expectedSize: chunkedSize);
        var chunkedTask = Create("测试分片并发", chunkedPath, chunkedOwned);
        var chunkedFile = chunkedTask.GetLoaderList().OfType<LoaderDownload>().Single().files.Single();
        chunkedTask.Start(chunkedPath);
        var chunkedWait = Wait(chunkedTask);
        var sawRemain = false;
        var sawGlobalSpeed = false;
        var sawChunkProgress = false;
        while (!chunkedWait.IsCompleted)
        {
            sawRemain |= ModNet.NetManager.FileRemain == 1;
            sawGlobalSpeed |= ModNet.NetManager.Speed > 0;
            sawChunkProgress |= chunkedTask.Progress > 0.05 && chunkedTask.Progress < 0.99 && chunkedFile.Speed > 0;
            await Task.Delay(20);
        }
        await chunkedWait;
        Check(server.Count("/chunked") >= 5, "Large Quark download must issue >=5 chunked Range requests (got " + server.Count("/chunked") + ")");
        Check(sawRemain, "Chunked task must register with NetManager so FileRemain == 1");
        Check(sawGlobalSpeed, "Chunked task must report downloaded bytes to DownloadResourceManager so Speed > 0");
        Check(sawChunkProgress, "Chunked task must expose live progress and file speed");
        Check(ModNet.NetManager.FileRemain == 0, "NetManager.FileRemain must return to 0 after completion");
        Check(new FileInfo(chunkedPath).Length == chunkedSize && !File.Exists(PartPath(chunkedPath)) && !File.Exists(chunkedPath + ".chunks"), "Chunked download must match exact size and clean up .part/.chunks");

        Console.WriteLine("PASS: " + _checks + " actual native downloader/task checks (progress, speed, headers, chunked Range, NetManager, P2 refresh+resume, cancellation, redirects, size and errors)");
    }

    private static async Task Until(Func<bool> condition, string error)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition()) { if (DateTime.UtcNow >= until) throw new Exception(error); await Task.Delay(20); }
    }

    private static void InitializeDefaults()
    {
        var service = typeof(PCL.Core.App.Configuration.ConfigService);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        service.GetMethod("_InitializeConfigItems", flags)!.Invoke(null, null);
        service.GetField("_isConfigItemsInitialized", flags)!.SetValue(null, true);
        var items = (System.Collections.IDictionary)service.GetField("_Items", flags)!.GetValue(null)!;
        foreach (var item in items.Values)
        {
            var type = item!.GetType();
            type.GetProperty("EnableCache")!.SetValue(item, true);
            var value = type.GetProperty("DefaultValueNoType")!.GetValue(item);
            var cache = type.GetField("_valueCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(item)!;
            cache.GetType().GetMethod("Write")!.Invoke(cache, new[] { value, null });
            type.GetField("_valueCache", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(item, cache);
        }
    }

    private sealed class FixtureServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _worker;
        internal readonly ConcurrentDictionary<string, string> Cookies = new();
        internal readonly ConcurrentDictionary<string, string> RangeHeaders = new();
        private readonly ConcurrentDictionary<string, int> _counts = new();
        internal string Url { get; }
        internal int Count(string path) => _counts.GetValueOrDefault(path);
        internal FixtureServer()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
            Url = "http://127.0.0.1:" + port + "/"; _listener.Prefixes.Add(Url); _listener.Start();
            _worker = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); } catch { break; }
                    _ = Serve(context);
                }
            });
        }
        private async Task Serve(HttpListenerContext context)
        {
            var path = context.Request.Url!.AbsolutePath;
            _counts.AddOrUpdate(path, 1, (_, count) => count + 1);
            Cookies[path] = context.Request.Headers["Cookie"] ?? "";
            RangeHeaders[path] = context.Request.Headers["Range"] ?? "";
            try
            {
                if (path == "/redirect") { context.Response.Redirect(Url + "leak"); return; }
                if (path == "/denied") { context.Response.StatusCode = 412; return; }
                if (path == "/expired") { context.Response.StatusCode = 403; return; }
                if ((path is "/protected" or "/slow" or "/chunked") && Cookies[path] != "x_pan_access_token=" + Secret) { context.Response.StatusCode = 401; return; }
                if (path == "/resumed" && Cookies[path] != "x_pan_access_token=" + RefreshedSecret) { context.Response.StatusCode = 401; return; }

                var totalSize = path == "/chunked" ? 20 * 1024 * 1024 : path is "/protected" or "/slow" or "/resumed" ? 8 * 1024 * 1024 : 1024;
                var startOffset = 0;
                var endOffset = totalSize - 1;
                var rangeHeader = context.Request.Headers["Range"];
                if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var spec = rangeHeader["bytes=".Length..].Split('-');
                    if (spec.Length == 2 && int.TryParse(spec[0], out var parsedStart) && parsedStart >= 0 && parsedStart < totalSize)
                    {
                        var parsedEnd = totalSize - 1;
                        if (spec[1].Length > 0 && int.TryParse(spec[1], out var explicitEnd))
                            parsedEnd = Math.Min(totalSize - 1, explicitEnd);
                        if (parsedEnd >= parsedStart && (parsedStart > 0 || parsedEnd < totalSize - 1))
                        {
                            startOffset = parsedStart;
                            endOffset = parsedEnd;
                            context.Response.StatusCode = 206;
                            context.Response.AddHeader("Content-Range", $"bytes {startOffset}-{endOffset}/{totalSize}");
                        }
                    }
                }
                var remaining = endOffset - startOffset + 1;
                context.Response.ContentLength64 = remaining;
                var buffer = new byte[64 * 1024]; Array.Fill<byte>(buffer, 42);
                for (; remaining > 0; remaining -= buffer.Length)
                {
                    await context.Response.OutputStream.WriteAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), _stop.Token);
                    if (path is "/protected" or "/slow" or "/chunked") { await context.Response.OutputStream.FlushAsync(); await Task.Delay(path == "/chunked" ? 6 : 15, _stop.Token); }
                }
            }
            catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
            finally { context.Response.Close(); }
        }
        public void Dispose() { _stop.Cancel(); _listener.Stop(); _listener.Close(); _worker.GetAwaiter().GetResult(); _stop.Dispose(); }
    }
}
