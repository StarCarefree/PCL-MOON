using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;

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

    public static bool TryBuildCurseForgeCdnUrl(string? fileId, string? fileName, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(fileId) || string.IsNullOrWhiteSpace(fileName))
            return false;

        var trimmedId = fileId.Trim();
        if (!long.TryParse(trimmedId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;

        var trimmedName = fileName.Trim();
        if (trimmedName.Contains('/') || trimmedName.Contains('\\'))
            return false;

        url = $"{ForgeMediaCdnPrefix}files/{id / 1000}/{id % 1000}/{Uri.EscapeDataString(trimmedName)}";
        return true;
    }

    public static string NormalizeCurseForgeDownloadUrl(string? rawUrl, string? fileName = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        var trimmed = rawUrl.Trim();
        if (!TrySplitAuthority(trimmed, out var hostStart, out var hostEnd, out var authorityEnd))
            return trimmed;

        var host = trimmed[hostStart..hostEnd];
        if (!IsForgeCdnOrOverwolfHost(host))
            return trimmed;

        var normalizedHost = host.EndsWith("-service.overwolf.wtf", StringComparison.OrdinalIgnoreCase)
            ? string.Concat(host.AsSpan(0, host.Length - "-service.overwolf.wtf".Length), ".forgecdn.net")
            : host;
        if (normalizedHost.Equals("media.forgecdn.net", StringComparison.OrdinalIgnoreCase)
            || normalizedHost.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = "mediafilez.forgecdn.net";
        }

        var url = string.Equals(normalizedHost, host, StringComparison.Ordinal)
            ? trimmed
            : string.Concat(trimmed.AsSpan(0, hostStart), normalizedHost, trimmed.AsSpan(hostEnd));
        var delta = normalizedHost.Length - host.Length;
        authorityEnd += delta;

        if (authorityEnd >= url.Length || url[authorityEnd] != '/')
            return url;

        var trimmedName = fileName?.Trim();
        if (!string.IsNullOrEmpty(trimmedName)
            && url.Length - trimmedName.Length > authorityEnd
            && url.EndsWith("/" + trimmedName, StringComparison.Ordinal))
        {
            return string.Concat(url.AsSpan(0, url.Length - trimmedName.Length),
                Uri.EscapeDataString(trimmedName));
        }

        var suffixIndex = url.IndexOfAny(['?', '#'], authorityEnd);
        var pathPart = suffixIndex >= 0 ? url[..suffixIndex] : url;
        var suffix = suffixIndex >= 0 ? url[suffixIndex..] : string.Empty;

        var lastSlash = pathPart.LastIndexOf('/');
        if (lastSlash < authorityEnd || lastSlash + 1 >= pathPart.Length)
            return url;

        var lastSegment = pathPart[(lastSlash + 1)..];
        string escapedSegment;
        if (!string.IsNullOrEmpty(trimmedName)
            && string.Equals(PercentDecodeSegment(lastSegment), trimmedName, StringComparison.Ordinal))
        {
            escapedSegment = Uri.EscapeDataString(trimmedName);
        }
        else
        {
            escapedSegment = EscapePathSegmentPreservingValidPercent(lastSegment);
        }

        if (string.Equals(escapedSegment, lastSegment, StringComparison.Ordinal))
            return url;

        return string.Concat(pathPart.AsSpan(0, lastSlash + 1), escapedSegment, suffix);
    }

    public static IReadOnlyList<string> BuildCurseForgeDownloadUrls(
        string? downloadUrl,
        string? fileId,
        string? fileName)
    {
        var result = new List<string>(2);
        var normalized = NormalizeCurseForgeDownloadUrl(downloadUrl, fileName);
        if (!string.IsNullOrEmpty(normalized))
            result.Add(normalized);

        if (TryBuildCurseForgeCdnUrl(fileId, fileName, out var canonicalUrl)
            && !ContainsEquivalentUrl(result, canonicalUrl))
        {
            result.Add(canonicalUrl);
        }

        return result;
    }

    public static IReadOnlyList<string> RepairCurseForgeDownloadUrls(
        IEnumerable<string>? existingUrls,
        string? fileId,
        string? fileName)
    {
        var hasCanonical = TryBuildCurseForgeCdnUrl(fileId, fileName, out var canonicalUrl);
        var legacyPrefix = TryBuildLegacyBrokenPrefix(fileId);
        var result = new List<string>();

        if (existingUrls is not null)
        {
            foreach (var raw in existingUrls)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var host = ExtractHost(raw.Trim());
                if (legacyPrefix is not null
                    && IsCurseForgeOrMirrorHost(host)
                    && ExtractPath(raw.Trim()).Contains(legacyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var normalized = NormalizeCurseForgeDownloadUrl(raw, fileName);
                if (!string.IsNullOrEmpty(normalized) && !ContainsEquivalentUrl(result, normalized))
                    result.Add(normalized);
            }
        }

        if (hasCanonical && !ContainsEquivalentUrl(result, canonicalUrl))
            result.Add(canonicalUrl);

        return result;
    }

    public static bool IsKnownMirrorHost(string? host)
        => !string.IsNullOrWhiteSpace(host)
           && (host.Equals("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase)
               || host.Equals("alist.8mi.tech", StringComparison.OrdinalIgnoreCase));

    public static int GetHostConnectionLimit(string? host, int globalLimit)
    {
        var clampedGlobal = Math.Max(1, globalLimit);
        if (string.IsNullOrWhiteSpace(host))
            return clampedGlobal;

        if (host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase))
            return Math.Min(clampedGlobal, 8);

        if (host.Equals("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase))
            return Math.Min(clampedGlobal, 16);

        if (IsForgeCdnHost(host))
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

    private static string? TryBuildLegacyBrokenPrefix(string? fileId)
    {
        if (string.IsNullOrWhiteSpace(fileId))
            return null;

        var trimmedId = fileId.Trim();
        if (trimmedId.Length <= 4)
            return null;
        if (!long.TryParse(trimmedId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return null;

        var high = long.Parse(trimmedId[..4], CultureInfo.InvariantCulture);
        var low = long.Parse(trimmedId[4..], CultureInfo.InvariantCulture);
        if (high == id / 1000 && low == id % 1000)
            return null;
        return $"/files/{high}/{low}/";
    }

    private static bool TrySplitAuthority(string url, out int hostStart, out int hostEnd, out int authorityEnd)
    {
        hostStart = 0;
        hostEnd = 0;
        authorityEnd = 0;

        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return false;

        var authorityStart = schemeEnd + 3;
        var end = url.IndexOfAny(['/', '?', '#'], authorityStart);
        authorityEnd = end >= 0 ? end : url.Length;
        if (authorityEnd <= authorityStart)
            return false;

        var authorityLen = authorityEnd - authorityStart;
        var atOffset = url.LastIndexOf('@', authorityEnd - 1, authorityLen);
        hostStart = atOffset >= 0 ? atOffset + 1 : authorityStart;

        var colonOffset = url.IndexOf(':', hostStart, authorityEnd - hostStart);
        hostEnd = colonOffset >= 0 ? colonOffset : authorityEnd;
        return hostEnd > hostStart;
    }

    private static string ExtractHost(string url)
        => TrySplitAuthority(url, out var hostStart, out var hostEnd, out _)
            ? url[hostStart..hostEnd]
            : string.Empty;

    private static string ExtractPath(string url)
    {
        if (!TrySplitAuthority(url, out _, out _, out var authorityEnd))
            return url;

        if (authorityEnd >= url.Length || url[authorityEnd] != '/')
            return "/";

        var suffixIndex = url.IndexOfAny(['?', '#'], authorityEnd);
        return suffixIndex >= 0 ? url[authorityEnd..suffixIndex] : url[authorityEnd..];
    }

    private static bool IsForgeCdnHost(string host)
        => host.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase)
           || host.Equals("mediafilez.forgecdn.net", StringComparison.OrdinalIgnoreCase)
           || host.Equals("media.forgecdn.net", StringComparison.OrdinalIgnoreCase)
           || host.Equals("forgecdn.net", StringComparison.OrdinalIgnoreCase);

    private static bool IsForgeCdnOrOverwolfHost(string host)
        => IsForgeCdnHost(host) || host.EndsWith("-service.overwolf.wtf", StringComparison.OrdinalIgnoreCase);

    private static bool IsCurseForgeOrMirrorHost(string host)
        => IsForgeCdnHost(host) || host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase);

    private static string PercentDecodeSegment(string segment)
    {
        if (!segment.Contains('%'))
            return segment;

        var bytes = new List<byte>(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '%' && i + 2 < segment.Length && IsHexDigit(segment[i + 1]) && IsHexDigit(segment[i + 2]))
            {
                bytes.Add((byte)((HexValue(segment[i + 1]) << 4) | HexValue(segment[i + 2])));
                i += 2;
            }
            else if (c < 128)
            {
                bytes.Add((byte)c);
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes([c]));
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static string EscapePathSegmentPreservingValidPercent(string segment)
    {
        // 保留已合法的 %XX，同时把孤立 '%'、空格、'+'、'[]' 等 S3/CloudFront 敏感字符编码。
        var sb = new StringBuilder(segment.Length + 8);
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '%')
            {
                if (i + 2 < segment.Length && IsHexDigit(segment[i + 1]) && IsHexDigit(segment[i + 2]))
                {
                    sb.Append(segment, i, 3);
                    i += 2;
                }
                else
                {
                    sb.Append("%25");
                }
            }
            else if (c == '+' )
            {
                // Amazon S3 要求路径段中的字面量 '+' 编码为 %2B，不能误转为 %20。
                sb.Append("%2B");
            }
            else if (c is ' ' or '[' or ']' or '(' or ')' or '#' or '?')
            {
                sb.Append(Uri.EscapeDataString(c.ToString()));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static int HexValue(char c)
        => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            _ => c - 'A' + 10
        };

    private static bool ContainsEquivalentUrl(List<string> urls, string candidate)
    {
        for (var i = 0; i < urls.Count; i++)
        {
            if (AreEquivalentDownloadUrls(urls[i], candidate))
                return true;
        }

        return false;
    }

    private static bool AreEquivalentDownloadUrls(string a, string b)
    {
        if (a.Length != b.Length)
            return false;

        for (var i = 0; i < a.Length; i++)
        {
            var ca = a[i];
            var cb = b[i];
            if (ca == cb)
                continue;

            if (IsInsidePercentEncoding(a, i) && IsInsidePercentEncoding(b, i)
                && char.ToUpperInvariant(ca) == char.ToUpperInvariant(cb))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsInsidePercentEncoding(string value, int index)
    {
        if (index >= 1 && value[index - 1] == '%' && index + 1 < value.Length
            && IsHexDigit(value[index]) && IsHexDigit(value[index + 1]))
        {
            return true;
        }

        return index >= 2 && value[index - 2] == '%'
               && IsHexDigit(value[index - 1]) && IsHexDigit(value[index]);
    }

    private static bool IsHexDigit(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
