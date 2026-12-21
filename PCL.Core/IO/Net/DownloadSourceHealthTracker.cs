using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace PCL.Core.IO.Net;

public sealed class DownloadSourceHealthTracker(Func<long>? clockMs = null)
{
    public static DownloadSourceHealthTracker Shared { get; } = new();

    private const long SampleTtlMs = 120_000;
    private const long MinBytesForSpeedSample = 256L * 1024;
    private const long MaxBytesForSmallFileSample = 64L * 1024;
    private const double SlowHostBytesPerSecond = 256d * 1024;
    private const double FastEnoughBytesPerSecond = 512d * 1024;
    private const double MinSpeedAdvantageBytesPerSecond = 128d * 1024;
    private const int MinSmallFileSamples = 4;
    private const double SlowSmallFileMs = 500d;
    private const double MinSmallFileAdvantageMs = 150d;
    private const int MaxTrackedHosts = 256;

    private readonly Func<long> _clockMs = clockMs ?? (static () => Environment.TickCount64);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HostHealth> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public void RecordSuccess(string url, long bytes, double elapsedSeconds, double requestElapsedSeconds = -1)
    {
        var host = ExtractHost(url);
        if (host.Length == 0) return;
        var now = _clockMs();
        lock (_lock)
        {
            var health = GetOrCreateLocked(host, now);
            health.ConsecutiveFailures = 0;
            health.CooldownUntilMs = 0;
            if (bytes >= MinBytesForSpeedSample && double.IsFinite(elapsedSeconds) && elapsedSeconds > 0.01)
            {
                var bps = bytes / elapsedSeconds;
                var fresh = health.SpeedSamples > 0 && now - health.LastSpeedMs <= SampleTtlMs;
                health.EwmaBytesPerSecond = fresh ? 0.3 * bps + 0.7 * health.EwmaBytesPerSecond : bps;
                health.SpeedSamples = fresh ? Math.Min(health.SpeedSamples + 1, 1000) : 1;
                health.LastSpeedMs = now;
            }
            else if (bytes > 0 && bytes <= MaxBytesForSmallFileSample)
            {
                var latencySeconds = requestElapsedSeconds > 0 ? requestElapsedSeconds : elapsedSeconds;
                var ms = latencySeconds * 1000d;
                if (double.IsFinite(latencySeconds) && latencySeconds > 0.001 && double.IsFinite(ms))
                {
                    var fresh = health.SmallFileSamples > 0 && now - health.LastSmallFileMs <= SampleTtlMs;
                    health.EwmaSmallFileMs = fresh ? 0.3 * ms + 0.7 * health.EwmaSmallFileMs : ms;
                    health.SmallFileSamples = fresh ? Math.Min(health.SmallFileSamples + 1, 1000) : 1;
                    health.LastSmallFileMs = now;
                }
            }
            health.LastUpdatedMs = now;
        }
    }

    public void RecordFailure(string url, Exception exception)
    {
        var host = ExtractHost(url);
        if (host.Length == 0) return;
        if (ShouldIgnoreFailure(host, exception)) return;
        var now = _clockMs();
        lock (_lock)
        {
            var health = GetOrCreateLocked(host, now);
            // 距上次失败已过期则重新起算，避免跨小时偶发失败叠加触发冷却。
            if (health.CooldownUntilMs <= now && now - health.LastFailureMs > SampleTtlMs)
                health.ConsecutiveFailures = 0;
            health.ConsecutiveFailures++;
            health.LastFailureMs = now;
            health.LastUpdatedMs = now;
            if (health.ConsecutiveFailures >= 2)
            {
                var cooldownMs = health.ConsecutiveFailures switch
                {
                    2 => 20_000L,
                    3 => 30_000L,
                    _ => 45_000L
                };
                health.CooldownUntilMs = now + cooldownMs;
            }
        }
    }

    public IReadOnlyList<string> OrderCandidates(IReadOnlyList<string> urls, long expectedSize = -1)
    {
        if (urls.Count <= 1) return urls;
        var now = _clockMs();
        var snapshots = new CandidateSnapshot[urls.Count];
        lock (_lock)
        {
            for (var i = 0; i < urls.Count; i++)
            {
                var host = ExtractHost(urls[i]);
                if (host.Length > 0 && _hosts.TryGetValue(host, out var health))
                {
                    var coolingDown = health.CooldownUntilMs > now;
                    var hasFreshSpeed = health.SpeedSamples > 0 && now - health.LastSpeedMs <= SampleTtlMs;
                    var hasFreshSmall = health.SmallFileSamples > 0 && now - health.LastSmallFileMs <= SampleTtlMs;
                    snapshots[i] = new CandidateSnapshot(
                        urls[i],
                        i,
                        coolingDown,
                        coolingDown ? health.CooldownUntilMs : 0,
                        hasFreshSpeed,
                        hasFreshSpeed ? health.EwmaBytesPerSecond : 0,
                        hasFreshSpeed ? health.SpeedSamples : 0,
                        hasFreshSmall,
                        hasFreshSmall ? health.EwmaSmallFileMs : 0,
                        hasFreshSmall ? health.SmallFileSamples : 0);
                }
                else
                {
                    snapshots[i] = new CandidateSnapshot(urls[i], i, false, 0, false, 0, 0, false, 0, 0);
                }
            }
        }

        var healthy = snapshots.Where(static s => !s.CoolingDown).ToList();
        var cooling = snapshots.Where(static s => s.CoolingDown)
            .OrderBy(static s => s.CooldownUntilMs)
            .ThenBy(static s => s.OriginalIndex)
            .ToList();

        if (healthy.Count > 1)
        {
            var reordered = false;
            var primary = healthy[0];
            if (primary.HasFreshSpeed && primary.SpeedSamples >= 2 &&
                primary.SpeedBps < SlowHostBytesPerSecond)
            {
                healthy = healthy
                    .OrderBy(s =>
                    {
                        if (s.OriginalIndex == primary.OriginalIndex) return 2;
                        if (s.HasFreshSpeed && s.SpeedSamples >= 2 &&
                            s.SpeedBps >= primary.SpeedBps * 1.5 &&
                            s.SpeedBps - primary.SpeedBps >= MinSpeedAdvantageBytesPerSecond) return 0;
                        if (!s.HasFreshSpeed || s.SpeedSamples < 2) return 1;
                        return 2;
                    })
                    .ThenByDescending(static s => s.SpeedBps)
                    .ThenBy(static s => s.OriginalIndex)
                    .ToList();
                reordered = true;
            }
            else if (primary.HasFreshSpeed && primary.SpeedSamples >= 2)
            {
                var fastest = healthy.Where(static s => s.HasFreshSpeed && s.SpeedSamples >= 2)
                    .OrderByDescending(static s => s.SpeedBps)
                    .FirstOrDefault();
                var significantlyFaster = fastest.Url is not null &&
                    fastest.OriginalIndex != primary.OriginalIndex &&
                    fastest.SpeedBps >= primary.SpeedBps * 1.5 &&
                    fastest.SpeedBps - primary.SpeedBps >= MinSpeedAdvantageBytesPerSecond &&
                    (primary.SpeedBps < FastEnoughBytesPerSecond || fastest.SpeedBps >= primary.SpeedBps * 2.0);
                if (significantlyFaster)
                {
                    healthy = healthy
                        .OrderBy(static s => s.HasFreshSpeed && s.SpeedSamples >= 2 ? 0 : 1)
                        .ThenByDescending(static s => s.SpeedBps)
                        .ThenBy(static s => s.OriginalIndex)
                        .ToList();
                    reordered = true;
                }
            }

            var considerSmallFile = expectedSize < 0 || expectedSize <= MaxBytesForSmallFileSample;
            if (!reordered && considerSmallFile && primary.HasFreshSmallFile &&
                primary.SmallFileSamples >= MinSmallFileSamples && primary.SmallFileMs >= SlowSmallFileMs)
            {
                // 过滤已知大文件吞吐明显劣于主源的候选，防止小文件延迟规则误抬慢速大源。
                bool IsKnownSlowerLargeHost(CandidateSnapshot s) =>
                    primary.HasFreshSpeed && primary.SpeedSamples >= 2 &&
                    s.HasFreshSpeed && s.SpeedSamples >= 2 &&
                    s.SpeedBps < SlowHostBytesPerSecond &&
                    s.SpeedBps * 1.5 <= primary.SpeedBps;

                var hasBetterSmall = healthy.Any(s =>
                    s.OriginalIndex != primary.OriginalIndex &&
                    !IsKnownSlowerLargeHost(s) &&
                    (!s.HasFreshSmallFile || s.SmallFileSamples < MinSmallFileSamples ||
                     (s.SmallFileMs * 1.5 <= primary.SmallFileMs && primary.SmallFileMs - s.SmallFileMs >= MinSmallFileAdvantageMs)));
                if (hasBetterSmall)
                {
                    healthy = healthy
                        .OrderBy(s =>
                        {
                            if (s.OriginalIndex == primary.OriginalIndex) return 2;
                            if (IsKnownSlowerLargeHost(s)) return 3;
                            if (s.HasFreshSmallFile && s.SmallFileSamples >= MinSmallFileSamples &&
                                s.SmallFileMs * 1.5 <= primary.SmallFileMs &&
                                primary.SmallFileMs - s.SmallFileMs >= MinSmallFileAdvantageMs) return 0;
                            if (!s.HasFreshSmallFile || s.SmallFileSamples < MinSmallFileSamples) return 1;
                            return 2;
                        })
                        .ThenBy(static s => s.HasFreshSmallFile ? s.SmallFileMs : double.MaxValue)
                        .ThenBy(static s => s.OriginalIndex)
                        .ToList();
                }
            }
        }

        var ordered = new List<string>(urls.Count);
        foreach (var item in healthy) ordered.Add(item.Url);
        foreach (var item in cooling) ordered.Add(item.Url);
        return ordered;
    }

    private HostHealth GetOrCreateLocked(string host, long now)
    {
        if (_hosts.TryGetValue(host, out var existing))
            return existing;

        if (_hosts.Count >= MaxTrackedHosts)
        {
            var expiredKeys = _hosts
                .Where(pair => pair.Value.CooldownUntilMs <= now && now - pair.Value.LastUpdatedMs > SampleTtlMs)
                .Select(static pair => pair.Key)
                .ToList();
            foreach (var key in expiredKeys) _hosts.Remove(key);
            if (_hosts.Count >= MaxTrackedHosts)
            {
                var evictKeys = _hosts
                    .OrderBy(static pair => pair.Value.LastUpdatedMs)
                    .Take(_hosts.Count / 2)
                    .Select(static pair => pair.Key)
                    .ToList();
                foreach (var key in evictKeys) _hosts.Remove(key);
            }
        }

        var created = new HostHealth { LastUpdatedMs = now };
        _hosts[host] = created;
        return created;
    }

    private static bool ShouldIgnoreFailure(string host, Exception exception)
    {
        if (exception is OperationCanceledException && !ContainsTimeoutException(exception))
            return true;

        // 已知镜像站返回 403 通常是限流/节点异常，应触发冷却以便切回官方源。
        if (exception is HttpRequestException { StatusCode: HttpStatusCode.Forbidden } &&
            DownloadSourcePolicy.IsKnownMirrorHost(host))
            return false;

        return exception is HttpRequestException
        {
            StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Gone or
                        HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest
        };
    }

    private static bool ContainsTimeoutException(Exception exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
                return true;
        }
        return false;
    }

    private static string ExtractHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";

    private sealed class HostHealth
    {
        public int ConsecutiveFailures { get; set; }
        public long CooldownUntilMs { get; set; }
        public double EwmaBytesPerSecond { get; set; }
        public int SpeedSamples { get; set; }
        public long LastSpeedMs { get; set; }
        public double EwmaSmallFileMs { get; set; }
        public int SmallFileSamples { get; set; }
        public long LastSmallFileMs { get; set; }
        public long LastFailureMs { get; set; }
        public long LastUpdatedMs { get; set; }
    }

    private readonly record struct CandidateSnapshot(
        string Url,
        int OriginalIndex,
        bool CoolingDown,
        long CooldownUntilMs,
        bool HasFreshSpeed,
        double SpeedBps,
        int SpeedSamples,
        bool HasFreshSmallFile,
        double SmallFileMs,
        int SmallFileSamples);
}
