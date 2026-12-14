using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace PCL.Core.IO.Net;

public static class DownloadSourcePolicy
{
    private const string ModrinthCdnPrefix = "https://cdn.modrinth.com/";
    private const string ForgeCdnPrefix = "https://edge.forgecdn.net/";
    private const string ForgeMediaCdnPrefix = "https://mediafilez.forgecdn.net/";
    private const string McimMirrorPrefix = "https://mod.mcimirror.top/";

    public static bool PreferOfficial(int sourceMode, bool officialFast)
        => sourceMode == 2 || (sourceMode == 1 && officialFast);

    public static IReadOnlyList<string> OrderSources(
        IEnumerable<string> officialUrls,
        IEnumerable<string> mirrorUrls,
        bool preferOfficial)
    {
        var primary = preferOfficial ? officialUrls : mirrorUrls;
        var secondary = preferOfficial ? mirrorUrls : officialUrls;
        return primary.Concat(secondary)
            .Where(static u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public static IReadOnlyList<(string Url, int TimeoutSeconds)> BuildCommunityApiAttempts(
        string url,
        string? mirrorUrl,
        int solution)
    {
        if (string.IsNullOrWhiteSpace(mirrorUrl) || string.Equals(mirrorUrl, url, StringComparison.Ordinal))
            return [(url, 15)];

        return solution switch
        {
            0 => [(mirrorUrl, 5), (mirrorUrl, 10), (url, 15)],
            1 => [(url, 8), (mirrorUrl, 5), (url, 15), (mirrorUrl, 10)],
            _ => [(url, 5), (url, 15), (mirrorUrl, 10)]
        };
    }

    public static IReadOnlyList<string> OrderCommunityDownloadUrls(IEnumerable<string> urls, int solution)
    {
        var raw = urls
            .Where(static u => !string.IsNullOrWhiteSpace(u))
            .Select(static u => u.Trim())
            .ToList();
        if (raw.Count == 0) return [];

        var official = new List<string>();
        var mirror = new List<string>();
        foreach (var item in raw)
        {
            var (off, mir) = SplitCommunityPair(item);
            if (off is not null) official.Add(off);
            if (mir is not null) mirror.Add(mir);
        }

        return solution switch
        {
            0 => mirror.Concat(official).Distinct(StringComparer.Ordinal).ToArray(),
            2 => official.Count > 0
                ? official.Distinct(StringComparer.Ordinal).ToArray()
                : raw.Distinct(StringComparer.Ordinal).ToArray(),
            _ => official.Concat(mirror).Distinct(StringComparer.Ordinal).ToArray()
        };
    }

    public static bool ShouldRetryCurrentSourceBeforeFallback(Exception exception)
    {
        if (exception is TimeoutException or OperationCanceledException)
            return false;

        if (exception is HttpRequestException { StatusCode: { } status })
        {
            var code = (int)status;
            if (code is 504 or 522 or 524)
                return false;
            if (code is >= 400 and < 500 && status is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests)
                return false;
        }

        return true;
    }

    public static bool IsTransientGatewayOrRateLimitError(Exception? exception)
        => exception is HttpRequestException { StatusCode: { } status }
           && (int)status is 429 or 502 or 503 or 504 or 520 or 521 or 522 or 523 or 524;

    public static int GetMaxDownloadRetries(Exception? lastException)
        => IsTransientGatewayOrRateLimitError(lastException) ? 5 : 3;

    public static int GetRetryDelayMilliseconds(Exception? lastException, int retryIndex, int jitterMs)
    {
        var safeJitter = Math.Max(0, jitterMs);
        if (IsTransientGatewayOrRateLimitError(lastException))
        {
            int[] backoff = [1000, 2000, 4000, 6000, 8000];
            var baseMs = backoff[Math.Clamp(retryIndex, 0, backoff.Length - 1)];
            return baseMs + safeJitter;
        }

        return 300 + Math.Max(0, retryIndex) * 300 + safeJitter;
    }

    public static int GetHostConnectionLimit(string? host, int globalLimit)
    {
        var clampedGlobal = Math.Max(1, globalLimit);
        if (string.IsNullOrWhiteSpace(host))
            return clampedGlobal;

        if (host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase))
            return Math.Min(clampedGlobal, 8);

        if (host.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("mediafilez.forgecdn.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("forgecdn.net", StringComparison.OrdinalIgnoreCase))
            return Math.Min(clampedGlobal, 16);

        return clampedGlobal;
    }

    private static (string? Official, string? Mirror) SplitCommunityPair(string url)
    {
        if (url.StartsWith(ModrinthCdnPrefix, StringComparison.OrdinalIgnoreCase))
            return (url, McimMirrorPrefix + url[ModrinthCdnPrefix.Length..]);

        if (url.StartsWith(ForgeMediaCdnPrefix, StringComparison.OrdinalIgnoreCase))
            return (url, McimMirrorPrefix + url[ForgeMediaCdnPrefix.Length..]);

        if (url.StartsWith(ForgeCdnPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = url[ForgeCdnPrefix.Length..];
            return (ForgeMediaCdnPrefix + rest, McimMirrorPrefix + rest);
        }

        if (url.StartsWith(McimMirrorPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = url[McimMirrorPrefix.Length..];
            if (rest.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
                return (ModrinthCdnPrefix + rest, url);
            if (rest.StartsWith("files/", StringComparison.OrdinalIgnoreCase))
                return (ForgeMediaCdnPrefix + rest, url);
            return (null, url);
        }

        return (url, null);
    }
}
