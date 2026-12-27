using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using PCL;
using PCL.Core.Minecraft.Launcher;
using PCL.Network.Loaders;

namespace NetdiskDownloadSmoke;

internal static class DownloadAndMemoryScenarios
{
    internal static async Task RunPan123DownloadScenariosAsync(string scratch, NetdiskResolvedDownload protocolResolved, long fileSize, MemoryProfiler profiler)
    {
        // 1. 验证确定性缓存分槽
        var dirQuark = NetdiskBridge.DeterministicCacheDir(scratch, "quark", "s1", "pack.zip", fileSize);
        var dirPan123 = NetdiskBridge.DeterministicCacheDir(scratch, "pan123", "s1", "pack.zip", fileSize);
        var dirBaidu = NetdiskBridge.DeterministicCacheDir(scratch, "baidu", "s1", "pack.zip", fileSize);
        SmokeHelpers.Check(dirQuark.Contains($"{Path.DirectorySeparatorChar}quark{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase), "Quark cache bucket mismatch");
        SmokeHelpers.Check(dirPan123.Contains($"{Path.DirectorySeparatorChar}pan123{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase), "Pan123 cache bucket mismatch");
        SmokeHelpers.Check(dirBaidu.Contains($"{Path.DirectorySeparatorChar}baidu{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase), "Baidu cache bucket mismatch");

        // 2. 123 多线程分段下载 + 中途取消断点续传 + Etag MD5 校验通过
        var archive = Path.Combine(scratch, "pan123-e2e.zip");
        var opts = NetdiskBridge.BuildOptions(NetdiskProviderKind.Pan123,
            ("MaxConcurrency", 16),
            ("CheckpointInterval", TimeSpan.FromMilliseconds(150)));

        // Phase 1: 限速下载约 1.5 MiB 后取消
        using (var server1 = new LocalHttpServer((ctx, s, ct) => SmokeHelpers.ServeRangePacedAsync(ctx, s, fileSize, 128 * 1024, ct)))
        {
            NetdiskBridge.ResetHostThrottle(new Uri(server1.Url).Authority);
            var resolved1 = new NetdiskResolvedDownload(
                NetdiskProviderKind.Pan123,
                server1.Url + "pan123-file.bin",
                protocolResolved.FileName,
                fileSize,
                protocolResolved.Headers,
                expectedMd5: protocolResolved.ExpectedMd5,
                savedToDrive: protocolResolved.SavedToDrive,
                cleanupToken: protocolResolved.CleanupToken,
                profile: "pan123");

            await RunPan123CancelPhaseAsync(archive, resolved1, opts, profiler);
        }

        SmokeHelpers.Check(!File.Exists(archive), "Pan123 cancelled download must not create final archive");
        SmokeHelpers.Check(File.Exists(NetdiskBridge.PartPath(archive)) && File.Exists(NetdiskBridge.ChunksPath(archive)),
            "Pan123 cancelled download must preserve .part and .chunks");

        // Phase 2: 断点续传 + MD5 校验通过
        long phase2Sent;
        using (var server2 = new LocalHttpServer((ctx, s, ct) => SmokeHelpers.ServeRangePacedAsync(ctx, s, fileSize, 0, ct)))
        {
            NetdiskBridge.ResetHostThrottle(new Uri(server2.Url).Authority);
            var resolved2 = new NetdiskResolvedDownload(
                NetdiskProviderKind.Pan123,
                server2.Url + "pan123-file.bin",
                protocolResolved.FileName,
                fileSize,
                protocolResolved.Headers,
                expectedMd5: protocolResolved.ExpectedMd5,
                savedToDrive: protocolResolved.SavedToDrive,
                cleanupToken: protocolResolved.CleanupToken,
                profile: "pan123");

            await RunSingleDownloadTrackedAsync("123断点续传", archive, resolved2, null, opts, profiler, 0, "pan123-resume");
            phase2Sent = server2.BytesSent;
            SmokeHelpers.Check(server2.AllHttp11 && server2.AllIdentityEncoding, "Pan123 download must use HTTP/1.1 + identity");
        }

        SmokeHelpers.Check(phase2Sent < fileSize, $"Pan123 resume must skip already downloaded bytes (sent={phase2Sent}, total={fileSize})");
        SmokeHelpers.Check(!File.Exists(NetdiskBridge.PartPath(archive)) && !File.Exists(NetdiskBridge.ChunksPath(archive)),
            "Pan123 completed download must clean .part/.chunks");
        SmokeHelpers.VerifyFileDeterministic(archive, fileSize, "pan123-e2e-resume");

        // 3. 故意篡改 1 字节验证 Etag MD5 校验失败拦截并删临时文件
        var corruptArchive = Path.Combine(scratch, "pan123-corrupt.zip");
        using (var corruptServer = new LocalHttpServer((ctx, s, ct) =>
            SmokeHelpers.ServeRangePacedAsync(ctx, s, fileSize, 0, ct, corruptOffset: fileSize / 2 + 17)))
        {
            NetdiskBridge.ResetHostThrottle(new Uri(corruptServer.Url).Authority);
            var corruptResolved = new NetdiskResolvedDownload(
                NetdiskProviderKind.Pan123,
                corruptServer.Url + "pan123-corrupt.bin",
                "corrupt.zip",
                fileSize,
                protocolResolved.Headers,
                expectedMd5: protocolResolved.ExpectedMd5,
                profile: "pan123");

            await RunPan123CorruptMd5CheckAsync(corruptArchive, corruptResolved, opts, profiler);
        }

        SmokeHelpers.Check(!File.Exists(corruptArchive) && !File.Exists(NetdiskBridge.PartPath(corruptArchive)) && !File.Exists(NetdiskBridge.ChunksPath(corruptArchive)),
            "Pan123 MD5 mismatch must delete archive, .part and .chunks");
        Console.WriteLine($"[Pan123 Download] resumedSent={phase2Sent}B/{fileSize}B, MD5 pass & 1-byte tamper rejection verified");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunPan123CancelPhaseAsync(string archive, NetdiskResolvedDownload resolved, object opts, MemoryProfiler profiler)
    {
        var task = NetdiskBridge.CreateWithOptions("123中断阶段", archive, resolved, null, opts);
        var loader = task.GetLoaderList().OfType<LoaderDownload>().Single();
        var tracked = loader.files.Single();
        profiler.TrackWeakRef("pan123-cancel-task", task, 0);
        profiler.TrackWeakRef("pan123-cancel-loader", loader, 0);
        profiler.TrackWeakRef("pan123-cancel-resolved", resolved, 0);

        using var cts = new CancellationTokenSource();
        task.Start(archive);
        var wait = NetdiskBridge.WaitAsync(task, cts.Token);
        await SmokeHelpers.Until(() => tracked.DownloadedBytes >= 1024 * 1024, "Pan123 Phase 1 did not reach 1 MiB");
        cts.Cancel();
        try
        {
            await wait;
            SmokeHelpers.Check(false, "Pan123 Phase 1 must cancel");
        }
        catch (OperationCanceledException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunPan123CorruptMd5CheckAsync(string archive, NetdiskResolvedDownload resolved, object opts, MemoryProfiler profiler)
    {
        var task = NetdiskBridge.CreateWithOptions("123篡改拦截", archive, resolved, null, opts);
        profiler.TrackWeakRef("pan123-corrupt-task", task, 0);
        profiler.TrackWeakRef("pan123-corrupt-resolved", resolved, 0);
        task.Start(archive);
        try
        {
            await NetdiskBridge.WaitAsync(task);
            SmokeHelpers.Check(false, "Expected InvalidDataException on 1-byte MD5 tamper");
        }
        catch (InvalidDataException ex)
        {
            SmokeHelpers.Check(ex.Message.Contains("MD5", StringComparison.OrdinalIgnoreCase), $"Unexpected tamper error: {ex.Message}");
        }
    }

    internal static async Task RunBaiduSlowRecoveryScenarioAsync(string scratch, ProtocolScenarios.BaiduE2EContext baiduCtx, long fileSize, MemoryProfiler profiler)
    {
        // 用缩短的测试窗口验证：预热高吞吐 -> 降速触发第 1 次重连 -> 依旧慢速触发第 2 次复用临时副本刷新直链 -> 新链接恢复高速
        var v1Requests = 0;
        var v1Cancelled = 0;
        var v2Requests = 0;
        var refreshCalls = 0;
        var firstPhaseFastDone = 0;
        var transfersBefore = baiduCtx.Backend.TransferCalls;

        using var server = new LocalHttpServer(async (ctx, s, ct) =>
        {
            var path = ctx.Request.Url!.AbsolutePath;
            if (path == "/baidu-v1")
            {
                var reqIdx = Interlocked.Increment(ref v1Requests);
                // 首批 2 个并发请求快速下发 256 KiB 建立高 peak 吞吐，随后所有 v1 连接强制降速到 12 KiB/s
                var pace = reqIdx <= 2 && Interlocked.Increment(ref firstPhaseFastDone) <= 2 ? 0 : 12 * 1024;
                try
                {
                    await SmokeHelpers.ServeRangePacedAsync(ctx, s, fileSize, pace, ct);
                }
                catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException)
                {
                    Interlocked.Increment(ref v1Cancelled);
                }
                return;
            }

            if (path == "/baidu-v2")
            {
                Interlocked.Increment(ref v2Requests);
                await SmokeHelpers.ServeRangePacedAsync(ctx, s, fileSize, 0, ct);
                return;
            }

            ctx.Response.StatusCode = 404;
        });

        NetdiskBridge.ResetHostThrottle(new Uri(server.Url).Authority);
        var archive = Path.Combine(scratch, "baidu-slow-recovery.zip");

        var initialLocalResolved = new NetdiskResolvedDownload(
            NetdiskProviderKind.Baidu,
            server.Url + "baidu-v1",
            baiduCtx.Resolved.FileName,
            fileSize,
            baiduCtx.Resolved.Headers,
            savedToDrive: baiduCtx.Resolved.SavedToDrive,
            reusedExisting: baiduCtx.Resolved.ReusedExisting,
            cleanupToken: baiduCtx.Resolved.CleanupToken,
            refreshToken: baiduCtx.Resolved.RefreshToken,
            profile: baiduCtx.Resolved.Profile);

        var opts = NetdiskBridge.BuildOptions(NetdiskProviderKind.Baidu,
            ("MaxConcurrency", 4),
            ("MinInitialSegmentSize", 256L * 1024),
            ("EnableSlowRecovery", true),
            ("SlowWindow", TimeSpan.FromMilliseconds(350)),
            ("SlowCooldown", TimeSpan.FromMilliseconds(200)),
            ("SlowMinRemainingBytes", 1L * 1024 * 1024),
            ("SlowMinBytesPerSecond", 256L * 1024),
            ("SlowMaxBytesPerSecond", 512L * 1024),
            ("SlowWarmupWindows", 1),
            ("SlowConsecutiveWindows", 2),
            ("SlowMaxAttempts", 2),
            ("CheckpointInterval", TimeSpan.FromMilliseconds(150)));

        var sw = Stopwatch.StartNew();
        await RunSingleDownloadTrackedAsync(
            "百度慢速恢复模拟",
            archive,
            initialLocalResolved,
            async ct =>
            {
                Interlocked.Increment(ref refreshCalls);
                baiduCtx.Backend.PreviewDownloadUrl = "https://d.pcs.baidu.com/file/preview-after-slow.zip?sig=p3";
                var refreshedRemote = await baiduCtx.Client.RefreshDownloadAsync(baiduCtx.Session, baiduCtx.Resolved, ct);
                SmokeHelpers.Check(refreshedRemote.ReusedExisting && refreshedRemote.Url.Contains("preview-after-slow", StringComparison.Ordinal),
                    "Baidu slow recovery refresh did not reuse existing temp copy");
                return new NetdiskResolvedDownload(
                    NetdiskProviderKind.Baidu,
                    server.Url + "baidu-v2",
                    refreshedRemote.FileName,
                    fileSize,
                    refreshedRemote.Headers,
                    savedToDrive: refreshedRemote.SavedToDrive,
                    reusedExisting: refreshedRemote.ReusedExisting,
                    cleanupToken: refreshedRemote.CleanupToken,
                    refreshToken: refreshedRemote.RefreshToken,
                    profile: refreshedRemote.Profile);
            },
            opts,
            profiler,
            0,
            "baidu-slow-recovery");
        sw.Stop();

        SmokeHelpers.VerifyFileDeterministic(archive, fileSize, "baidu-slow-recovery");
        SmokeHelpers.Check(Volatile.Read(ref refreshCalls) == 1, $"Expected exactly 1 slow-recovery link refresh (2nd attempt), got {refreshCalls}");
        SmokeHelpers.Check(Volatile.Read(ref v1Requests) >= 5, $"Expected v1 reconnects before refresh (v1Requests={v1Requests})");
        SmokeHelpers.Check(Volatile.Read(ref v2Requests) >= 1, $"Expected v2 requests after link refresh (v2Requests={v2Requests})");
        SmokeHelpers.Check(baiduCtx.Backend.TransferCalls == transfersBefore, "Slow recovery refresh must not re-transfer file");
        SmokeHelpers.Check(!File.Exists(NetdiskBridge.PartPath(archive)) && !File.Exists(NetdiskBridge.ChunksPath(archive)),
            "Baidu completed download must clean .part/.chunks");

        // 下载后清理唯一临时目录
        var cleanupOk = await baiduCtx.Client.DeleteTemporaryFolderAsync(baiduCtx.Session, baiduCtx.Resolved.CleanupToken, CancellationToken.None);
        SmokeHelpers.Check(cleanupOk, "Baidu temp dir cleanup after download failed");
        Console.WriteLine($"[Baidu SlowRecovery] elapsed={sw.ElapsedMilliseconds}ms, v1Reqs={v1Requests}, v1Cancelled={v1Cancelled}, refreshes={refreshCalls}, v2Reqs={v2Requests}");
    }

    internal static (int BurstInput, int AfterBurst) RunHostThrottleBoundsCheck()
    {
        NetdiskBridge.ResetHostThrottle();
        const int burstCount = 340;
        for (var i = 0; i < burstCount; i++)
            NetdiskBridge.TouchHostThrottleForTest($"http://ephemeral-{i}.cdn.local:{10000 + i}/pack.zip");

        var retained = NetdiskBridge.HostThrottleCount;
        SmokeHelpers.Check(retained > 0 && retained <= 256, $"HostThrottles exceeded cap 256: retained={retained}");
        NetdiskBridge.ResetHostThrottle();
        SmokeHelpers.Check(NetdiskBridge.HostThrottleCount == 0, "HostThrottles reset failed");
        Console.WriteLine($"[HostThrottles Cap] inserted={burstCount}, retained={retained} (cap=256)");
        return (burstCount, retained);
    }

    internal static async Task<MemoryAuditReport> RunMemoryStressAndLeakAuditAsync(string scratch, string reportPath, MemoryProfiler profiler, int hostBurstInput, int hostAfterBurst)
    {
        const int totalRounds = 12;
        var stressDir = Path.Combine(scratch, "memory-stress");
        Directory.CreateDirectory(stressDir);

        // 预热线程池到并发稳态（56 条），避免压测中途 ThreadPool 爬山新开 OS 线程干扰真实句柄净增长观测
        ThreadPool.GetMinThreads(out var curMinW, out var curMinIo);
        ThreadPool.SetMinThreads(Math.Max(curMinW, 64), Math.Max(curMinIo, 64));
        using (var ready = new CountdownEvent(56))
        using (var release = new ManualResetEventSlim(false))
        {
            var warmTasks = new Task[56];
            for (var i = 0; i < 56; i++)
            {
                warmTasks[i] = Task.Run(() =>
                {
                    ready.Signal();
                    release.Wait(TimeSpan.FromSeconds(5));
                });
            }
            ready.Wait(TimeSpan.FromSeconds(5));
            release.Set();
            await Task.WhenAll(warmTasks);
        }

        // 压测期间复用固定本地模拟 CDN 服务端（避免每轮新建动态端口导致 SocketsHttpHandler 连接池滞留 12 组 idle sockets 干扰句柄观测）
        long currentSize = 8L * 1024 * 1024;
        var hit429 = 0;
        var suppress429 = 0;
        using (var server = new LocalHttpServer(async (ctx, s, ct) =>
        {
            var path = ctx.Request.Url!.AbsolutePath;
            var sizeSnapshot = Volatile.Read(ref currentSize);
            if (Volatile.Read(ref suppress429) == 0 && path.StartsWith("/quark-429-", StringComparison.Ordinal) && Interlocked.Increment(ref hit429) <= 2)
            {
                ctx.Response.StatusCode = 429;
                ctx.Response.AddHeader("Retry-After", "0");
                return;
            }
            if (path.StartsWith("/cancel-slow-", StringComparison.Ordinal))
            {
                await SmokeHelpers.ServeRangePacedAsync(ctx, s, sizeSnapshot, 64 * 1024, ct);
                return;
            }
            if (path.StartsWith("/baidu-slow-", StringComparison.Ordinal))
            {
                await SmokeHelpers.ServeRangePacedAsync(ctx, s, 4 * 1024 * 1024, 12 * 1024, ct);
                return;
            }
            if (path.StartsWith("/baidu-fast-", StringComparison.Ordinal))
            {
                await SmokeHelpers.ServeRangePacedAsync(ctx, s, 4 * 1024 * 1024, 0, ct);
                return;
            }
            await SmokeHelpers.ServeRangePacedAsync(ctx, s, sizeSnapshot, 0, ct);
        }))
        {
            await RunStressLoopAsync(
                stressDir,
                server.Url,
                totalRounds,
                s => Volatile.Write(ref currentSize, s),
                () => Volatile.Write(ref hit429, 0),
                v => Volatile.Write(ref suppress429, v ? 1 : 0),
                profiler);
        }

        // 独立方法返回并排空服务端连接后等待短暂 IOCP/FIN 收尾，再做最终 GC 与 WeakReference 审计
        await Task.Delay(100);
        try { Directory.Delete(stressDir, true); } catch { }
        NetdiskBridge.ResetHostThrottle();

        _ = profiler.Capture("final", totalRounds);
        var report = profiler.BuildAndSaveReport(reportPath, totalRounds, hostBurstInput, hostAfterBurst);
        Console.WriteLine($"[Mem Summary] deltaManaged={report.ManagedNetDeltaBytes / 1048576.0:+0.00;-0.00;0.00}MiB, deltaHeap={report.HeapNetDeltaBytes / 1048576.0:+0.00;-0.00;0.00}MiB, deltaHandles={report.HandleNetDelta:+0;-0;0}, slope={report.ManagedSlopeBytesPerRound / 1024.0:F1}KiB/round, weakTracked={report.WeakReferencesTracked}, weakAlive={report.SurvivingWeakReferences.Count}, passed={report.Passed}");

        if (!report.Passed)
        {
            foreach (var v in report.Violations)
                Console.Error.WriteLine("MEMORY VIOLATION: " + v);
            foreach (var s in report.SurvivingWeakReferences)
                Console.Error.WriteLine($"LEAKED REF: {s.Label} | {s.TypeName} | createdRound={s.CreatedRound} | survived={s.SurvivedRounds} | gen={s.GcGeneration} | hint={s.SuspectedRetentionHint}");
        }
        return report;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunStressLoopAsync(
        string stressDir,
        string serverUrl,
        int totalRounds,
        Action<long> setCurrentSize,
        Action reset429,
        Action<bool> setSuppress429,
        MemoryProfiler profiler)
    {
        // Warmup：先跑 1 轮全路径，再跑 2 轮无 429 折半的满并发 64 连接高水位，确保连接池与 Winsock 句柄达稳态后再记基线
        setSuppress429(false);
        await ExecuteMixedStressRoundAsync(stressDir, serverUrl, round: -2, setCurrentSize, reset429, profiler, trackWeakRefs: false, forceFullMix: true, sizeOverride: 16L * 1024 * 1024);
        setSuppress429(true);
        await ExecuteMixedStressRoundAsync(stressDir, serverUrl, round: -1, setCurrentSize, reset429, profiler, trackWeakRefs: false, forceFullMix: false, sizeOverride: 16L * 1024 * 1024);
        await ExecuteMixedStressRoundAsync(stressDir, serverUrl, round: 0, setCurrentSize, reset429, profiler, trackWeakRefs: false, forceFullMix: false, sizeOverride: 16L * 1024 * 1024);
        setSuppress429(false);
        await Task.Delay(50);
        var baseline = profiler.Capture("baseline", 0, setBaseline: true);
        Console.WriteLine($"[Mem Baseline] managed={baseline.ManagedBytes / 1048576.0:F2}MiB, heap={baseline.HeapSizeBytes / 1048576.0:F2}MiB, private={baseline.PrivateMemoryBytes / 1048576.0:F2}MiB, handles={baseline.HandleCount}, threads={baseline.ThreadCount}");

        for (var round = 1; round <= totalRounds; round++)
        {
            await ExecuteMixedStressRoundAsync(stressDir, serverUrl, round, setCurrentSize, reset429, profiler, trackWeakRefs: true);
            var sample = profiler.Capture($"round-{round}", round);
            Console.WriteLine($"[Mem Round {round:D2}/{totalRounds}] managed={sample.ManagedBytes / 1048576.0:F2}MiB, heap={sample.HeapSizeBytes / 1048576.0:F2}MiB, private={sample.PrivateMemoryBytes / 1048576.0:F2}MiB, handles={sample.HandleCount}, threads={sample.ThreadCount}, throttles={sample.HostThrottlesCount}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExecuteMixedStressRoundAsync(
        string stressDir,
        string serverUrl,
        int round,
        Action<long> setCurrentSize,
        Action reset429,
        MemoryProfiler profiler,
        bool trackWeakRefs,
        bool forceFullMix = false,
        long? sizeOverride = null)
    {
        var roundDir = Path.Combine(stressDir, $"r{round:D2}");
        Directory.CreateDirectory(roundDir);
        try
        {
            // 8~16 MiB 混合负载（按轮次轮换 8 / 10 / 12 / 16 MiB）
            long size = sizeOverride ?? (Math.Abs(round) % 4) switch
            {
                0 => 8L * 1024 * 1024,
                1 => 10L * 1024 * 1024,
                2 => 12L * 1024 * 1024,
                _ => 16L * 1024 * 1024
            };
            setCurrentSize(size);
            reset429();
            var expectedMd5 = SmokeHelpers.ComputeDeterministicMd5Hex(size);
            NetdiskBridge.ResetHostThrottle(new Uri(serverUrl).Authority);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = "https://yun.123pan.cn/",
                ["User-Agent"] = Pan123Client.WebUserAgent
            };

            // 1. 123 8~16 MiB 并发分段下载（含 MD5 校验）
            var p123Path = Path.Combine(roundDir, "p123.bin");
            var p123Resolved = new NetdiskResolvedDownload(
                NetdiskProviderKind.Pan123, $"{serverUrl}p123-{round}", "p123.bin", size, headers, expectedMd5: expectedMd5, profile: "pan123");
            var p123Opts = NetdiskBridge.BuildOptions(NetdiskProviderKind.Pan123, ("MaxConcurrency", 16), ("BackoffScale", 0.05));

            // 2. 百度 8~16 MiB 并发分段下载
            var bdPath = Path.Combine(roundDir, "baidu.bin");
            var bdResolved = new NetdiskResolvedDownload(
                NetdiskProviderKind.Baidu, $"{serverUrl}baidu-{round}", "baidu.bin", size, headers, profile: "baidu_preview");
            var bdOpts = NetdiskBridge.BuildOptions(NetdiskProviderKind.Baidu, ("MaxConcurrency", 16), ("EnableSlowRecovery", false), ("BackoffScale", 0.05));

            // 3. 夸克 8~16 MiB 并发分段下载 + 429 限流
            var qkPath = Path.Combine(roundDir, "quark.bin");
            var qkResolved = new NetdiskResolvedDownload(
                NetdiskProviderKind.Quark, $"{serverUrl}quark-429-{round}", "quark.bin", size, headers, profile: "quark");
            var qkOpts = NetdiskBridge.BuildOptions(NetdiskProviderKind.Quark, ("MaxConcurrency", 32), ("BackoffScale", 0.05));

            await Task.WhenAll(
                RunSingleDownloadTrackedAsync("压测123", p123Path, p123Resolved, null, p123Opts, profiler, round, trackWeakRefs ? $"r{round}-p123" : null),
                RunSingleDownloadTrackedAsync("压测百度", bdPath, bdResolved, null, bdOpts, profiler, round, trackWeakRefs ? $"r{round}-baidu" : null),
                RunSingleDownloadTrackedAsync("压测夸克429", qkPath, qkResolved, null, qkOpts, profiler, round, trackWeakRefs ? $"r{round}-quark" : null));

            SmokeHelpers.Check(new FileInfo(p123Path).Length == size, $"r{round} pan123 size mismatch");
            SmokeHelpers.Check(new FileInfo(bdPath).Length == size, $"r{round} baidu size mismatch");
            SmokeHelpers.Check(new FileInfo(qkPath).Length == size, $"r{round} quark size mismatch");

            // 4. 取消中断压测
            var cancelPath = Path.Combine(roundDir, "cancel.bin");
            var cancelResolved = new NetdiskResolvedDownload(
                NetdiskProviderKind.Pan123, $"{serverUrl}cancel-slow-{round}", "cancel.bin", size, headers, profile: "pan123");
            await RunCancelledStressTaskAsync(cancelPath, cancelResolved, p123Opts, profiler, round, trackWeakRefs);

            // 5. 每 3 轮混合：百度慢速刷新直链 + 123 自动续期 + 百度 QR 状态机轮询（一次性 Client 实例验证 WeakReference 回收）
            if (forceFullMix || round % 3 == 1)
            {
                await RunOneShotClientsAndSlowRefreshStressAsync(roundDir, serverUrl, headers, profiler, round, trackWeakRefs);
            }
        }
        finally
        {
            try { Directory.Delete(roundDir, true); } catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunSingleDownloadTrackedAsync(
        string name,
        string archive,
        NetdiskResolvedDownload resolved,
        Func<CancellationToken, Task<NetdiskResolvedDownload>>? refreshAsync,
        object opts,
        MemoryProfiler profiler,
        int round,
        string? trackPrefix)
    {
        var task = NetdiskBridge.CreateWithOptions(name, archive, resolved, refreshAsync, opts);
        var loader = task.GetLoaderList().OfType<LoaderDownload>().Single();
        if (trackPrefix is not null)
        {
            profiler.TrackWeakRef($"{trackPrefix}-combo", task, round);
            profiler.TrackWeakRef($"{trackPrefix}-loader", loader, round);
            profiler.TrackWeakRef($"{trackPrefix}-resolved", resolved, round);
        }
        task.Start(archive);
        await NetdiskBridge.WaitAsync(task);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunCancelledStressTaskAsync(
        string archive,
        NetdiskResolvedDownload resolved,
        object opts,
        MemoryProfiler profiler,
        int round,
        bool trackWeakRefs)
    {
        var task = NetdiskBridge.CreateWithOptions("压测取消", archive, resolved, null, opts);
        var loader = task.GetLoaderList().OfType<LoaderDownload>().Single();
        var file = loader.files.Single();
        if (trackWeakRefs)
        {
            profiler.TrackWeakRef($"r{round}-cancel-combo", task, round);
            profiler.TrackWeakRef($"r{round}-cancel-loader", loader, round);
            profiler.TrackWeakRef($"r{round}-cancel-resolved", resolved, round);
        }
        using var cts = new CancellationTokenSource();
        task.Start(archive);
        var wait = NetdiskBridge.WaitAsync(task, cts.Token);
        await SmokeHelpers.Until(() => file.DownloadedBytes > 0, $"r{round} cancel task did not start");
        cts.Cancel();
        try { await wait; }
        catch (OperationCanceledException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunOneShotClientsAndSlowRefreshStressAsync(
        string roundDir,
        string serverUrl,
        IReadOnlyDictionary<string, string> headers,
        MemoryProfiler profiler,
        int round,
        bool trackWeakRefs)
    {
        // 123 一次性实例自动续期
        var p123Backend = new MockPan123Backend();
        using (var p123Handler = new MockRouteHttpHandler(p123Backend.HandleAsync))
        using (var p123Http = new HttpClient(p123Handler))
        {
            var p123Client = new Pan123Client(p123Http, new Pan123ClientOptions
            {
                ListDelay = TimeSpan.Zero,
                TaskDelay = TimeSpan.Zero,
                ListWait = (_, _) => Task.CompletedTask,
                TaskWait = (_, _) => Task.CompletedTask
            });
            if (trackWeakRefs) profiler.TrackWeakRef($"r{round}-pan123-client", p123Client, round);
            var expiring = new Pan123Session(p123Backend.IssueToken(10), MockPan123Backend.ValidUser, MockPan123Backend.ValidPass, true, "1230001", "uuid-r" + round);
            var info = await p123Client.GetAccountInfoAsync(expiring, CancellationToken.None);
            SmokeHelpers.Check(info.Nickname == "模拟123用户", "Stress Pan123 renewal failed");
        }

        // 百度一次性 QR 轮询 + BaiduNetdiskClient 实例（共享 bdHttp 顺便复验不会误 Dispose）
        var bdBackend = new MockBaiduBackend();
        using (var bdHandler = new MockRouteHttpHandler(bdBackend.HandleAsync))
        using (var bdHttp = new HttpClient(bdHandler))
        {
            var qrClient = new BaiduQrLoginClient(bdHttp);
            var bdClient = new BaiduNetdiskClient(bdHttp, new BaiduNetdiskClientOptions { ConfirmDelay = TimeSpan.Zero, DelayAsync = (_, _) => Task.CompletedTask });
            if (trackWeakRefs)
            {
                profiler.TrackWeakRef($"r{round}-baidu-qr-client", qrClient, round);
                profiler.TrackWeakRef($"r{round}-baidu-client", bdClient, round);
            }
            var qr = await qrClient.StartQrAsync(CancellationToken.None);
            _ = await qrClient.PollQrAsync(qr, CancellationToken.None);
            _ = await qrClient.PollQrAsync(qr, CancellationToken.None);
            var confirmed = await qrClient.PollQrAsync(qr, CancellationToken.None);
            var sess = await qrClient.ExchangeQrResultAsync(confirmed, BaiduSession.GenerateDeviceId(), CancellationToken.None, innerHandler: bdHandler);
            var acc = await bdClient.GetAccountInfoAsync(sess, CancellationToken.None);
            SmokeHelpers.Check(acc.UserId == MockBaiduBackend.UserUk, "Stress Baidu QR/account failed");
        }

        // 百度慢速刷新直链压测
        const long slowSize = 4 * 1024 * 1024;
        var slowPath = Path.Combine(roundDir, "baidu-slow-stress.bin");
        var slowResolved = new NetdiskResolvedDownload(NetdiskProviderKind.Baidu, $"{serverUrl}baidu-slow-{round}", "slow.bin", slowSize, headers, profile: "baidu_preview");
        var slowOpts = NetdiskBridge.BuildOptions(NetdiskProviderKind.Baidu,
            ("MaxConcurrency", 4),
            ("EnableSlowRecovery", true),
            ("SlowWindow", TimeSpan.FromMilliseconds(220)),
            ("SlowCooldown", TimeSpan.FromMilliseconds(100)),
            ("SlowMinRemainingBytes", 1L * 1024 * 1024),
            ("SlowMinBytesPerSecond", 256L * 1024),
            ("SlowMaxBytesPerSecond", 512L * 1024),
            ("SlowWarmupWindows", 0),
            ("SlowConsecutiveWindows", 1),
            ("SlowMaxAttempts", 2));
        var refreshed = 0;
        await RunSingleDownloadTrackedAsync(
            "压测百度慢速刷新",
            slowPath,
            slowResolved,
            _ =>
            {
                Interlocked.Increment(ref refreshed);
                return Task.FromResult(new NetdiskResolvedDownload(NetdiskProviderKind.Baidu, $"{serverUrl}baidu-fast-{round}", "slow.bin", slowSize, headers, reusedExisting: true, profile: "baidu_preview"));
            },
            slowOpts,
            profiler,
            round,
            trackWeakRefs ? $"r{round}-baidu-slow" : null);
        SmokeHelpers.Check(Volatile.Read(ref refreshed) == 1 && new FileInfo(slowPath).Length == slowSize, $"r{round} baidu slow refresh failed (refreshed={refreshed})");
    }
}
