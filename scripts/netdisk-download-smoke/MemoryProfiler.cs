using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetdiskDownloadSmoke;

internal sealed class MemorySample
{
    public required string Label { get; init; }
    public int Round { get; init; }
    public DateTime TimestampUtc { get; init; }
    public long ManagedBytes { get; init; }
    public long HeapSizeBytes { get; init; }
    public long FragmentedBytes { get; init; }
    public long PrivateMemoryBytes { get; init; }
    public long WorkingSetBytes { get; init; }
    public int HandleCount { get; init; }
    public int ThreadCount { get; init; }
    public int Gen0Collections { get; init; }
    public int Gen1Collections { get; init; }
    public int Gen2Collections { get; init; }
    public int HostThrottlesCount { get; init; }
}

internal sealed class WeakRefSurvivor
{
    public required string Label { get; init; }
    public required string TypeName { get; init; }
    public int CreatedRound { get; init; }
    public int SurvivedRounds { get; init; }
    public int GcGeneration { get; init; }
    public required string SuspectedRetentionHint { get; init; }
}

internal sealed class MemoryAuditReport
{
    public DateTime GeneratedAtUtc { get; init; }
    public required string ProcessName { get; init; }
    public int ProcessId { get; init; }
    public int TotalRounds { get; init; }
    public required MemorySample Baseline { get; init; }
    public required MemorySample Peak { get; init; }
    public required MemorySample Final { get; init; }
    public long ManagedNetDeltaBytes { get; init; }
    public long HeapNetDeltaBytes { get; init; }
    public long PrivateMemoryNetDeltaBytes { get; init; }
    public long WorkingSetNetDeltaBytes { get; init; }
    public int HandleNetDelta { get; init; }
    public double ManagedSlopeBytesPerRound { get; init; }
    public bool LinearGrowthDetected { get; init; }
    public int HostThrottlesBurstInputCount { get; init; }
    public int HostThrottlesAfterBurstCount { get; init; }
    public int WeakReferencesTracked { get; init; }
    public required List<WeakRefSurvivor> SurvivingWeakReferences { get; init; }
    public required List<MemorySample> Samples { get; init; }
    public required List<string> Violations { get; init; }
    public bool Passed => Violations.Count == 0;
}

internal sealed class MemoryProfiler
{
    private readonly Func<int> _hostThrottlesCountProvider;
    private readonly List<MemorySample> _samples = [];
    private readonly List<(string Label, string TypeName, int Round, WeakReference Ref)> _trackedRefs = [];
    private MemorySample? _baseline;

    internal MemoryProfiler(Func<int> hostThrottlesCountProvider)
    {
        _hostThrottlesCountProvider = hostThrottlesCountProvider;
    }

    internal static void ForceFullGc()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
    }

    internal void TrackWeakRef(string label, object? instance, int round)
    {
        if (instance is null) return;
        _trackedRefs.Add((label, instance.GetType().FullName ?? instance.GetType().Name, round, new WeakReference(instance)));
    }

    internal MemorySample Capture(string label, int round, bool setBaseline = false)
    {
        ForceFullGc();
        var managedBytes = GC.GetTotalMemory(true);
        var gcInfo = GC.GetGCMemoryInfo();
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var sample = new MemorySample
        {
            Label = label,
            Round = round,
            TimestampUtc = DateTime.UtcNow,
            ManagedBytes = managedBytes,
            HeapSizeBytes = gcInfo.HeapSizeBytes,
            FragmentedBytes = gcInfo.FragmentedBytes,
            PrivateMemoryBytes = proc.PrivateMemorySize64,
            WorkingSetBytes = proc.WorkingSet64,
            HandleCount = proc.HandleCount,
            ThreadCount = proc.Threads.Count,
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2),
            HostThrottlesCount = _hostThrottlesCountProvider()
        };
        if (setBaseline) _baseline = sample;
        _samples.Add(sample);
        return sample;
    }

    internal MemoryAuditReport BuildAndSaveReport(string reportPath, int totalRounds, int hostBurstInput, int hostAfterBurst)
    {
        ForceFullGc();
        var finalSample = _samples.LastOrDefault() ?? Capture("final", totalRounds);
        var baseline = _baseline ?? _samples.First();
        var peak = new MemorySample
        {
            Label = "peak",
            Round = _samples.MaxBy(s => s.ManagedBytes)?.Round ?? totalRounds,
            TimestampUtc = DateTime.UtcNow,
            ManagedBytes = _samples.Max(s => s.ManagedBytes),
            HeapSizeBytes = _samples.Max(s => s.HeapSizeBytes),
            FragmentedBytes = _samples.Max(s => s.FragmentedBytes),
            PrivateMemoryBytes = _samples.Max(s => s.PrivateMemoryBytes),
            WorkingSetBytes = _samples.Max(s => s.WorkingSetBytes),
            HandleCount = _samples.Max(s => s.HandleCount),
            ThreadCount = _samples.Max(s => s.ThreadCount),
            Gen0Collections = finalSample.Gen0Collections,
            Gen1Collections = finalSample.Gen1Collections,
            Gen2Collections = finalSample.Gen2Collections,
            HostThrottlesCount = _samples.Max(s => s.HostThrottlesCount)
        };

        var survivors = new List<WeakRefSurvivor>();
        foreach (var (label, typeName, createdRound, wr) in _trackedRefs)
        {
            var target = wr.Target;
            if (target is null) continue;
            var gen = -1;
            try { gen = GC.GetGeneration(target); } catch { }
            survivors.Add(new WeakRefSurvivor
            {
                Label = label,
                TypeName = typeName,
                CreatedRound = createdRound,
                SurvivedRounds = Math.Max(0, totalRounds - createdRound),
                GcGeneration = gen,
                SuspectedRetentionHint = InferRetentionHint(typeName)
            });
        }

        var roundSamples = _samples.Where(s => s.Round > 0).ToList();
        var slope = ComputeLinearSlopeBytesPerRound(roundSamples);
        // 仅当斜率 > 512 KiB/轮 且末三轮均值比前三轮均值高出 > 4 MiB 判定为持续线性上涨
        var linearGrowth = false;
        if (roundSamples.Count >= 6)
        {
            var headAvg = roundSamples.Take(3).Average(s => (double)s.ManagedBytes);
            var tailAvg = roundSamples.TakeLast(3).Average(s => (double)s.ManagedBytes);
            linearGrowth = slope > 512 * 1024 && (tailAvg - headAvg) > 4 * 1024 * 1024;
        }

        var managedDelta = finalSample.ManagedBytes - baseline.ManagedBytes;
        var heapDelta = finalSample.HeapSizeBytes - baseline.HeapSizeBytes;
        var privateDelta = finalSample.PrivateMemoryBytes - baseline.PrivateMemoryBytes;
        var wsDelta = finalSample.WorkingSetBytes - baseline.WorkingSetBytes;
        var handleDelta = finalSample.HandleCount - baseline.HandleCount;

        const long maxDeltaBytes = 8L * 1024 * 1024;
        var violations = new List<string>();
        if (managedDelta >= maxDeltaBytes)
            violations.Add($"Managed memory net delta {managedDelta / 1048576.0:F2} MiB >= 8.00 MiB");
        if (heapDelta >= maxDeltaBytes)
            violations.Add($"GC HeapSizeBytes net delta {heapDelta / 1048576.0:F2} MiB >= 8.00 MiB");
        if (linearGrowth)
            violations.Add($"Continuous linear managed memory growth detected: slope={slope / 1024.0:F1} KiB/round");
        if (handleDelta > 8)
            violations.Add($"HandleCount net delta {handleDelta} > 8 (baseline={baseline.HandleCount}, final={finalSample.HandleCount})");
        if (survivors.Count > 0)
            violations.Add($"{survivors.Count} WeakReference(s) remained alive after full GC: " +
                string.Join("; ", survivors.Take(8).Select(s => $"{s.Label}({s.TypeName}, round={s.CreatedRound}, gen={s.GcGeneration})")));
        if (hostBurstInput > 0 && hostAfterBurst >= hostBurstInput)
            violations.Add($"HostThrottles unbounded growth: inserted={hostBurstInput}, retained={hostAfterBurst}");

        using var proc = Process.GetCurrentProcess();
        var report = new MemoryAuditReport
        {
            GeneratedAtUtc = DateTime.UtcNow,
            ProcessName = proc.ProcessName,
            ProcessId = proc.Id,
            TotalRounds = totalRounds,
            Baseline = baseline,
            Peak = peak,
            Final = finalSample,
            ManagedNetDeltaBytes = managedDelta,
            HeapNetDeltaBytes = heapDelta,
            PrivateMemoryNetDeltaBytes = privateDelta,
            WorkingSetNetDeltaBytes = wsDelta,
            HandleNetDelta = handleDelta,
            ManagedSlopeBytesPerRound = slope,
            LinearGrowthDetected = linearGrowth,
            HostThrottlesBurstInputCount = hostBurstInput,
            HostThrottlesAfterBurstCount = hostAfterBurst,
            WeakReferencesTracked = _trackedRefs.Count,
            SurvivingWeakReferences = survivors,
            Samples = _samples,
            Violations = violations
        };

        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        File.WriteAllText(reportPath, json, new UTF8Encoding(false));
        return report;
    }

    private static double ComputeLinearSlopeBytesPerRound(List<MemorySample> samples)
    {
        if (samples.Count < 2) return 0;
        var n = samples.Count;
        double sumX = 0, sumY = 0, sumXY = 0, sumXX = 0;
        for (var i = 0; i < n; i++)
        {
            double x = i + 1;
            double y = samples[i].ManagedBytes;
            sumX += x;
            sumY += y;
            sumXY += x * y;
            sumXX += x * x;
        }
        var denom = n * sumXX - sumX * sumX;
        return denom == 0 ? 0 : (n * sumXY - sumX * sumY) / denom;
    }

    private static string InferRetentionHint(string typeName)
    {
        if (typeName.Contains("LoaderCombo", StringComparison.Ordinal) || typeName.Contains("Task", StringComparison.Ordinal))
            return "可能被 ModLoader.loaderTaskbar、静态事件回调、CancellationTokenRegistration 或未完成的后台 Task 闭包持有";
        if (typeName.Contains("LoaderDownload", StringComparison.Ordinal))
            return "可能被 ModNet.NetManager、DownloadFile 事件订阅或未释放的 HttpResponseMessage/FileStream 异步状态机持有";
        if (typeName.Contains("NetdiskResolvedDownload", StringComparison.Ordinal))
            return "可能被 refreshAsync 委托闭包、Loader 字段或静态缓存字典持有";
        if (typeName.Contains("Pan123", StringComparison.Ordinal) || typeName.Contains("Baidu", StringComparison.Ordinal))
            return "可能被静态 HttpClient/SocketsHttpHandler 回调、未释放 CancellationTokenSource 或静态会话缓存持有";
        return "请检查静态字段、事件订阅、Timer 或未完成异步任务闭包";
    }
}
