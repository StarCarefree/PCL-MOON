using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.Launcher;

public static class NetdiskLinkParser
{
    private static readonly HashSet<string> Pan123Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "123pan.com", "www.123pan.com",
        "123pan.cn", "www.123pan.cn",
        "123684.com", "www.123684.com",
        "123865.com", "www.123865.com",
        "123912.com", "www.123912.com",
        "123685.com", "www.123685.com",
        "123952.com", "www.123952.com",
        "123846.com", "www.123846.com",
        "123592.com", "www.123592.com"
    };

    private static readonly HashSet<string> BaiduHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "pan.baidu.com", "yun.baidu.com"
    };

    private static readonly string[] CodeKeys = ["pwd", "pass", "passcode", "password"];

    private static readonly Regex EscapedSchemeRegex = new(@"^(https?)\\://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UrlExtractRegex = new(@"https?\\?://[^\s<>""'，。；！、【】《》「」“”‘’\u3000\u200b]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingPunctRegex = new(@"[。，,；;！!)）\]】}》""'\u3000]+$", RegexOptions.CultureInvariant);
    private static readonly Regex PasscodeLabelRegex = new(
        @"(?:提取码|访问码|密码|口令|(?<![A-Za-z0-9_])pwd)\s*(?:为|是)?\s*[:：=]?\s*[【\[(（]?\s*([A-Za-z0-9]{4})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BareHostRegex = new(
        @"(?<![A-Za-z0-9./_@%-])(?:pan\.quark\.cn|(?:pan|yun)\.baidu\.com|(?:www\.)?(?:123pan\.(?:com|cn)|123(?:684|865|912|685|952|846|592)\.com))/[^\s<>""'，。；！、【】《》「」“”‘’\u3000\u200b]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsPan123Host(string? host) => !string.IsNullOrWhiteSpace(host) && Pan123Hosts.Contains(host);
    public static bool IsBaiduHost(string? host) => !string.IsNullOrWhiteSpace(host) && BaiduHosts.Contains(host);
    public static bool IsQuarkHost(string? host) => string.Equals(host, "pan.quark.cn", StringComparison.OrdinalIgnoreCase);

    public static bool TryParse(string? text, out NetdiskShareLink link)
    {
        link = null!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return false;
        var cleaned = CleanText(text);
        var trimmed = cleaned.Trim();

        if (TryParseSingleUrl(trimmed, out var direct))
        {
            link = direct;
            return true;
        }

        var urlMatches = UrlExtractRegex.Matches(cleaned)
            .Cast<Match>()
            .Concat(BareHostRegex.Matches(cleaned).Cast<Match>())
            .OrderBy(m => m.Index)
            .ToList();

        var seenEnd = -1;
        foreach (var match in urlMatches)
        {
            if (match.Index < seenEnd) continue;
            seenEnd = match.Index + match.Length;
            var candidate = TrailingPunctRegex.Replace(match.Value, "");
            var cjk = Regex.Match(candidate, @"[\u3400-\u9fff]");
            if (cjk.Success && cjk.Index < candidate.Length)
                candidate = TrailingPunctRegex.Replace(candidate[..cjk.Index], "");

            if (!TryParseSingleUrl(candidate, out var parsed)) continue;
            if (string.IsNullOrEmpty(parsed.Passcode))
            {
                var extracted = ExtractPasscode(cleaned);
                if (!string.IsNullOrEmpty(extracted))
                    parsed = parsed.WithPasscode(extracted);
            }
            link = parsed;
            return true;
        }

        return false;
    }

    public static bool TryParseQuark(string? url, out NetdiskShareLink link)
    {
        link = null!;
        if (!TryNormalizeHttpUri(url, out var uri) || !IsQuarkHost(uri.Host)) return false;
        var id = ExtractPathId(uri, @"^/s/([A-Za-z0-9]+)(?:/|$)");
        if (string.IsNullOrEmpty(id)) return false;
        var pwd = ExtractEmbeddedPasscode(uri);
        var canonical = string.IsNullOrEmpty(pwd)
            ? $"https://pan.quark.cn/s/{id}"
            : $"https://pan.quark.cn/s/{id}?pwd={pwd}";
        link = new NetdiskShareLink(NetdiskProviderKind.Quark, canonical, id, pwd);
        return true;
    }

    public static bool TryParsePan123(string? url, out NetdiskShareLink link)
    {
        link = null!;
        if (!TryNormalizeHttpUri(url, out var uri) || !IsPan123Host(uri.Host)) return false;
        var id = ExtractPathId(uri, @"^/(?:s|123pan)/([A-Za-z0-9_-]+?)(?:\.html)?(?:/|$)")
                 ?? ExtractQueryId(uri, "sk");
        if (string.IsNullOrEmpty(id)) return false;
        var pwd = ExtractEmbeddedPasscode(uri);
        var canonical = string.IsNullOrEmpty(pwd)
            ? $"https://www.123pan.com/s/{id}"
            : $"https://www.123pan.com/s/{id}?pwd={pwd}";
        link = new NetdiskShareLink(NetdiskProviderKind.Pan123, canonical, id, pwd);
        return true;
    }

    public static bool TryParseBaidu(string? url, out NetdiskShareLink link)
    {
        link = null!;
        if (!TryNormalizeHttpUri(url, out var uri) || !IsBaiduHost(uri.Host)) return false;
        var surl = ExtractQueryId(uri, "surl");
        string? shortId;
        if (!string.IsNullOrEmpty(surl))
        {
            shortId = surl;
        }
        else
        {
            // 百度 /s/ 路径首字符通常为 '1'，API shorturl/surl 需剥离该前缀。
            shortId = ExtractPathId(uri, @"^/s/[A-Za-z0-9_-]([A-Za-z0-9_-]+)(?:/|$)");
        }
        if (string.IsNullOrEmpty(shortId)) return false;
        var pwd = ExtractEmbeddedPasscode(uri);
        var canonical = string.IsNullOrEmpty(pwd)
            ? $"https://pan.baidu.com/s/1{shortId}"
            : $"https://pan.baidu.com/s/1{shortId}?pwd={pwd}";
        link = new NetdiskShareLink(NetdiskProviderKind.Baidu, canonical, shortId, pwd);
        return true;
    }

    public static string ExtractPasscode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var match = PasscodeLabelRegex.Match(text);
        if (!match.Success) return "";
        var value = match.Groups[1].Value;
        return IsValidPasscodeToken(value) ? value : "";
    }

    public static bool IsSafeHttpUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || url.Length > 4096) return false;
        var trimmed = url.Trim();
        if (trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https") || string.IsNullOrEmpty(parsed.Host) || parsed.UserInfo.Length != 0)
            return false;
        uri = parsed;
        return true;
    }

    public static bool IsSafeEntryName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not ("." or "..")
        && !name.EndsWith('.')
        && !name.EndsWith(' ')
        && !name.Any(char.IsControl)
        && name.IndexOfAny("/\\:<>\"|?*".ToCharArray()) < 0;

    public static string[] ValidateDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Trim() == "/") return [];
        var normalized = path.Trim().Trim('/');
        if (normalized.Length == 0) return [];
        if (normalized.Length > 4096) throw new System.IO.InvalidDataException("目录路径过长。");
        var parts = normalized.Split('/');
        if (parts.Length > 99 || parts.Any(p => !IsSafeEntryName(p)))
            throw new System.IO.InvalidDataException("目录路径无效。");
        return parts;
    }

    private static bool TryParseSingleUrl(string? raw, out NetdiskShareLink link)
    {
        link = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return TryParseQuark(raw, out link)
               || TryParsePan123(raw, out link)
               || TryParseBaidu(raw, out link);
    }

    private static string CleanText(string text) =>
        text.Replace("\u200b", "").Replace("\ufeff", "").Replace("\u00a0", " ");

    private static bool TryNormalizeHttpUri(string? raw, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var value = CleanText(raw).Trim();
        value = EscapedSchemeRegex.Replace(value, "$1://");
        if (value.Length == 0 || value.Length > 4096 || value.Any(char.IsControl) || value.Any(char.IsWhiteSpace))
            return false;
        if (!Regex.IsMatch(value, @"^[A-Za-z][A-Za-z0-9+.-]*://", RegexOptions.CultureInvariant))
            value = "https://" + value;
        if (Regex.IsMatch(value, @"%(?![0-9a-fA-F]{2})", RegexOptions.CultureInvariant))
            return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https") || string.IsNullOrEmpty(parsed.Host) || parsed.UserInfo.Length != 0)
            return false;
        uri = parsed;
        return true;
    }

    private static IEnumerable<Uri> GetUriParts(Uri uri)
    {
        yield return uri;
        var frag = uri.Fragment.TrimStart('#');
        if (frag.Length == 0) yield break;
        var synthetic = frag.StartsWith('/') || frag.StartsWith('?')
            ? "https://placeholder.local" + frag
            : "https://placeholder.local/?" + frag;
        if (Uri.TryCreate(synthetic, UriKind.Absolute, out var parsed))
            yield return parsed;
    }

    private static string? ExtractPathId(Uri uri, string pattern)
    {
        var regex = new Regex(pattern, RegexOptions.CultureInvariant);
        foreach (var part in GetUriParts(uri))
        {
            var match = regex.Match(part.AbsolutePath);
            if (match.Success && match.Groups[1].Value.Length > 0)
                return match.Groups[1].Value;
        }
        return null;
    }

    private static string? ExtractQueryId(Uri uri, string key)
    {
        foreach (var part in GetUriParts(uri))
        {
            var val = ExtractQueryParam(part.Query, key);
            if (!string.IsNullOrEmpty(val) && Regex.IsMatch(val, @"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant))
                return val;
        }
        return null;
    }

    private static string ExtractEmbeddedPasscode(Uri uri)
    {
        foreach (var part in GetUriParts(uri))
        {
            var query = part.Query;
            foreach (var key in CodeKeys)
            {
                var value = ExtractQueryParam(query, key)?.Trim();
                if (!string.IsNullOrEmpty(value) && IsValidPasscodeToken(value))
                    return value;
            }
            var accessCode = ExtractQueryParam(query, "accesscode")?.Trim();
            if (!string.IsNullOrEmpty(accessCode) && IsValidPasscodeToken(accessCode))
                return accessCode;
        }
        var rawFrag = uri.Fragment.TrimStart('#').Trim();
        return rawFrag.Length == 4 && IsValidPasscodeToken(rawFrag) ? rawFrag : "";
    }

    private static bool IsValidPasscodeToken(string value) =>
        Regex.IsMatch(value, @"^[A-Za-z0-9]{4}$", RegexOptions.CultureInvariant)
        && !value.Equals("http", StringComparison.OrdinalIgnoreCase);

    internal static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var span = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = pair[..eq];
            if (!k.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            try { return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')); }
            catch (UriFormatException) { return null; }
        }
        return null;
    }
}
