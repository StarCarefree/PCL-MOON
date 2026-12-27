using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

internal static class McmodModpackService
{
    private const int MaxDiskEntries = 512;
    private const int MaxSummaryDescChars = 240;
    private const int FlushDebounceMs = 1500;
    private const int BaseLaunchIntervalMs = 250;
    private const int MaxLaunchIntervalMs = 1500;
    private static readonly TimeSpan DiskTtl = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly Uri Origin = new("https://www.mcmod.cn/");

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = 8,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static readonly McmodCatalog SharedCatalog = new(SharedHttp);

    private static readonly ConcurrentDictionary<int, Task<McmodPack>> InFlightDetails = new();
    private static readonly SemaphoreSlim DetailConcurrency = new(2, 2);
    private static readonly SemaphoreSlim DegradedSerial = new(1, 1);
    private static readonly object ThrottleLock = new();
    private static DateTimeOffset _nextLaunchAt;
    private static DateTimeOffset _detailCooldownUntil;
    private static DateTimeOffset _degradedUntil;
    private static int _launchIntervalMs = BaseLaunchIntervalMs;
    private static int _consecutiveSuccesses;

    private static readonly object CacheLock = new();
    private static Dictionary<int, CachedEntry>? _diskCache;
    private static bool _diskLoaded;
    private static bool _diskDirty;
    private static Timer? _flushTimer;

    private sealed record CachedEntry(long SavedAtUnixSeconds, McmodPack Pack);

    private static string CachePath => Path.Combine(ModBase.pathTemp, "Cache", "McmodModpackDetails.v2.json");

    public static void RememberListSummaries(IEnumerable<McmodPack> packs)
    {
        if (packs is null) return;
        var now = DateTimeOffset.UtcNow;
        var nowUnix = now.ToUnixTimeSeconds();
        var changed = false;
        lock (CacheLock)
        {
            EnsureDiskLoadedLocked();
            foreach (var pack in packs)
            {
                if (pack is null || pack.WikiId <= 0 || pack.ResourceType != "modpack") continue;
                var compacted = CompactPack(pack);
                if (_diskCache!.TryGetValue(pack.WikiId, out var existing)
                    && now - DateTimeOffset.FromUnixTimeSeconds(existing.SavedAtUnixSeconds) < DiskTtl)
                {
                    if (existing.Pack.Links.Length > 0)
                    {
                        if (string.IsNullOrWhiteSpace(existing.Pack.Icon) && !string.IsNullOrWhiteSpace(compacted.Icon))
                        {
                            _diskCache[pack.WikiId] = existing with { Pack = existing.Pack with { Icon = compacted.Icon } };
                            changed = true;
                        }
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(existing.Pack.Icon) && string.IsNullOrWhiteSpace(compacted.Icon))
                        compacted = compacted with { Icon = existing.Pack.Icon };
                }
                _diskCache[pack.WikiId] = new CachedEntry(nowUnix, compacted);
                changed = true;
            }
            if (changed)
            {
                _diskDirty = true;
                _flushTimer ??= new Timer(static _ => FlushDiskCache(), null, Timeout.Infinite, Timeout.Infinite);
                _flushTimer.Change(FlushDebounceMs, Timeout.Infinite);
            }
        }
    }

    public static (IReadOnlyList<McmodPack> Items, int TotalPages) ListCachedPacks(
        int page, int pageSize = 24, string minecraft = "", string loader = "", int category = 0, string sort = "")
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 24;
        var now = DateTimeOffset.UtcNow;
        var hasFilter = !string.IsNullOrWhiteSpace(minecraft) || !string.IsNullOrWhiteSpace(loader) || category > 0;
        var entries = new List<CachedEntry>();
        lock (CacheLock)
        {
            EnsureDiskLoadedLocked();
            foreach (var entry in _diskCache!.Values)
            {
                if (entry?.Pack is null) continue;
                if (now - DateTimeOffset.FromUnixTimeSeconds(entry.SavedAtUnixSeconds) >= DiskTtl) continue;
                if (hasFilter && !McmodDownloadFilter.MatchesFilters(entry.Pack, minecraft, loader, category)) continue;
                entries.Add(entry);
            }
        }
        var ordered = sort is "createtime" or "newest" or "lastedittime" or "updated"
            ? entries.OrderByDescending(e => e.SavedAtUnixSeconds).ThenByDescending(e => e.Pack.Views)
            : entries.OrderByDescending(e => e.Pack.Views).ThenByDescending(e => e.SavedAtUnixSeconds);
        var list = ordered.Select(e => e.Pack).ToList();
        var totalPages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)pageSize));
        var slice = list.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        return (slice, totalPages);
    }

    public static IReadOnlyList<McmodPack> SearchCachedPacks(string query, int maxResults = 15)
    {
        var keywords = (query ?? "").Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (keywords.Length == 0 || maxResults <= 0) return [];
        var full = string.Join(" ", keywords);
        var scored = new List<(McmodPack Pack, int Score)>();
        lock (CacheLock)
        {
            EnsureDiskLoadedLocked();
            foreach (var entry in _diskCache!.Values)
            {
                var pack = entry.Pack;
                if (pack is null) continue;
                var name = pack.Name ?? "";
                var ename = pack.EnglishName ?? "";
                var desc = pack.Description ?? "";
                if (!keywords.All(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)
                    || ename.Contains(k, StringComparison.OrdinalIgnoreCase)
                    || desc.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var score = name.Equals(full, StringComparison.OrdinalIgnoreCase) ? 100
                    : name.StartsWith(full, StringComparison.OrdinalIgnoreCase) ? 80
                    : name.Contains(full, StringComparison.OrdinalIgnoreCase) ? 60
                    : ename.Contains(full, StringComparison.OrdinalIgnoreCase) ? 40 : 20;
                scored.Add((pack, score));
            }
        }
        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Pack.Views)
            .Select(x => x.Pack)
            .Take(maxResults)
            .ToArray();
    }

    public static bool TryGetCachedDetail(int wikiId, out McmodPack detail)
    {
        if (SharedCatalog.TryGetCachedDetail(wikiId, out detail, "modpack"))
            return true;

        var now = DateTimeOffset.UtcNow;
        lock (CacheLock)
        {
            EnsureDiskLoadedLocked();
            if (_diskCache!.TryGetValue(wikiId, out var entry) &&
                now - DateTimeOffset.FromUnixTimeSeconds(entry.SavedAtUnixSeconds) < DiskTtl)
            {
                detail = entry.Pack;
                return true;
            }
        }

        detail = null!;
        return false;
    }

    public static async Task<McmodPack> GetDetailAsync(int wikiId, CancellationToken ct = default)
    {
        if (wikiId is < 1 or > 10000000) throw new ArgumentOutOfRangeException(nameof(wikiId));
        if (TryGetCachedDetail(wikiId, out var cached))
            return cached;

        var sharedTask = InFlightDetails.GetOrAdd(wikiId, static id => FetchDetailAdaptiveAsync(id));
        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<McmodPack> FetchDetailAdaptiveAsync(int wikiId)
    {
        try
        {
            if (TryGetCachedDetail(wikiId, out var cached))
                return cached;

            var isDegraded = IsDegradedNow();
            var gate = isDegraded ? DegradedSerial : DetailConcurrency;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (TryGetCachedDetail(wikiId, out cached))
                    return cached;

                TimeSpan wait;
                lock (ThrottleLock)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (_detailCooldownUntil > now)
                        throw new HttpRequestException("MC百科暂时限流，请稍后再试；已有缓存仍可浏览。", null, HttpStatusCode.TooManyRequests);
                    wait = _nextLaunchAt - now;
                    var scheduled = wait > TimeSpan.Zero ? _nextLaunchAt : now;
                    _nextLaunchAt = scheduled.AddMilliseconds(_launchIntervalMs);
                }

                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait).ConfigureAwait(false);

                using var reqCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Origin, $"modpack/{wikiId}.html"));
                request.Headers.UserAgent.ParseAdd("PCL-MOON/1.0 (+https://www.mcmod.cn/modpack.html)");
                using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retry = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow)
                        ?? TimeSpan.FromMinutes(1);
                    var cooldownSeconds = Math.Clamp(retry.TotalSeconds, 60, 300);
                    lock (ThrottleLock)
                    {
                        var now = DateTimeOffset.UtcNow;
                        _detailCooldownUntil = now.AddSeconds(cooldownSeconds);
                        _degradedUntil = now.AddMinutes(10);
                        _launchIntervalMs = MaxLaunchIntervalMs;
                        _consecutiveSuccesses = 0;
                    }
                    throw new HttpRequestException("MC百科暂时限流，请稍后再试；已有缓存仍可浏览。", null, HttpStatusCode.TooManyRequests);
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > McmodCatalog.MaxHtmlBytes)
                    throw new InvalidDataException("百科页面超过大小上限。");

                var html = await ReadHtmlPooledAsync(response.Content, reqCts.Token).ConfigureAwait(false);
                var parsed = McmodCatalog.ParseDetail(SliceDetailHtmlForSummary(html), wikiId, "modpack");
                var detail = CompactPack(parsed);
                RecordSuccess();
                ScheduleDiskCacheSave(detail);
                return detail;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw;
            }
            catch (Exception)
            {
                RecordTransientFailure();
                throw;
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            InFlightDetails.TryRemove(wikiId, out _);
        }
    }

    private static async Task<string> ReadHtmlPooledAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        var total = 0;
        try
        {
            while (true)
            {
                if (total == buffer.Length)
                {
                    var nextSize = Math.Min(buffer.Length * 2, McmodCatalog.MaxHtmlBytes + 1);
                    if (nextSize <= total)
                        throw new InvalidDataException("百科页面超过大小上限。");
                    var next = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(buffer, 0, next, 0, total);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = next;
                }

                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > McmodCatalog.MaxHtmlBytes)
                    throw new InvalidDataException("百科页面超过大小上限。");
            }
            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string SliceDetailHtmlForSummary(string html)
    {
        var idxLinks = html.IndexOf("common-link-frame", StringComparison.Ordinal);
        var idxText = html.IndexOf("data-id=\"1\"", StringComparison.Ordinal);
        if (idxLinks < 0 || idxText < 0) return html;

        var idxViews = html.IndexOf("总浏览", StringComparison.Ordinal);
        var cutAt = Math.Max(idxText + 6000, Math.Max(idxLinks + 8000, idxViews >= 0 ? idxViews + 2000 : 0));
        var idxComment = html.IndexOf("common-comment", StringComparison.Ordinal);
        if (idxComment > idxLinks + 4000 && idxComment < cutAt)
            cutAt = idxComment;

        return cutAt > 0 && cutAt < html.Length ? html[..cutAt] : html;
    }

    private static McmodPack CompactPack(McmodPack pack)
    {
        var desc = CollapseAndTruncate(pack.Description, MaxSummaryDescChars);
        var qualified = McmodDownloadFilter.GetQualifiedLinks(pack)
            .Select(l => new McmodLink(l.Label, l.Url, l.Description))
            .ToArray();
        return pack with
        {
            Description = desc,
            Authors = [],
            Links = qualified
        };
    }

    private static string CollapseAndTruncate(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxChars + 1));
        var prevSpace = false;
        foreach (var ch in text.AsSpan().Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
            if (sb.Length >= maxChars) break;
        }
        return sb.ToString().TrimEnd();
    }

    private static bool IsDegradedNow()
    {
        lock (ThrottleLock)
            return _degradedUntil > DateTimeOffset.UtcNow;
    }

    private static void RecordSuccess()
    {
        lock (ThrottleLock)
        {
            _consecutiveSuccesses++;
            if (_consecutiveSuccesses >= 8 && _degradedUntil <= DateTimeOffset.UtcNow && _launchIntervalMs > BaseLaunchIntervalMs)
            {
                _launchIntervalMs = Math.Max(BaseLaunchIntervalMs, _launchIntervalMs - 250);
                _consecutiveSuccesses = 0;
            }
        }
    }

    private static void RecordTransientFailure()
    {
        lock (ThrottleLock)
        {
            _consecutiveSuccesses = 0;
            _launchIntervalMs = Math.Min(MaxLaunchIntervalMs, _launchIntervalMs + 250);
        }
    }

    public static McmodPack MergeCandidateWithDetail(McmodPack candidate, McmodPack detail) =>
        detail with
        {
            // 列表页自带 170x115 小缩略图，避免覆盖成详情页 480x300 大图导致位图缓存膨胀
            Icon = !string.IsNullOrWhiteSpace(candidate.Icon) ? candidate.Icon : detail.Icon,
            Description = string.IsNullOrWhiteSpace(detail.Description) ? CollapseAndTruncate(candidate.Description, MaxSummaryDescChars) : detail.Description
        };

    public static void TrimMemory()
    {
        FlushDiskCache();
        SharedCatalog.TrimCache();
        lock (CacheLock)
        {
            _diskCache = null;
            _diskLoaded = false;
        }
    }

    public static void FlushDiskCache()
    {
        Dictionary<int, CachedEntry>? snapshot = null;
        string? path = null;
        lock (CacheLock)
        {
            _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            if (!_diskDirty || _diskCache is null) return;
            _diskDirty = false;
            TrimDiskCacheLocked(DateTimeOffset.UtcNow);
            snapshot = new Dictionary<int, CachedEntry>(_diskCache);
            path = CachePath;
        }

        WriteJsonAtomically(path, snapshot);
    }

    private static void ScheduleDiskCacheSave(McmodPack detail)
    {
        lock (CacheLock)
        {
            EnsureDiskLoadedLocked();
            _diskCache![detail.WikiId] = new CachedEntry(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), detail);
            _diskDirty = true;
            _flushTimer ??= new Timer(static _ => FlushDiskCache(), null, Timeout.Infinite, Timeout.Infinite);
            _flushTimer.Change(FlushDebounceMs, Timeout.Infinite);
        }
    }

    private static void TrimDiskCacheLocked(DateTimeOffset now)
    {
        if (_diskCache is null || _diskCache.Count <= MaxDiskEntries) return;
        var expired = _diskCache
            .Where(p => now - DateTimeOffset.FromUnixTimeSeconds(p.Value.SavedAtUnixSeconds) >= DiskTtl)
            .Select(p => p.Key)
            .ToList();
        foreach (var k in expired) _diskCache.Remove(k);

        while (_diskCache.Count > MaxDiskEntries)
        {
            var oldest = _diskCache.MinBy(p => p.Value.SavedAtUnixSeconds).Key;
            _diskCache.Remove(oldest);
        }
    }

    private static void WriteJsonAtomically(string path, Dictionary<int, CachedEntry> snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
                JsonSerializer.Serialize(fs, snapshot, JsonOptions);
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[MCMod] 写入整合包详情缓存失败", ModBase.LogLevel.Debug);
        }
    }

    private static void EnsureDiskLoadedLocked()
    {
        if (_diskLoaded) return;
        _diskLoaded = true;
        _diskCache = new Dictionary<int, CachedEntry>();
        try
        {
            var path = CachePath;
            if (!File.Exists(path)) return;
            using var fs = File.OpenRead(path);
            var parsed = JsonSerializer.Deserialize<Dictionary<int, CachedEntry>>(fs, JsonOptions);
            if (parsed is null) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, entry) in parsed)
            {
                if (entry?.Pack is null) continue;
                if (now - DateTimeOffset.FromUnixTimeSeconds(entry.SavedAtUnixSeconds) < DiskTtl)
                    _diskCache[id] = entry with { Pack = CompactPack(entry.Pack) };
            }
        }
        catch
        {
            _diskCache.Clear();
        }
    }
}
