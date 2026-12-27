using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace NetdiskDownloadSmoke;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: Netdisk.DownloadSmoke.exe <launcherBuildDir> <scratchDir> [reportPath]");
            return 2;
        }

        var launcherDir = Path.GetFullPath(args[0]);
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var path = Path.Combine(launcherDir, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };

        try
        {
            RunAsync(args).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunAsync(string[] args)
    {
        var scratch = Path.GetFullPath(args[1]);
        var reportPath = args.Length >= 3
            ? Path.GetFullPath(args[2])
            : Path.Combine(Path.GetDirectoryName(scratch) ?? scratch, "memory-report.json");

        SmokeHelpers.InitializeHeadlessLauncher(scratch);
        var profiler = new MemoryProfiler(() => NetdiskBridge.HostThrottleCount);

        // 1. 123 协议端到端 + 分段下载/续传/MD5 校验与篡改拦截
        await RunPan123SuiteAsync(scratch, profiler);

        // 2. 百度协议端到端 + 慢速窗口重连与刷新直链恢复 + 回滚与清理边界
        await RunBaiduSuiteAsync(scratch, profiler);

        // 3. HostThrottles 静态字典上界检查
        var (hostBurstInput, hostAfterBurst) = DownloadAndMemoryScenarios.RunHostThrottleBoundsCheck();

        // 4. 12 轮后台静默压测与内存/句柄/WeakReference 定位审计
        var report = await DownloadAndMemoryScenarios.RunMemoryStressAndLeakAuditAsync(scratch, reportPath, profiler, hostBurstInput, hostAfterBurst);
        SmokeHelpers.Check(report.Passed, "Memory/handle/WeakReference audit failed: " + string.Join("; ", report.Violations));

        Console.WriteLine($"PASS: {SmokeHelpers.ChecksPassed} netdisk E2E & memory checks passed (report={reportPath})");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunPan123SuiteAsync(string scratch, MemoryProfiler profiler)
    {
        const long pan123FileSize = 4 * 1024 * 1024;
        var resolved = await ProtocolScenarios.RunPan123ProtocolE2EAsync(scratch, "http://127.0.0.1:18080/pan123-final.bin", pan123FileSize, profiler);
        await DownloadAndMemoryScenarios.RunPan123DownloadScenariosAsync(scratch, resolved, pan123FileSize, profiler);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunBaiduSuiteAsync(string scratch, MemoryProfiler profiler)
    {
        const long baiduFileSize = 6 * 1024 * 1024;
        using var baiduCtx = await ProtocolScenarios.RunBaiduProtocolE2EAsync(scratch, baiduFileSize, profiler);
        profiler.TrackWeakRef("baidu-client-e2e", baiduCtx.Client, 0);
        profiler.TrackWeakRef("baidu-resolved-e2e", baiduCtx.Resolved, 0);
        await DownloadAndMemoryScenarios.RunBaiduSlowRecoveryScenarioAsync(scratch, baiduCtx, baiduFileSize, profiler);
    }
}
