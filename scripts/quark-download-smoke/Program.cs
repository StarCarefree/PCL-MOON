using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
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
    private static readonly Type OptionsType = Bridge.GetNestedType("TransferOptions", BindingFlags.NonPublic)!;

    private static ModLoader.LoaderCombo<string> Create(string name, string path, QuarkOwnedDownload owned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync = null) =>
        (ModLoader.LoaderCombo<string>)Bridge.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [name, path, owned, refreshAsync])!;

    private static ModLoader.LoaderCombo<string> CreateWithOptions(string name, string path, QuarkOwnedDownload owned,
        Func<CancellationToken, Task<QuarkOwnedDownload>>? refreshAsync, object? options) =>
        (ModLoader.LoaderCombo<string>)Bridge.GetMethod("CreateWithOptions", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [name, path, owned, refreshAsync, options])!;

    private static object BuildOptions(params (string Name, object Value)[] overrides)
    {
        var opts = Activator.CreateInstance(OptionsType)!;
        foreach (var (name, value) in overrides)
        {
            var prop = OptionsType.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception($"Unknown TransferOptions property: {name}");
            prop.SetValue(opts, value);
        }
        return opts;
    }

    private static string PartPath(string path) =>
        (string)Bridge.GetMethod("PartPath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [path])!;
    private static string ChunksPath(string path) =>
        (string)Bridge.GetMethod("ChunksPath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [path])!;
    private static string DeterministicCacheDir(string root, string key, string fileName, long size) =>
        (string)Bridge.GetMethod("DeterministicCacheDir", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [root, key, fileName, size])!;
    private static void ResetHostThrottle(string? authority = null) =>
        Bridge.GetMethod("ResetHostThrottle", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [authority]);
    private static int GetHostEffectiveLimit(string url, int maxConcurrency) =>
        (int)Bridge.GetMethod("GetHostEffectiveLimit", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [url, maxConcurrency])!;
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
        ModMain.frmMain = (FormMain)RuntimeHelpers.GetUninitializedObject(typeof(FormMain));
        typeof(FormMain).GetField("BtnExtraDownload", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(ModMain.frmMain, RuntimeHelpers.GetUninitializedObject(typeof(MyExtraButton)));
        typeof(PCL.Core.IO.Net.NetworkService).GetMethod("_Start", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

        var session = new QuarkOpenSession("dummy-access", "dummy-refresh", "dummy-device", 0, 0);
        var baseHeaders = new Dictionary<string, string> { ["Cookie"] = "x_pan_access_token=" + Secret, ["Referer"] = "https://pan.quark.cn/" };

        await RunCoreSmokeChecksAsync(scratch, session, baseHeaders);
        await RunSpeedupComparisonSimAsync(scratch, session, baseHeaders);
        await RunSlowTailStealingSimAsync(scratch, session, baseHeaders);
        await RunZombieReadTimeoutSimAsync(scratch, session, baseHeaders);
        await RunRateLimit429And503SimAsync(scratch, session, baseHeaders);
        await RunDynamicSegmentResumeSimAsync(scratch, session, baseHeaders);
        await RunRangeFallbackAndProtocolSimAsync(scratch, session, baseHeaders);
        await RunChunkedRefreshErrorPreservesCheckpointSimAsync(scratch, session, baseHeaders);
        await RunCrossTaskCooldownCancelNoDeadlockSimAsync(scratch, session, baseHeaders);

        Console.WriteLine("PASS: " + _checks + " native downloader & simulation checks passed (100% byte/SHA-256 verified)");
    }

    private static async Task RunCoreSmokeChecksAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> baseHeaders)
    {
        ResetHostThrottle();
        using var server = new FixtureServer();
        var headers = new Dictionary<string, string>(baseHeaders);

        // 1. Small file (< 1 MiB) must stay single sequential request without Range probes
        const int smallSize = 512 * 1024;
        var smallPath = Path.Combine(scratch, "native-small.bin");
        var smallOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "protected-small?sig=" + Signature, "small.zip", headers), session, expectedSize: smallSize);
        var smallTask = Create("测试小文件顺序下载", smallPath, smallOwned);
        smallTask.Start(smallPath);
        await Wait(smallTask);
        Check(server.Count("/protected-small") == 1, "Small private transfer (<1 MiB) must issue exactly 1 sequential request without Range probes");
        Check(server.Cookies.TryGetValue("/protected-small", out var smallCookie) && smallCookie == "x_pan_access_token=" + Secret, "Session cookie must reach small CDN request");
        VerifyFileDeterministic(smallPath, smallSize, "small sequential");

        // 2. 8 MiB native download: live progress, speed, immutable headers, taskbar integration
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
        Check(!File.Exists(PartPath(path)) && !File.Exists(ChunksPath(path)), "Native download must remove .part and .chunks");
        VerifyFileDeterministic(path, size, "8 MiB native download");
        Check(ModLoader.loaderTaskbar.Contains(task), "Real native task must be registered in the task list");
        ModLoader.loaderTaskbar.Remove(task);
        Check(server.Cookies.TryGetValue("/protected", out var cookie) && cookie == "x_pan_access_token=" + Secret, "Session cookie must reach the selected CDN request");
        Check(server.Count("/protected") >= 16, "8 MiB transfer should now use dynamic parallel segments (got " + server.Count("/protected") + ")");

        // 3. Deterministic cache directory
        var dirA = DeterministicCacheDir(scratch, "share-1", "pack.zip", 1024);
        var dirB = DeterministicCacheDir(scratch, "share-1", "pack.zip", 1024);
        var dirC = DeterministicCacheDir(scratch, "share-1", "pack.zip", 2048);
        Check(dirA == dirB && dirA != dirC, "DeterministicCacheDir must be stable for identical inputs and vary with size");

        // 4. HTTP 403 auto-refresh + legacy .part (no .chunks) sequential Range resume
        var resumePath = Path.Combine(scratch, "resume-403.bin");
        var resumePart = PartPath(resumePath);
        const int partialBytes = 256 * 1024;
        var seed = new byte[partialBytes];
        FillDeterministic(seed, 0);
        File.WriteAllBytes(resumePart, seed);
        var refreshCalls = 0;
        var refreshedHeaders = new Dictionary<string, string> { ["Cookie"] = "x_pan_access_token=" + RefreshedSecret };
        var resumeOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "expired?sig=" + Signature, "pack.zip", file.RequestHeaders), session, expectedSize: size, ownedFid: "fid-1");
        var resumeTask = Create("测试刷新续传", resumePath, resumeOwned, ct =>
        {
            Interlocked.Increment(ref refreshCalls);
            return Task.FromResult(new QuarkOwnedDownload(new QuarkDownload(server.Url + "resumed?sig=fresh", "pack.zip", refreshedHeaders), session, expectedSize: size, ownedFid: "fid-1"));
        });
        resumeTask.Start(resumePath);
        await Wait(resumeTask);
        Check(refreshCalls == 1, "HTTP 403 must trigger URL refresh callback once");
        Check(server.RangeHeaders.TryGetValue("/resumed", out var range) && range == $"bytes={partialBytes}-", "Legacy .part resume must send open-ended Range header");
        Check(server.Cookies["/resumed"] == "x_pan_access_token=" + RefreshedSecret, "Refreshed headers must be sent to new URL");
        Check(!File.Exists(resumePart), "Resumed file must remove .part");
        VerifyFileDeterministic(resumePath, size, "legacy 403 resume");

        // 5. Pre-emptive refresh when auth_key is expired (concurrent 32-worker deduplication)
        var expiringPath = Path.Combine(scratch, "expiring.bin");
        var expiringCalls = 0;
        var pastTs = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        var expiringOwned = new QuarkOwnedDownload(
            new QuarkDownload(server.Url + $"protected?auth_key={pastTs}-0-0-abc", "pack.zip", file.RequestHeaders),
            session, expectedSize: size, ownedFid: "fid-2");
        var expiringTask = Create("测试预刷新", expiringPath, expiringOwned, ct =>
        {
            Interlocked.Increment(ref expiringCalls);
            return Task.FromResult(new QuarkOwnedDownload(new QuarkDownload(server.Url + "resumed?sig=pre", "pack.zip", refreshedHeaders), session, expectedSize: size, ownedFid: "fid-2"));
        });
        expiringTask.Start(expiringPath);
        await Wait(expiringTask);
        Check(expiringCalls == 1, "Expiring auth_key URL must refresh pre-emptively once across all concurrent workers (got " + expiringCalls + ")");
        VerifyFileDeterministic(expiringPath, size, "pre-emptive refresh");

        // 6. Public download must not inherit private Quark cookie
        var publicPath = Path.Combine(scratch, "public.bin");
        var publicFile = new DownloadFile([server.Url + "public"], publicPath, new ModBase.FileChecker(actualSize: 1024));
        await FileDownloader.DownloadAsync(publicFile.Urls, publicPath, enableParallelChunks: false, trackedFile: publicFile);
        Check(server.Cookies["/public"] == "", "A later public file must not inherit the Quark session cookie");

        // 7. Denied (412) and redirect (302) via QuarkNativeDownload (both sequential and chunked)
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
            Check(!File.Exists(target) && !File.Exists(PartPath(target)) && !File.Exists(ChunksPath(target)), "Rejected download must leave no archive/.part/.chunks");
            Check(server.Count("/" + endpoint) == 1, "Refused small private request must not be retried repeatedly");

            var bigTarget = Path.Combine(scratch, endpoint + "-chunked.bin");
            var bigOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + endpoint + "?sig=" + Signature, "pack.zip", file.RequestHeaders), session, expectedSize: 2 * 1024 * 1024);
            var bigTask = Create("测试分片拒绝-" + endpoint, bigTarget, bigOwned);
            bigTask.Start(bigTarget);
            try { await Wait(bigTask); throw new Exception("Expected chunked rejection"); }
            catch (HttpRequestException ex)
            {
                Check(ex.StatusCode == (endpoint == "denied" ? HttpStatusCode.PreconditionFailed : HttpStatusCode.Redirect), "Chunked failure must retain HTTP status");
                Check(!ex.ToString().Contains(Secret) && !ex.ToString().Contains(Signature), "Chunked errors must redact secrets");
            }
            Check(!File.Exists(bigTarget) && !File.Exists(PartPath(bigTarget)) && !File.Exists(ChunksPath(bigTarget)), "Rejected chunked download must clean up .part and .chunks");
        }
        Check(server.Count("/leak") == 0, "Private headers must never follow a redirect");

        // 8. Wrong-sized payload via QuarkNativeDownload
        var mismatch = Path.Combine(scratch, "mismatch.bin");
        var mismatchOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "public", "pack.zip", file.RequestHeaders), session, expectedSize: 2048);
        var mismatchTask = Create("测试大小不符", mismatch, mismatchOwned);
        mismatchTask.Start(mismatch);
        try { await Wait(mismatchTask); throw new Exception("Expected size mismatch"); }
        catch (IOException) { Check(!File.Exists(mismatch) && !File.Exists(PartPath(mismatch)), "Wrong-sized payload must never become an installed archive or leave .part"); }

        // 9. Cancellation preserves .part/.chunks and aborts cleanly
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

        // 10. Sticky cancellation race protection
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

        // 11. Corrupt/unknown .chunks file must safely recover without crash or data corruption
        var corruptPath = Path.Combine(scratch, "corrupt-chunks.bin");
        const int corruptSize = 2 * 1024 * 1024;
        File.WriteAllBytes(PartPath(corruptPath), new byte[corruptSize]);
        File.WriteAllBytes(ChunksPath(corruptPath), Encoding.ASCII.GetBytes("NOPE-CORRUPT-STATE-HEADER"));
        var corruptOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "corrupt-test?sig=" + Signature, "corrupt.zip", file.RequestHeaders), session, expectedSize: corruptSize);
        var corruptTask = Create("测试异常状态兼容", corruptPath, corruptOwned);
        corruptTask.Start(corruptPath);
        await Wait(corruptTask);
        VerifyFileDeterministic(corruptPath, corruptSize, "corrupt .chunks recovery");

        // 12. Large 20 MiB download: 64-concurrency ceiling + NetManager integration + sparse cleanup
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
        Check(server.Count("/chunked") >= 32, "20 MiB download must issue high-concurrency Range segments (got " + server.Count("/chunked") + ")");
        Check(server.PeakConcurrent("/chunked") >= 32, "20 MiB download should reach >=32 concurrent connections (got " + server.PeakConcurrent("/chunked") + ")");
        Check(sawRemain, "Chunked task must register with NetManager so FileRemain == 1");
        Check(sawGlobalSpeed, "Chunked task must report downloaded bytes to DownloadResourceManager so Speed > 0");
        Check(sawChunkProgress, "Chunked task must expose live progress and file speed");
        Check(ModNet.NetManager.FileRemain == 0, "NetManager.FileRemain must return to 0 after completion");
        Check(!File.Exists(PartPath(chunkedPath)) && !File.Exists(ChunksPath(chunkedPath)), "Chunked download must clean up .part/.chunks");
        VerifyFileDeterministic(chunkedPath, chunkedSize, "20 MiB chunked");
        Check(server.AllHttp11 && server.AllIdentityEncoding, "Core smoke requests must all use HTTP/1.1 and Accept-Encoding: identity");
        Console.WriteLine($"Core smoke OK: 20MiB requests={server.Count("/chunked")}, peakConcurrent={server.PeakConcurrent("/chunked")}");
    }

    // Sim 1: Per-connection rate limit comparison (4 baseline vs 64 optimized)
    private static async Task RunSpeedupComparisonSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 6 * 1024 * 1024;
        const int perConnBytesPerSec = 128 * 1024;

        using var server = new SimServer(async (ctx, state, ct) =>
        {
            await ServeRangePacedAsync(ctx, state, fileSize, perConnBytesPerSec, ct);
        });
        ResetHostThrottle(new Uri(server.Url).Authority);

        var oldPath = Path.Combine(scratch, "sim-speed-4.bin");
        var oldOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "throttled", "pack.zip", headers), session, expectedSize: fileSize);
        var oldOpts = BuildOptions(("MaxConcurrency", 4), ("MinInitialSegmentSize", 256L * 1024));
        var swOld = Stopwatch.StartNew();
        var oldTask = CreateWithOptions("限速基线-4并发", oldPath, oldOwned, null, oldOpts);
        oldTask.Start(oldPath);
        await Wait(oldTask);
        swOld.Stop();
        var oldPeak = server.PeakConcurrent;
        VerifyFileDeterministic(oldPath, fileSize, "sim-speed-4");

        server.ResetStats();
        ResetHostThrottle(new Uri(server.Url).Authority);

        var newPath = Path.Combine(scratch, "sim-speed-64.bin");
        var newOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "throttled", "pack.zip", headers), session, expectedSize: fileSize);
        var newOpts = BuildOptions(("MaxConcurrency", 64), ("MinInitialSegmentSize", 256L * 1024));
        var swNew = Stopwatch.StartNew();
        var newTask = CreateWithOptions("限速优化-64并发", newPath, newOwned, null, newOpts);
        newTask.Start(newPath);
        await Wait(newTask);
        swNew.Stop();
        var newPeak = server.PeakConcurrent;
        VerifyFileDeterministic(newPath, fileSize, "sim-speed-64");

        var speedup = swOld.Elapsed.TotalMilliseconds / Math.Max(1.0, swNew.Elapsed.TotalMilliseconds);
        Console.WriteLine($"[Sim 1: Per-Conn 128KiB/s, 6MiB] baseline(4)={swOld.ElapsedMilliseconds}ms (peak={oldPeak}) vs opt(64)={swNew.ElapsedMilliseconds}ms (peak={newPeak}), speedup={speedup:F2}x");
        Check(oldPeak <= 4, $"Baseline peak concurrency should be <=4 (got {oldPeak})");
        Check(newPeak >= 16, $"Optimized peak concurrency should rise significantly (got {newPeak})");
        Check(speedup >= 4.0, $"Optimized download must achieve >=4.0x speedup over 4-worker baseline (got {speedup:F2}x)");
        Check(server.AllHttp11 && server.AllIdentityEncoding, "Sim 1 requests must use HTTP/1.1 + Accept-Encoding: identity");
    }

    // Sim 2: Slow-tail half-stealing (work-stealing)
    private static async Task RunSlowTailStealingSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 4 * 1024 * 1024;
        const int initialSegSize = 256 * 1024;
        var slowTriggered = 0;
        var stolenInSlowSegment = 0;

        using var server = new SimServer(async (ctx, state, ct) =>
        {
            var (start, end, isRange) = ParseRange(ctx, fileSize);
            if (isRange && start == 0 && Interlocked.CompareExchange(ref slowTriggered, 1, 0) == 0)
            {
                // Intentionally crawl at 512 B / 80 ms (~6.4 KiB/s -> ~41s if never stolen)
                ctx.Response.StatusCode = 206;
                ctx.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{fileSize}");
                var len = end - start + 1;
                ctx.Response.ContentLength64 = len;
                var buf = new byte[512];
                var slowStart = Stopwatch.GetTimestamp();
                long offset = start;
                long remaining = len;
                long sent = 0;
                while (remaining > 0)
                {
                    var n = (int)Math.Min(buf.Length, remaining);
                    FillDeterministic(buf.AsSpan(0, n), offset);
                    await ctx.Response.OutputStream.WriteAsync(buf.AsMemory(0, n), ct);
                    await ctx.Response.OutputStream.FlushAsync(ct);
                    state.AddBytesSent(n);
                    offset += n;
                    remaining -= n;
                    sent += n;
                    if (remaining > 0)
                    {
                        var targetMs = sent * 80.0 / 512.0;
                        var actualMs = (Stopwatch.GetTimestamp() - slowStart) * 1000.0 / Stopwatch.Frequency;
                        var delayMs = (int)(targetMs - actualMs);
                        if (delayMs > 0) await Task.Delay(delayMs, ct);
                    }
                }
                return;
            }

            if (isRange && start > 0 && start < initialSegSize)
                Interlocked.Increment(ref stolenInSlowSegment);

            await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 0, ct);
        });
        ResetHostThrottle(new Uri(server.Url).Authority);

        var path = Path.Combine(scratch, "sim-slow-tail.bin");
        var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "slow-tail", "pack.zip", headers), session, expectedSize: fileSize);
        var sw = Stopwatch.StartNew();
        var task = Create("慢尾抢尾模拟", path, owned);
        task.Start(path);
        await Wait(task);
        sw.Stop();

        VerifyFileDeterministic(path, fileSize, "sim-slow-tail");
        Console.WriteLine($"[Sim 2: Slow-Tail Work-Stealing, 4MiB] elapsed={sw.ElapsedMilliseconds}ms (solo~41000ms), stolenSubRangesInSeg0={stolenInSlowSegment}");
        Check(Volatile.Read(ref slowTriggered) == 1, "Slow-tail simulation must hit the artificially slow connection");
        Check(stolenInSlowSegment >= 2, $"Idle workers must steal tail segments from slow segment 0 (got {stolenInSlowSegment} steals)");
        Check(sw.Elapsed < TimeSpan.FromSeconds(16), $"Work-stealing should complete far below 41s solo crawl (took {sw.ElapsedMilliseconds}ms)");
    }

    // Sim 3: Zombie connection ReadAsync timeout & retry recovery
    private static async Task RunZombieReadTimeoutSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 2 * 1024 * 1024;
        const int bytesBeforeHang = 8192;
        var hungOnce = 0;
        var resumedFromTimeout = 0;

        using var server = new SimServer(async (ctx, state, ct) =>
        {
            var (start, end, isRange) = ParseRange(ctx, fileSize);
            if (isRange && start == 0 && Interlocked.CompareExchange(ref hungOnce, 1, 0) == 0)
            {
                ctx.Response.StatusCode = 206;
                ctx.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{fileSize}");
                ctx.Response.ContentLength64 = end - start + 1;
                var buf = new byte[bytesBeforeHang];
                FillDeterministic(buf, 0);
                await ctx.Response.OutputStream.WriteAsync(buf, ct);
                await ctx.Response.OutputStream.FlushAsync(ct);
                state.AddBytesSent(buf.Length);
                // Hang forever until client ReadTimeout aborts the connection or server disposes
                await Task.Delay(Timeout.Infinite, ct);
                return;
            }

            if (isRange && start == bytesBeforeHang)
                Interlocked.Increment(ref resumedFromTimeout);

            await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 0, ct);
        });
        ResetHostThrottle(new Uri(server.Url).Authority);

        var path = Path.Combine(scratch, "sim-zombie.bin");
        var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "zombie", "pack.zip", headers), session, expectedSize: fileSize);
        var opts = BuildOptions(
            ("MaxConcurrency", 8),
            ("ReadTimeout", TimeSpan.FromMilliseconds(500)),
            ("BackoffScale", 0.1));

        var sw = Stopwatch.StartNew();
        var task = CreateWithOptions("僵尸连接超时模拟", path, owned, null, opts);
        task.Start(path);
        await Wait(task);
        sw.Stop();

        VerifyFileDeterministic(path, fileSize, "sim-zombie");
        Console.WriteLine($"[Sim 3: Zombie ReadTimeout=500ms, 2MiB] elapsed={sw.ElapsedMilliseconds}ms, retryAtOffset8192={resumedFromTimeout}");
        Check(Volatile.Read(ref hungOnce) == 1, "Zombie simulation must trigger stalled connection");
        Check(resumedFromTimeout >= 1, $"Client must timeout and retry from offset {bytesBeforeHang} (got {resumedFromTimeout})");
        Check(sw.Elapsed < TimeSpan.FromSeconds(10), $"Zombie recovery should complete promptly (took {sw.ElapsedMilliseconds}ms)");
    }

    // Sim 4: HTTP 429 + Retry-After (seconds & HTTP-date 503) host cooldown & concurrency contraction
    private static async Task RunRateLimit429And503SimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 8 * 1024 * 1024;
        var total429 = 0;
        long first429Tick = 0;
        long firstPostCooldown206Tick = 0;
        var postCooldownInFlight = 0;
        var postCooldownPeak = 0;
        var postCooldownInitialPeak = 0;

        using var server = new SimServer(async (ctx, state, ct) =>
        {
            var now = Environment.TickCount64;
            var first = Volatile.Read(ref first429Tick);
            // Burst window: reject requests during the initial 200ms wave with 429 + Retry-After: 1
            if (first == 0)
            {
                Interlocked.CompareExchange(ref first429Tick, now, 0);
                first = Volatile.Read(ref first429Tick);
            }
            if (now - first < 200)
            {
                Interlocked.Increment(ref total429);
                ctx.Response.StatusCode = 429;
                ctx.Response.AddHeader("Retry-After", "1");
                return;
            }

            Interlocked.CompareExchange(ref firstPostCooldown206Tick, now, 0);
            var cur = Interlocked.Increment(ref postCooldownInFlight);
            UpdateMax(ref postCooldownPeak, cur);
            // 仅在 500ms 阶梯恢复窗口触发前统计冷却收缩峰值，避免将合法恢复后的并发误判为未收缩
            if (now - Volatile.Read(ref firstPostCooldown206Tick) < 400)
                UpdateMax(ref postCooldownInitialPeak, cur);
            var decremented = 0;
            void ReleaseInFlight()
            {
                if (Interlocked.Exchange(ref decremented, 1) == 0)
                    Interlocked.Decrement(ref postCooldownInFlight);
            }
            try
            {
                // 在写出最后一块字节前释放服务端并发计数，建立严格的 happens-before 消除 Keep-Alive 交接重叠
                await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 1024 * 1024, ct, beforeLastChunk: ReleaseInFlight);
            }
            finally
            {
                ReleaseInFlight();
            }
        });
        ResetHostThrottle(new Uri(server.Url).Authority);

        var path = Path.Combine(scratch, "sim-429.bin");
        var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "ratelimit", "pack.zip", headers), session, expectedSize: fileSize);
        var opts = BuildOptions(
            ("MaxConcurrency", 32),
            ("MinThrottleConcurrency", 8),
            ("BackoffScale", 0.1));

        var sw = Stopwatch.StartNew();
        var task = CreateWithOptions("429冷却收缩模拟", path, owned, null, opts);
        task.Start(path);
        var waitTask = Wait(task);
        var minObservedLimit = 32;
        while (!waitTask.IsCompleted)
        {
            var curLim = GetHostEffectiveLimit(server.Url + "ratelimit", 32);
            if (curLim < minObservedLimit) minObservedLimit = curLim;
            await Task.Delay(25);
        }
        await waitTask;
        sw.Stop();

        var finalLimit = GetHostEffectiveLimit(server.Url + "ratelimit", 32);
        var cooldownGapMs = Volatile.Read(ref firstPostCooldown206Tick) - Volatile.Read(ref first429Tick);
        VerifyFileDeterministic(path, fileSize, "sim-429");
        Console.WriteLine($"[Sim 4: 429 Retry-After=1s, 8MiB] 429s={total429}, cooldownGap={cooldownGapMs}ms, initialPeak={postCooldownInitialPeak}, postCooldownPeak={postCooldownPeak}, minLimit={minObservedLimit}, finalLimit={finalLimit}, elapsed={sw.ElapsedMilliseconds}ms");
        Check(total429 >= 1, "429 simulation must receive at least one 429 response");
        Check(cooldownGapMs >= 850, $"Host cooldown must honor Retry-After: 1s (observed gap {cooldownGapMs}ms)");
        Check(postCooldownInitialPeak <= 16, $"Concurrency window must halve from 32 to <=16 after 429 wave (observed initialPeak {postCooldownInitialPeak})");
        Check(postCooldownPeak <= Math.Max(16, finalLimit), $"Post-cooldown peak must stay within recovered host limit (peak={postCooldownPeak}, finalLimit={finalLimit})");
        Check(minObservedLimit >= 8 && minObservedLimit <= 16, $"Contracted host limit must be within [8, 16] (observed min {minObservedLimit})");
        Check(finalLimit >= minObservedLimit, $"Host limit should stay stable or recover after cooldown (min={minObservedLimit}, final={finalLimit})");

        // Multi-wave 429 floor check: repeated 429 waves must never shrink effective concurrency below floor 8
        var wave = 0;
        long waveStartTick = 0;
        var floor429s = 0;
        using var floorServer = new SimServer(async (ctx, state, ct) =>
        {
            var now = Environment.TickCount64;
            var curWave = Volatile.Read(ref wave);
            if (curWave < 3)
            {
                var start = Volatile.Read(ref waveStartTick);
                if (start == 0)
                {
                    Interlocked.CompareExchange(ref waveStartTick, now, 0);
                    start = Volatile.Read(ref waveStartTick);
                }
                if (now - start < 80)
                {
                    Interlocked.Increment(ref floor429s);
                    ctx.Response.StatusCode = 429;
                    ctx.Response.AddHeader("Retry-After", "0");
                    return;
                }
                // Next request after cooldown starts the next wave
                if (Interlocked.CompareExchange(ref wave, curWave + 1, curWave) == curWave)
                    Volatile.Write(ref waveStartTick, now);
                if (Volatile.Read(ref wave) < 3)
                {
                    Interlocked.Increment(ref floor429s);
                    ctx.Response.StatusCode = 429;
                    ctx.Response.AddHeader("Retry-After", "0");
                    return;
                }
            }
            await ServeRangePacedAsync(ctx, state, 2 * 1024 * 1024, bytesPerSecond: 0, ct);
        });
        ResetHostThrottle(new Uri(floorServer.Url).Authority);
        var floorPath = Path.Combine(scratch, "sim-429-floor.bin");
        var floorOwned = new QuarkOwnedDownload(new QuarkDownload(floorServer.Url + "floor", "floor.zip", headers), session, expectedSize: 2 * 1024 * 1024);
        var floorOpts = BuildOptions(("MaxConcurrency", 32), ("MinThrottleConcurrency", 8), ("BackoffScale", 0.05));
        var floorTask = CreateWithOptions("429下限模拟", floorPath, floorOwned, null, floorOpts);
        floorTask.Start(floorPath);
        var floorWait = Wait(floorTask);
        var floorMinLimit = 32;
        while (!floorWait.IsCompleted)
        {
            var lim = GetHostEffectiveLimit(floorServer.Url + "floor", 32);
            if (lim < floorMinLimit) floorMinLimit = lim;
            await Task.Delay(15);
        }
        await floorWait;
        VerifyFileDeterministic(floorPath, 2 * 1024 * 1024, "sim-429-floor");
        Check(floor429s >= 3 && floorMinLimit >= 8 && floorMinLimit <= 16, $"Repeated 429 waves must contract concurrency without dropping below 8 (429s={floor429s}, minLimit={floorMinLimit})");
        Console.WriteLine($"[Sim 4b: Multi-Wave 429 Floor] 429s={floor429s}, minLimit={floorMinLimit} (>=8)");

        // Also test HTTP 503 with HTTP-date Retry-After header
        var date503Sent = 0;
        long date503Tick = 0;
        long dateResumeTick = 0;
        using var dateServer = new SimServer(async (ctx, state, ct) =>
        {
            if (Interlocked.CompareExchange(ref date503Sent, 1, 0) == 0)
            {
                Volatile.Write(ref date503Tick, Environment.TickCount64);
                ctx.Response.StatusCode = 503;
                ctx.Response.AddHeader("Retry-After", DateTimeOffset.UtcNow.AddSeconds(2).ToString("R"));
                return;
            }
            Interlocked.CompareExchange(ref dateResumeTick, Environment.TickCount64, 0);
            await ServeRangePacedAsync(ctx, state, 512 * 1024, bytesPerSecond: 0, ct);
        });
        ResetHostThrottle(new Uri(dateServer.Url).Authority);
        var datePath = Path.Combine(scratch, "sim-503-httpdate.bin");
        var dateOwned = new QuarkOwnedDownload(new QuarkDownload(dateServer.Url + "httpdate", "small.zip", headers), session, expectedSize: 512 * 1024);
        var dateOpts = BuildOptions(("BackoffScale", 0.05));
        var dateTask = CreateWithOptions("503日期头模拟", datePath, dateOwned, null, dateOpts);
        dateTask.Start(datePath);
        await Wait(dateTask);
        var dateGap = Volatile.Read(ref dateResumeTick) - Volatile.Read(ref date503Tick);
        VerifyFileDeterministic(datePath, 512 * 1024, "sim-503-httpdate");
        Check(date503Sent == 1 && dateGap >= 900, $"HTTP 503 with HTTP-date Retry-After must pause host (gap={dateGap}ms)");
    }

    // Sim 5: Dynamic segment interrupt & byte-level resume (.chunks v2 QSEG)
    private static async Task RunDynamicSegmentResumeSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 6 * 1024 * 1024;
        var path = Path.Combine(scratch, "sim-resume-v2.bin");
        var part = PartPath(path);
        var chunks = ChunksPath(path);
        var opts = BuildOptions(("MaxConcurrency", 16), ("CheckpointInterval", TimeSpan.FromMilliseconds(200)));

        // Phase 1: download ~2 MiB then cancel
        using (var server1 = new SimServer(async (ctx, state, ct) =>
        {
            await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 128 * 1024, ct);
        }))
        {
            ResetHostThrottle(new Uri(server1.Url).Authority);
            var owned1 = new QuarkOwnedDownload(new QuarkDownload(server1.Url + "resumable", "pack.zip", headers), session, expectedSize: fileSize);
            var task1 = CreateWithOptions("断点续传-阶段1", path, owned1, null, opts);
            var tracked1 = task1.GetLoaderList().OfType<LoaderDownload>().Single().files.Single();
            using var cts = new CancellationTokenSource();
            task1.Start(path);
            var wait1 = Wait(task1, cts.Token);
            await Until(() => tracked1.DownloadedBytes >= 2 * 1024 * 1024, "Phase 1 did not reach 2 MiB before cancel");
            cts.Cancel();
            try { await wait1; throw new Exception("Phase 1 must cancel"); }
            catch (OperationCanceledException) { }
        }

        Check(!File.Exists(path), "Cancelled Phase 1 must not leave final archive");
        Check(File.Exists(part) && File.Exists(chunks), "Cancelled Phase 1 must preserve .part and v2 .chunks");
        var isSparse = (File.GetAttributes(part) & FileAttributes.SparseFile) != 0;
        var rawChunks = File.ReadAllBytes(chunks);
        Check(rawChunks.Length >= 24 && Encoding.ASCII.GetString(rawChunks, 0, 4) == "QSEG", "Checkpoint must use QSEG v2 magic header");
        Check(BitConverter.ToInt32(rawChunks, 4) == 2, "Checkpoint version must be 2");
        Check(BitConverter.ToInt64(rawChunks, 8) == fileSize, "Checkpoint must record exact expectedSize");
        var segCount = BitConverter.ToInt32(rawChunks, 16);
        long savedBytes = 0;
        for (var i = 0; i < segCount; i++)
            savedBytes += BitConverter.ToInt64(rawChunks, 24 + i * 24 + 16);
        Check(savedBytes >= 2 * 1024 * 1024 && savedBytes < fileSize, $"Checkpoint must persist byte-level segment progress (saved={savedBytes})");

        // Phase 2: fresh server instance (no lingering Phase 1 kernel send buffers) to verify exact byte-level resume
        long phase2Sent;
        var phase2Reqs = 0;
        using (var server2 = new SimServer(async (ctx, state, ct) =>
        {
            Interlocked.Increment(ref phase2Reqs);
            await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 128 * 1024, ct);
        }))
        {
            ResetHostThrottle(new Uri(server2.Url).Authority);
            var owned2 = new QuarkOwnedDownload(new QuarkDownload(server2.Url + "resumable", "pack.zip", headers), session, expectedSize: fileSize);
            var task2 = CreateWithOptions("断点续传-阶段2", path, owned2, null, opts);
            task2.Start(path);
            await Wait(task2);
            phase2Sent = server2.BytesSent;
        }

        var exactRemaining = fileSize - savedBytes;
        Check(!File.Exists(part) && !File.Exists(chunks), "Completed resumed download must clean up .part and .chunks");
        VerifyFileDeterministic(path, fileSize, "sim-resume-v2");
        Console.WriteLine($"[Sim 5: Dynamic QSEG v2 Resume, 6MiB] sparse={isSparse}, phase1Saved={savedBytes}B ({segCount} segs), phase2Reqs={phase2Reqs}, phase2ServerSent={phase2Sent}B, exactRemaining={exactRemaining}B");
        Check(phase2Sent <= exactRemaining + 256 * 1024, $"Resumed transfer must skip already downloaded bytes (sent={phase2Sent}, exactRemaining={exactRemaining}, saved={savedBytes})");
    }

    // Sim 6: HTTP 200 Range-unsupported automatic fallback to sequential + HTTP/1.1 & identity check
    private static async Task RunRangeFallbackAndProtocolSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 2 * 1024 * 1024;
        var rangeRequestsSeen = 0;
        var nonRangeRequestsSeen = 0;

        using var server = new SimServer(async (ctx, state, ct) =>
        {
            if (!string.IsNullOrEmpty(ctx.Request.Headers["Range"]))
                Interlocked.Increment(ref rangeRequestsSeen);
            else
                Interlocked.Increment(ref nonRangeRequestsSeen);

            // Always ignore Range and return HTTP 200 OK full payload
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = fileSize;
            var buf = new byte[64 * 1024];
            long offset = 0;
            while (offset < fileSize)
            {
                var n = (int)Math.Min(buf.Length, fileSize - offset);
                FillDeterministic(buf.AsSpan(0, n), offset);
                await ctx.Response.OutputStream.WriteAsync(buf.AsMemory(0, n), ct);
                state.AddBytesSent(n);
                offset += n;
            }
        });
        ResetHostThrottle(new Uri(server.Url).Authority);

        var path = Path.Combine(scratch, "sim-200-fallback.bin");
        var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "norange", "pack.zip", headers), session, expectedSize: fileSize);
        var task = Create("200降级顺序下载模拟", path, owned);
        task.Start(path);
        await Wait(task);

        Check(!File.Exists(PartPath(path)) && !File.Exists(ChunksPath(path)), "200 fallback must clean up .part and .chunks");
        VerifyFileDeterministic(path, fileSize, "sim-200-fallback");
        Check(rangeRequestsSeen >= 1 && nonRangeRequestsSeen >= 1, $"200 fallback must probe Range first then fall back to sequential (range={rangeRequestsSeen}, seq={nonRangeRequestsSeen})");
        Check(server.AllHttp11 && server.AllIdentityEncoding, "200 fallback requests must all use HTTP/1.1 and Accept-Encoding: identity");
        Console.WriteLine($"[Sim 6: HTTP 200 Fallback & Protocol] rangeProbes={rangeRequestsSeen}, seqRequests={nonRangeRequestsSeen}, http11={server.AllHttp11}, identity={server.AllIdentityEncoding}");
    }

    // Sim 7 (Regression): Chunked 403 refresh exhaustion / callback exception must retain real error and preserve .part/.chunks
    private static async Task RunChunkedRefreshErrorPreservesCheckpointSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 2 * 1024 * 1024;

        // 7a: MaxUrlRefreshes exhausted during chunked download
        var served206 = 0;
        var seg0Served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var server = new SimServer(async (ctx, state, ct) =>
        {
            var (start, _, isRange) = ParseRange(ctx, fileSize);
            if (isRange && start == 0 && Interlocked.CompareExchange(ref served206, 1, 0) == 0)
            {
                await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 0, ct);
                seg0Served.TrySetResult();
                return;
            }
            await seg0Served.Task.WaitAsync(ct);
            // Brief yield so client commits segment 0 writes before 403 exhausts refreshes
            await Task.Delay(30, ct);
            ctx.Response.StatusCode = 403;
        }))
        {
            ResetHostThrottle(new Uri(server.Url).Authority);
            var path = Path.Combine(scratch, "sim-refresh-exhausted.bin");
            var refreshCalls = 0;
            var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "always403?sig=" + Signature, "pack.zip", headers), session, expectedSize: fileSize, ownedFid: "fid-exhaust");
            var opts = BuildOptions(("MaxConcurrency", 8));
            var task = CreateWithOptions("分片403刷新耗尽回归", path, owned, ct =>
            {
                var n = Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(new QuarkOwnedDownload(new QuarkDownload(server.Url + "still403-" + n, "pack.zip", headers), session, expectedSize: fileSize, ownedFid: "fid-exhaust"));
            }, opts);
            task.Start(path);
            HttpRequestException? caught = null;
            try { await Wait(task); throw new Exception("Expected HTTP 403 when refreshes are exhausted"); }
            catch (HttpRequestException ex) { caught = ex; }

            Check(caught is not null && caught.StatusCode == HttpStatusCode.Forbidden, $"Expected HttpRequestException(403), got {caught?.StatusCode}");
            Check(refreshCalls == 3, $"Expected 3 refresh attempts before exhaustion (got {refreshCalls})");
            Check(!File.Exists(path), "Failed chunked refresh must not create final archive");
            Check(File.Exists(PartPath(path)) && File.Exists(ChunksPath(path)), "Chunked refresh exhaustion must preserve .part and .chunks for resume");
            var raw = File.ReadAllBytes(ChunksPath(path));
            Check(raw.Length >= 24 && Encoding.ASCII.GetString(raw, 0, 4) == "QSEG", "Preserved checkpoint after 403 exhaustion must be valid QSEG v2");
            long saved = 0;
            var count = BitConverter.ToInt32(raw, 16);
            for (var i = 0; i < count; i++) saved += BitConverter.ToInt64(raw, 24 + i * 24 + 16);
            Check(saved >= 256 * 1024, $"Preserved checkpoint should retain already-downloaded bytes (saved={saved})");
            Console.WriteLine($"[Sim 7a: Chunked 403 Refresh Exhaustion] status={caught!.StatusCode}, refreshes={refreshCalls}, preservedBytes={saved}");
        }

        // 7b: refreshAsync callback throws QuarkOpenException -> preserved error + resumable .part/.chunks
        var cbServed206 = 0;
        var cbSeg0Served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cbPath = Path.Combine(scratch, "sim-refresh-callback-err.bin");
        using (var server = new SimServer(async (ctx, state, ct) =>
        {
            var (start, _, isRange) = ParseRange(ctx, fileSize);
            if (isRange && start == 0 && Interlocked.CompareExchange(ref cbServed206, 1, 0) == 0)
            {
                await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 0, ct);
                cbSeg0Served.TrySetResult();
                return;
            }
            await cbSeg0Served.Task.WaitAsync(ct);
            await Task.Delay(30, ct);
            ctx.Response.StatusCode = 403;
        }))
        {
            ResetHostThrottle(new Uri(server.Url).Authority);
            var owned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "cb403?sig=" + Signature, "pack.zip", headers), session, expectedSize: fileSize, ownedFid: "fid-cb");
            var opts = BuildOptions(("MaxConcurrency", 8));
            var task = CreateWithOptions("分片刷新回调异常回归", cbPath, owned, _ =>
                Task.FromException<QuarkOwnedDownload>(new QuarkOpenException("模拟刷新回调失败")), opts);
            task.Start(cbPath);
            QuarkOpenException? caught = null;
            try { await Wait(task); throw new Exception("Expected QuarkOpenException from refresh callback"); }
            catch (QuarkOpenException ex) { caught = ex; }

            Check(caught is not null && caught.Message.Contains("模拟刷新回调失败"), $"Expected original QuarkOpenException message, got: {caught?.Message}");
            Check(!File.Exists(cbPath) && File.Exists(PartPath(cbPath)) && File.Exists(ChunksPath(cbPath)), "Callback failure must preserve .part and .chunks");
        }

        // Verify the preserved .part/.chunks from 7b can cleanly resume and finish byte-for-byte
        using (var okServer = new SimServer(async (ctx, state, ct) =>
        {
            await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 0, ct);
        }))
        {
            ResetHostThrottle(new Uri(okServer.Url).Authority);
            var resumeOwned = new QuarkOwnedDownload(new QuarkDownload(okServer.Url + "ok", "pack.zip", headers), session, expectedSize: fileSize);
            var resumeTask = CreateWithOptions("分片刷新异常后续传验证", cbPath, resumeOwned, null, BuildOptions(("MaxConcurrency", 8)));
            resumeTask.Start(cbPath);
            await Wait(resumeTask);
            VerifyFileDeterministic(cbPath, fileSize, "sim-7b-resumed");
            Check(okServer.BytesSent < fileSize, $"Resume after refresh failure must reuse preserved bytes (sent={okServer.BytesSent}, total={fileSize})");
            Console.WriteLine($"[Sim 7b: Chunked Refresh Callback Error + Resume] resumedSent={okServer.BytesSent}B < {fileSize}B");
        }
    }

    // Sim 8 (Regression): Cancelling Task A during shared-host 429 cooldown must never deadlock queued Task B
    private static async Task RunCrossTaskCooldownCancelNoDeadlockSimAsync(string scratch, QuarkOpenSession session, Dictionary<string, string> headers)
    {
        const int fileSize = 4 * 1024 * 1024;
        var wave1Count = 0;
        var wave2Active = 0;
        var wave2HoldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wave2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wave2Done = 0;

        using var server = new SimServer(async (ctx, state, ct) =>
        {
            var path = ctx.Request.Url!.AbsolutePath;
            if (path == "/prime-limit")
            {
                // Prime host _effectiveLimit = 8 (halving 16 -> 8) with a brief 429 so Task A's 16 workers split into 8 in-flight + 8 queued ahead of Task B
                if (Interlocked.Increment(ref wave1Count) <= 16)
                {
                    ctx.Response.StatusCode = 429;
                    ctx.Response.AddHeader("Retry-After", "0");
                    return;
                }
                await ServeRangePacedAsync(ctx, state, 256 * 1024, bytesPerSecond: 0, ct);
                return;
            }

            if (path == "/task-a" && Volatile.Read(ref wave2Done) == 0)
            {
                // Hold Task A's 8 in-flight workers until Task B has queued behind Task A's remaining 8 waiters in _waiters, then hit 429 + Retry-After: 1
                if (Interlocked.Increment(ref wave2Active) >= 8)
                    wave2HoldEntered.TrySetResult();
                await wave2Release.Task.WaitAsync(ct);
                ctx.Response.StatusCode = 429;
                ctx.Response.AddHeader("Retry-After", "1");
                return;
            }

            await ServeRangePacedAsync(ctx, state, fileSize, bytesPerSecond: 0, ct);
        });

        var authority = new Uri(server.Url).Authority;
        ResetHostThrottle(authority);

        // Step 0: prime host effectiveLimit to 8 (from 16)
        var primePath = Path.Combine(scratch, "sim-cross-prime.bin");
        var primeOwned = new QuarkOwnedDownload(new QuarkDownload(server.Url + "prime-limit", "prime.zip", headers), session, expectedSize: 256 * 1024);
        var primeOpts = BuildOptions(("ChunkedThreshold", 128L * 1024), ("MinInitialSegmentSize", 16L * 1024), ("MaxConcurrency", 16), ("MinThrottleConcurrency", 8), ("BackoffScale", 0.05));
        var primeTask = CreateWithOptions("预热主机窗口", primePath, primeOwned, null, primeOpts);
        primeTask.Start(primePath);
        await Wait(primeTask);
        Check(GetHostEffectiveLimit(server.Url + "task-a", 16) == 8, $"Expected primed host limit == 8 (got {GetHostEffectiveLimit(server.Url + "task-a", 16)})");

        // Step 1: Start Task A (16 workers -> 8 in-flight held at server, 8 waiting in _waiters)
        var pathA = Path.Combine(scratch, "sim-cross-a.bin");
        var ownedA = new QuarkOwnedDownload(new QuarkDownload(server.Url + "task-a", "a.zip", headers), session, expectedSize: fileSize);
        var optsShared = BuildOptions(("MaxConcurrency", 16), ("MinThrottleConcurrency", 8), ("BackoffScale", 0.1));
        using var ctsA = new CancellationTokenSource();
        var taskA = CreateWithOptions("跨任务冷却-任务A", pathA, ownedA, null, optsShared);
        taskA.Start(pathA);
        var waitA = Wait(taskA, ctsA.Token);
        await wave2HoldEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Step 2: Start Task B on the same host (all 16 workers queue behind Task A's 8 waiters in _waiters)
        var pathB = Path.Combine(scratch, "sim-cross-b.bin");
        var ownedB = new QuarkOwnedDownload(new QuarkDownload(server.Url + "task-b", "b.zip", headers), session, expectedSize: fileSize);
        var taskB = CreateWithOptions("跨任务冷却-任务B", pathB, ownedB, null, optsShared);
        var swB = Stopwatch.StartNew();
        taskB.Start(pathB);
        var waitB = Wait(taskB);
        await Task.Delay(120);

        // Step 3: Release Task A's 8 held requests as 429 (Retry-After: 1) -> Task A's 8 waiters wake into cooldown Task.Delay while Task B stays in _waiters with _inFlight == 0
        wave2Release.TrySetResult();
        await Task.Delay(150);
        Volatile.Write(ref wave2Done, 1);

        // Step 4: Cancel Task A mid-cooldown -> Task B MUST NOT deadlock!
        ctsA.Cancel();
        try { await waitA; throw new Exception("Task A must cancel"); }
        catch (OperationCanceledException) { }

        await waitB.WaitAsync(TimeSpan.FromSeconds(15));
        swB.Stop();
        VerifyFileDeterministic(pathB, fileSize, "sim-cross-b");
        Console.WriteLine($"[Sim 8: Cross-Task Cooldown Cancel No-Deadlock] TaskA cancelled mid-cooldown, TaskB finished in {swB.ElapsedMilliseconds}ms");
    }

    private static byte ExpectedByte(long offset)
    {
        unchecked
        {
            var x = (ulong)offset + 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return (byte)(x ^ (x >> 31));
        }
    }

    private static void FillDeterministic(Span<byte> dest, long startOffset)
    {
        for (var i = 0; i < dest.Length; i++)
            dest[i] = ExpectedByte(startOffset + i);
    }

    private static void VerifyFileDeterministic(string path, long expectedSize, string label)
    {
        Check(File.Exists(path), $"{label}: file missing at {path}");
        var info = new FileInfo(path);
        Check(info.Length == expectedSize, $"{label}: size mismatch actual={info.Length} expected={expectedSize}");

        using var actualHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var expectedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[64 * 1024];
        var exp = new byte[64 * 1024];
        long offset = 0;
        while (offset < expectedSize)
        {
            var read = fs.Read(buf, 0, (int)Math.Min(buf.Length, expectedSize - offset));
            if (read <= 0) throw new Exception($"{label}: unexpected EOF at offset {offset}");
            FillDeterministic(exp.AsSpan(0, read), offset);
            actualHash.AppendData(buf, 0, read);
            expectedHash.AppendData(exp, 0, read);
            for (var i = 0; i < read; i++)
            {
                if (buf[i] != exp[i])
                    throw new Exception($"{label}: byte mismatch at offset {offset + i} (actual=0x{buf[i]:X2}, expected=0x{exp[i]:X2})");
            }
            offset += read;
        }
        var hActual = Convert.ToHexString(actualHash.GetHashAndReset());
        var hExpected = Convert.ToHexString(expectedHash.GetHashAndReset());
        Check(hActual == hExpected, $"{label}: SHA-256 mismatch actual={hActual} expected={hExpected}");
    }

    private static (long Start, long End, bool IsRange) ParseRange(HttpListenerContext ctx, long totalSize)
    {
        var rangeHeader = ctx.Request.Headers["Range"];
        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader["bytes=".Length..].Split('-');
            if (spec.Length == 2 && long.TryParse(spec[0], out var parsedStart) && parsedStart >= 0 && parsedStart < totalSize)
            {
                var parsedEnd = totalSize - 1;
                if (spec[1].Length > 0 && long.TryParse(spec[1], out var explicitEnd))
                    parsedEnd = Math.Min(totalSize - 1, explicitEnd);
                if (parsedEnd >= parsedStart)
                    return (parsedStart, parsedEnd, true);
            }
        }
        return (0, totalSize - 1, false);
    }

    private static async Task ServeRangePacedAsync(HttpListenerContext ctx, SimServer state, long totalSize, int bytesPerSecond, CancellationToken ct, Action? beforeLastChunk = null)
    {
        var (start, end, isRange) = ParseRange(ctx, totalSize);
        if (isRange)
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{totalSize}");
        }
        var remaining = end - start + 1;
        ctx.Response.ContentLength64 = remaining;

        var chunkBytes = bytesPerSecond > 0 ? 4096 : 64 * 1024;
        var buf = new byte[chunkBytes];
        var connStart = Stopwatch.GetTimestamp();
        long sentOnConn = 0;
        long offset = start;

        while (remaining > 0)
        {
            var n = (int)Math.Min(buf.Length, remaining);
            if (n == remaining) beforeLastChunk?.Invoke();
            FillDeterministic(buf.AsSpan(0, n), offset);
            await ctx.Response.OutputStream.WriteAsync(buf.AsMemory(0, n), ct);
            state.AddBytesSent(n);
            offset += n;
            remaining -= n;
            sentOnConn += n;

            if (bytesPerSecond > 0 && remaining > 0)
            {
                await ctx.Response.OutputStream.FlushAsync(ct);
                var targetSec = sentOnConn / (double)bytesPerSecond;
                var actualSec = (double)(Stopwatch.GetTimestamp() - connStart) / Stopwatch.Frequency;
                var sleepMs = (int)((targetSec - actualSec) * 1000);
                if (sleepMs >= 10) await Task.Delay(sleepMs, ct);
            }
        }
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < candidate)
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
                break;
        }
    }

    private static async Task Until(Func<bool> condition, string error)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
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

    private sealed class SimServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<HttpListenerContext, SimServer, CancellationToken, Task> _handler;
        private readonly Task _worker;
        private int _active;
        private int _peak;
        private long _bytesSent;
        private int _badHttpVersion;
        private int _badEncoding;

        internal string Url { get; }
        internal int PeakConcurrent => Volatile.Read(ref _peak);
        internal long BytesSent => Volatile.Read(ref _bytesSent);
        internal bool AllHttp11 => Volatile.Read(ref _badHttpVersion) == 0;
        internal bool AllIdentityEncoding => Volatile.Read(ref _badEncoding) == 0;

        internal void AddBytesSent(int n) => Interlocked.Add(ref _bytesSent, n);
        internal void ResetStats()
        {
            Interlocked.Exchange(ref _peak, 0);
            Interlocked.Exchange(ref _bytesSent, 0);
            Interlocked.Exchange(ref _badHttpVersion, 0);
            Interlocked.Exchange(ref _badEncoding, 0);
        }

        internal SimServer(Func<HttpListenerContext, SimServer, CancellationToken, Task> handler)
        {
            _handler = handler;
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            Url = "http://127.0.0.1:" + port + "/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _worker = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); } catch { break; }
                    _ = HandleAsync(context);
                }
            });
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.ProtocolVersion != HttpVersion.Version11)
                Interlocked.Increment(ref _badHttpVersion);
            var ae = ctx.Request.Headers["Accept-Encoding"] ?? "";
            if (!ae.Equals("identity", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _badEncoding);

            var cur = Interlocked.Increment(ref _active);
            UpdateMax(ref _peak, cur);
            try
            {
                await _handler(ctx, this, _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                Interlocked.Decrement(ref _active);
                try { ctx.Response.Close(); } catch { try { ctx.Response.Abort(); } catch { } }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { }
            _stop.Dispose();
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
        private readonly ConcurrentDictionary<string, int> _activeByPath = new();
        private readonly ConcurrentDictionary<string, int> _peakByPath = new();
        private int _badHttpVersion;
        private int _badEncoding;

        internal string Url { get; }
        internal int Count(string path) => _counts.GetValueOrDefault(path);
        internal int PeakConcurrent(string path) => _peakByPath.GetValueOrDefault(path);
        internal bool AllHttp11 => Volatile.Read(ref _badHttpVersion) == 0;
        internal bool AllIdentityEncoding => Volatile.Read(ref _badEncoding) == 0;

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
            if (path != "/public")
            {
                if (context.Request.ProtocolVersion != HttpVersion.Version11)
                    Interlocked.Increment(ref _badHttpVersion);
                var ae = context.Request.Headers["Accept-Encoding"] ?? "";
                if (!ae.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref _badEncoding);
            }

            var cur = _activeByPath.AddOrUpdate(path, 1, (_, v) => v + 1);
            _peakByPath.AddOrUpdate(path, cur, (_, prev) => Math.Max(prev, cur));
            try
            {
                if (path == "/redirect") { context.Response.Redirect(Url + "leak"); return; }
                if (path == "/denied") { context.Response.StatusCode = 412; return; }
                if (path == "/expired") { context.Response.StatusCode = 403; return; }
                if ((path is "/protected" or "/protected-small" or "/slow" or "/chunked" or "/corrupt-test") && Cookies[path] != "x_pan_access_token=" + Secret) { context.Response.StatusCode = 401; return; }
                if (path == "/resumed" && Cookies[path] != "x_pan_access_token=" + RefreshedSecret) { context.Response.StatusCode = 401; return; }

                var totalSize = path switch
                {
                    "/chunked" => 20 * 1024 * 1024,
                    "/protected" or "/slow" or "/resumed" => 8 * 1024 * 1024,
                    "/corrupt-test" => 2 * 1024 * 1024,
                    "/protected-small" => 512 * 1024,
                    _ => 1024
                };

                var (startOffset, endOffset, isRange) = ParseRange(context, totalSize);
                if (isRange && (startOffset > 0 || endOffset < totalSize - 1))
                {
                    context.Response.StatusCode = 206;
                    context.Response.AddHeader("Content-Range", $"bytes {startOffset}-{endOffset}/{totalSize}");
                }

                var remaining = endOffset - startOffset + 1;
                context.Response.ContentLength64 = remaining;
                var buffer = new byte[32 * 1024];
                long offset = startOffset;
                while (remaining > 0)
                {
                    var n = (int)Math.Min(remaining, buffer.Length);
                    FillDeterministic(buffer.AsSpan(0, n), offset);
                    await context.Response.OutputStream.WriteAsync(buffer.AsMemory(0, n), _stop.Token);
                    offset += n;
                    remaining -= n;
                    if (path is "/protected" or "/slow" or "/chunked")
                    {
                        await context.Response.OutputStream.FlushAsync();
                        var delayMs = path == "/slow" ? 45 : path == "/chunked" ? 45 : 40;
                        await Task.Delay(delayMs, _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                _activeByPath.AddOrUpdate(path, 0, (_, v) => Math.Max(0, v - 1));
                try { context.Response.Close(); } catch { }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { }
            _stop.Dispose();
        }
    }
}
