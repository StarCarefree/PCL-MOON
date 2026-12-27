using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.Launcher;

public enum McmodDownloadLinkKind
{
    None = 0,
    CurseForge,
    Modrinth,
    Quark,
    Pan123,
    Baidu
}

public sealed record McmodQualifiedLink(McmodDownloadLinkKind Kind, string Label, string Url, string Description = "");

public static class McmodDownloadFilter
{
    private static readonly HashSet<string> Pan123Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "123pan.com", "www.123pan.com",
        "123pan.cn", "www.123pan.cn",
        "123684.com", "www.123684.com",
        "123865.com", "www.123865.com",
        "123912.com", "www.123912.com",
        "123685.com", "www.123685.com",
        "123952.com", "www.123952.com"
    };

    private static readonly HashSet<string> BaiduHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "pan.baidu.com", "yun.baidu.com"
    };

    public static McmodDownloadLinkKind Classify(string? url)
    {
        if (!TryParseSafeHttpUri(url, out var uri)) return McmodDownloadLinkKind.None;

        var httpsUrl = UpgradeToHttps(uri);
        if (McmodCatalog.IsCurseForgeResource(httpsUrl, "modpack")) return McmodDownloadLinkKind.CurseForge;
        if (McmodCatalog.IsModrinthResource(httpsUrl, "modpack")) return McmodDownloadLinkKind.Modrinth;

        if (uri.Host.Equals("pan.quark.cn", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(uri.AbsolutePath, @"^/s/[A-Za-z0-9]+(?:/.*)?$", RegexOptions.CultureInvariant))
            return McmodDownloadLinkKind.Quark;

        if (Pan123Hosts.Contains(uri.Host) &&
            Regex.IsMatch(uri.AbsolutePath, @"^/s/[A-Za-z0-9_-]+(?:\.html)?(?:/.*)?$", RegexOptions.CultureInvariant))
            return McmodDownloadLinkKind.Pan123;

        if (BaiduHosts.Contains(uri.Host))
        {
            if (Regex.IsMatch(uri.AbsolutePath, @"^/s/[A-Za-z0-9_-]+(?:/.*)?$", RegexOptions.CultureInvariant))
                return McmodDownloadLinkKind.Baidu;
            if (uri.AbsolutePath.Equals("/share/init", StringComparison.OrdinalIgnoreCase) &&
                HasQueryParam(uri.Query, "surl"))
                return McmodDownloadLinkKind.Baidu;
        }

        return McmodDownloadLinkKind.None;
    }

    public static bool TryNormalizeQuarkShareUrl(string? url, out string canonicalShareUrl)
    {
        canonicalShareUrl = "";
        if (!TryParseSafeHttpUri(url, out var uri)) return false;
        if (!uri.Host.Equals("pan.quark.cn", StringComparison.OrdinalIgnoreCase)) return false;

        var match = Regex.Match(uri.AbsolutePath, @"^/s/([A-Za-z0-9]+)(?:/.*)?$", RegexOptions.CultureInvariant);
        if (!match.Success) return false;

        var shareId = match.Groups[1].Value;
        var pwd = ExtractQueryParam(uri.Query, "pwd");
        canonicalShareUrl = !string.IsNullOrEmpty(pwd) && pwd.All(char.IsAsciiLetterOrDigit)
            ? $"https://pan.quark.cn/s/{shareId}?pwd={pwd}"
            : $"https://pan.quark.cn/s/{shareId}";
        return QuarkClientLaunch.IsShareUrl(canonicalShareUrl);
    }

    public static bool TryNormalizePan123ShareUrl(string? url, out string canonicalShareUrl)
    {
        canonicalShareUrl = "";
        if (!NetdiskLinkParser.TryParsePan123(url, out var link)) return false;
        canonicalShareUrl = link.CanonicalUrl;
        return true;
    }

    public static bool TryNormalizeBaiduShareUrl(string? url, out string canonicalShareUrl)
    {
        canonicalShareUrl = "";
        if (!NetdiskLinkParser.TryParseBaidu(url, out var link)) return false;
        canonicalShareUrl = link.CanonicalUrl;
        return true;
    }

    public static bool TryNormalizeNetdiskShareUrl(string? url, out McmodDownloadLinkKind kind, out string canonicalShareUrl)
    {
        kind = McmodDownloadLinkKind.None;
        canonicalShareUrl = "";
        if (TryNormalizeQuarkShareUrl(url, out canonicalShareUrl))
        {
            kind = McmodDownloadLinkKind.Quark;
            return true;
        }
        if (TryNormalizePan123ShareUrl(url, out canonicalShareUrl))
        {
            kind = McmodDownloadLinkKind.Pan123;
            return true;
        }
        if (TryNormalizeBaiduShareUrl(url, out canonicalShareUrl))
        {
            kind = McmodDownloadLinkKind.Baidu;
            return true;
        }
        return false;
    }

    public static IReadOnlyList<McmodQualifiedLink> GetQualifiedLinks(McmodPack pack)
    {
        var results = new List<McmodQualifiedLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? rawLabel, string? rawUrl, string? rawDescription = null)
        {
            var kind = Classify(rawUrl);
            if (kind == McmodDownloadLinkKind.None || !TryParseSafeHttpUri(rawUrl, out var uri)) return;

            string normalizedUrl;
            if (kind is McmodDownloadLinkKind.Quark or McmodDownloadLinkKind.Pan123 or McmodDownloadLinkKind.Baidu
                && NetdiskLinkParser.TryParse(rawUrl, out var parsed))
            {
                if (string.IsNullOrEmpty(parsed.Passcode))
                {
                    var extracted = NetdiskLinkParser.ExtractPasscode(rawDescription);
                    if (string.IsNullOrEmpty(extracted))
                        extracted = NetdiskLinkParser.ExtractPasscode(rawLabel);
                    if (!string.IsNullOrEmpty(extracted))
                        parsed = parsed.WithPasscode(extracted);
                }
                normalizedUrl = parsed.CanonicalUrl;
            }
            else
            {
                normalizedUrl = kind switch
                {
                    McmodDownloadLinkKind.Quark when TryNormalizeQuarkShareUrl(rawUrl, out var q) => q,
                    McmodDownloadLinkKind.Pan123 when TryNormalizePan123ShareUrl(rawUrl, out var p) => p,
                    McmodDownloadLinkKind.Baidu when TryNormalizeBaiduShareUrl(rawUrl, out var b) => b,
                    _ => UpgradeToHttps(uri)
                };
            }

            if (!seen.Add(normalizedUrl)) return;

            var label = rawLabel?.Trim() ?? "";
            if (label.Length == 0 ||
                label.Equals(uri.Host, StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                label = DefaultLabel(kind);
            }

            var description = rawDescription?.Trim() ?? "";
            results.Add(new McmodQualifiedLink(kind, label, normalizedUrl, description));
        }

        foreach (var link in pack.Links)
            TryAdd(link.Name, link.Url, link.Description);
        TryAdd("CurseForge", pack.CurseForgeUrl);
        TryAdd("Modrinth", pack.ModrinthUrl);

        return results.OrderBy(l => SortOrder(l.Kind)).ToArray();
    }

    public static bool HasQualifiedDownloadLink(McmodPack pack) => GetQualifiedLinks(pack).Count > 0;

    public static string FormatSourceBadge(IReadOnlyList<McmodQualifiedLink> links)
    {
        var labels = links.Select(l => ShortLabel(l.Kind))
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return labels.Length > 0 ? "MC 百科 · " + string.Join(" / ", labels) : "MC 百科";
    }

    public static bool MatchesFilters(McmodPack detail, string? gameVersion, string? loaderName, int categoryId)
    {
        if (!string.IsNullOrWhiteSpace(gameVersion))
        {
            var gv = gameVersion.Trim();
            if (!detail.MinecraftVersions.Any(v => v.Equals(gv, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(loaderName))
        {
            var ln = loaderName.Trim();
            if (!detail.Loaders.Any(l => l.Equals(ln, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (categoryId > 0)
        {
            var catName = McmodCatalog.ModpackCategories.FirstOrDefault(c => c.Id == categoryId.ToString())?.Name;
            if (!string.IsNullOrEmpty(catName) &&
                !detail.Categories.Any(c => c.Equals(catName, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        return true;
    }

    public static bool TryExtractModpackWikiId(string? text, out int wikiId)
    {
        wikiId = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Any(char.IsWhiteSpace)) return false;
        if (!TryParseSafeHttpUri(trimmed, out var uri)) return false;
        if (!uri.Host.Equals("www.mcmod.cn", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Equals("mcmod.cn", StringComparison.OrdinalIgnoreCase))
            return false;

        var match = Regex.Match(uri.AbsolutePath, @"^/modpack/(\d+)\.html$", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out wikiId) && wikiId > 0;
    }

    private static bool TryParseSafeHttpUri(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || url.Length > 4096) return false;
        var trimmed = url.Trim();
        if (trimmed.Any(char.IsControl)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(parsed.UserInfo)) return false;
        uri = parsed;
        return true;
    }

    private static string UpgradeToHttps(Uri uri) =>
        uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;

    private static bool HasQueryParam(string query, string key) =>
        !string.IsNullOrEmpty(ExtractQueryParam(query, key));

    private static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var span = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = pair[..eq];
            if (!k.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    private static int SortOrder(McmodDownloadLinkKind kind) => kind switch
    {
        McmodDownloadLinkKind.CurseForge => 0,
        McmodDownloadLinkKind.Modrinth => 1,
        McmodDownloadLinkKind.Quark => 2,
        McmodDownloadLinkKind.Pan123 => 3,
        McmodDownloadLinkKind.Baidu => 4,
        _ => 99
    };

    private static string DefaultLabel(McmodDownloadLinkKind kind) => kind switch
    {
        McmodDownloadLinkKind.CurseForge => "CurseForge",
        McmodDownloadLinkKind.Modrinth => "Modrinth",
        McmodDownloadLinkKind.Quark => "夸克网盘",
        McmodDownloadLinkKind.Pan123 => "123 网盘",
        McmodDownloadLinkKind.Baidu => "百度网盘",
        _ => "外部链接"
    };

    private static string ShortLabel(McmodDownloadLinkKind kind) => kind switch
    {
        McmodDownloadLinkKind.CurseForge => "CurseForge",
        McmodDownloadLinkKind.Modrinth => "Modrinth",
        McmodDownloadLinkKind.Quark => "夸克",
        McmodDownloadLinkKind.Pan123 => "123",
        McmodDownloadLinkKind.Baidu => "百度",
        _ => ""
    };
}
