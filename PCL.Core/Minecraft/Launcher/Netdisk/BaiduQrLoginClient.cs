using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.Launcher;

public enum BaiduQrPollState
{
    Waiting = 0,
    Scanned,
    Confirmed,
    Expired
}

public sealed class BaiduQrSession
{
    public string ImageUrl { get; }
    public string Sign { get; }
    public string Gid { get; }

    public BaiduQrSession(string imageUrl, string sign, string gid)
    {
        ImageUrl = imageUrl ?? "";
        Sign = sign ?? "";
        Gid = gid ?? "";
    }

    public override string ToString() => "BaiduQrSession";
}

public sealed class BaiduQrPollResult
{
    public BaiduQrPollState State { get; }
    internal string TempToken { get; }

    public BaiduQrPollResult(BaiduQrPollState state, string tempToken = "")
    {
        State = state;
        TempToken = tempToken ?? "";
    }

    public override string ToString() => State.ToString();
}

public sealed class BaiduQrLoginClient
{
    private const string WebUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
    private const int MaxCookieBytes = 32768;
    private static readonly Regex CookieNameRegex = new(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly string _passportBaseUri;
    private readonly string _panBaseUri;

    public BaiduQrLoginClient(
        HttpClient http,
        string passportBaseUri = "https://passport.baidu.com",
        string panBaseUri = "https://pan.baidu.com")
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _passportBaseUri = passportBaseUri.TrimEnd('/');
        _panBaseUri = panBaseUri.TrimEnd('/');
    }

    public static bool IsTrustedQrImageUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
               && uri.Host.Equals("passport.baidu.com", StringComparison.OrdinalIgnoreCase)
               && uri.UserInfo.Length == 0
               && uri.AbsolutePath.Equals("/v2/api/qrcode", StringComparison.Ordinal);
    }

    public static bool TryExtractBduss(string? rawCookie, out string bduss)
    {
        bduss = "";
        var pairs = ParseCookiePairs(rawCookie);
        if (pairs.TryGetValue("BDUSS", out var value) && !string.IsNullOrWhiteSpace(value))
        {
            bduss = value;
            return true;
        }
        return false;
    }

    public static Dictionary<string, string> ParseCookiePairs(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return result;
        var clean = raw.Trim();
        if (clean.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            clean = clean[7..].Trim();
        foreach (var part in clean.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var sep = part.IndexOf('=');
            if (sep <= 0) continue;
            var name = part[..sep].Trim();
            var value = part[(sep + 1)..].Trim();
            if (name.Length == 0 || value.Length == 0) continue;
            result.TryAdd(name, value);
        }
        return result;
    }

    public static string ValidateAndNormalizeCookie(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "请粘贴百度网盘 Cookie。");
        var clean = raw.Trim();
        if (clean.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            clean = clean[7..].Trim();
        if (clean.Length > MaxCookieBytes || clean.Any(c => char.IsControl(c)))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "Cookie 格式无效或长度超出限制。");

        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in clean.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0) continue;
            var sep = trimmed.IndexOf('=');
            if (sep <= 0) continue;
            var name = trimmed[..sep].Trim();
            var value = trimmed[(sep + 1)..].Trim();
            if (!CookieNameRegex.IsMatch(name))
                throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "Cookie 名称格式无效。");
            if (value.Length > 0)
                pairs[name] = value;
        }
        if (!pairs.TryGetValue("BDUSS", out var bduss) || string.IsNullOrWhiteSpace(bduss))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "Cookie 中缺少非空的 BDUSS 字段。");
        return string.Join("; ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    public async Task<BaiduQrSession> StartQrAsync(CancellationToken token)
    {
        var gid = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var tt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"{_passportBaseUri}/v2/api/getqrcode?lp=pc&qrloginfrom=pc&gid={Uri.EscapeDataString(gid)}&apiver=v3&tt={tt}&tpl=netdisk";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", WebUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", _panBaseUri + "/");
        using var resp = await _http.SendAsync(req, token).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.NetworkError, "获取百度登录二维码失败。", (int)resp.StatusCode);

        using var doc = ParseJsonOrJsonp(text);
        var root = doc.RootElement;
        if (GetInt(root, "errno", -1) != 0)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度返回获取二维码异常。", GetInt(root, "errno", -1));

        var img = GetString(root, "imgurl");
        var sign = GetString(root, "sign");
        if (string.IsNullOrEmpty(img) || string.IsNullOrEmpty(sign))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度未返回有效的二维码信息。");
        if (img.StartsWith("//", StringComparison.Ordinal))
            img = "https:" + img;
        else if (!img.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            img = "https://" + img.TrimStart('/');

        return new BaiduQrSession(img, sign, gid);
    }

    public async Task<BaiduQrPollResult> PollQrAsync(BaiduQrSession qr, CancellationToken token)
    {
        if (qr is null || string.IsNullOrEmpty(qr.Sign))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "二维码会话无效。");

        var tt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"{_passportBaseUri}/channel/unicast?channel_id={Uri.EscapeDataString(qr.Sign)}&tpl=netdisk&apiver=v3&tt={tt}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", WebUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", _panBaseUri + "/");
        using var resp = await _http.SendAsync(req, token).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.NetworkError, "轮询百度二维码状态失败。", (int)resp.StatusCode);

        using var doc = ParseJsonOrJsonp(text);
        var root = doc.RootElement;
        var errno = GetInt(root, "errno", -1);
        if (errno == 1) return new BaiduQrPollResult(BaiduQrPollState.Waiting);
        if (errno == 2) return new BaiduQrPollResult(BaiduQrPollState.Expired);
        if (errno != 0) return new BaiduQrPollResult(BaiduQrPollState.Waiting);

        var channelV = GetString(root, "channel_v");
        if (string.IsNullOrWhiteSpace(channelV))
            return new BaiduQrPollResult(BaiduQrPollState.Waiting);

        using var innerDoc = ParseJsonOrJsonp(channelV);
        var inner = innerDoc.RootElement;
        var status = GetInt(inner, "status", -1);
        if (status == 1) return new BaiduQrPollResult(BaiduQrPollState.Scanned);
        if (status == 0)
        {
            var tempToken = GetString(inner, "v");
            return string.IsNullOrEmpty(tempToken)
                ? new BaiduQrPollResult(BaiduQrPollState.Expired)
                : new BaiduQrPollResult(BaiduQrPollState.Confirmed, tempToken);
        }
        return new BaiduQrPollResult(BaiduQrPollState.Expired);
    }

    public Task<BaiduSession> ExchangeQrResultAsync(
        BaiduQrPollResult pollResult,
        string deviceId,
        CancellationToken token,
        HttpMessageHandler? innerHandler = null)
    {
        if (pollResult is null || pollResult.State != BaiduQrPollState.Confirmed || string.IsNullOrWhiteSpace(pollResult.TempToken))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "百度扫码尚未确认或已过期。");
        return ExchangeQrTokenAsync(pollResult.TempToken, deviceId, token, innerHandler);
    }

    public async Task<BaiduSession> ExchangeQrTokenAsync(
        string tempToken,
        string deviceId,
        CancellationToken token,
        HttpMessageHandler? innerHandler = null)
    {
        if (string.IsNullOrWhiteSpace(tempToken))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "百度扫码确认凭证无效。");

        var cookieJar = new CookieContainer();
        using var ownedHandler = innerHandler is null
            ? new HttpClientHandler { CookieContainer = cookieJar, AllowAutoRedirect = true, UseCookies = true }
            : null;
        using var ownedClient = ownedHandler is not null
            ? new HttpClient(ownedHandler) { Timeout = TimeSpan.FromSeconds(20) }
            : null;
        var client = ownedClient ?? _http;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nowSec = nowMs / 1000;
        var exchangeUrl = $"{_passportBaseUri}/v3/login/main/qrbdusslogin?v={nowMs}&bduss={Uri.EscapeDataString(tempToken)}&u={Uri.EscapeDataString(_panBaseUri + "/disk/main")}&loginVersion=v4&tpl=netdisk&apiver=v3&tt={nowMs}&alg=v1&time={nowSec}";

        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using (var req = new HttpRequestMessage(HttpMethod.Get, exchangeUrl))
        {
            req.Headers.TryAddWithoutValidation("User-Agent", WebUserAgent);
            req.Headers.TryAddWithoutValidation("Referer", _panBaseUri + "/");
            using var resp = await client.SendAsync(req, token).ConfigureAwait(false);
            CollectSetCookies(resp, collected);
            var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            TryMergeBodyBduss(body, collected);
        }

        if (ownedHandler is not null)
            MergeContainerCookies(cookieJar, _passportBaseUri, _panBaseUri, collected);

        // 访问网盘主页以补齐 STOKEN 等域 Cookie。
        try
        {
            var mainReq = new HttpRequestMessage(HttpMethod.Get, _panBaseUri + "/disk/main");
            mainReq.Headers.TryAddWithoutValidation("User-Agent", WebUserAgent);
            mainReq.Headers.TryAddWithoutValidation("Referer", _panBaseUri + "/");
            if (ownedHandler is null && collected.Count > 0)
                mainReq.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", collected.Select(kv => $"{kv.Key}={kv.Value}")));
            using (mainReq)
            using (var mainResp = await client.SendAsync(mainReq, token).ConfigureAwait(false))
            {
                CollectSetCookies(mainResp, collected);
            }
            if (ownedHandler is not null)
                MergeContainerCookies(cookieJar, _passportBaseUri, _panBaseUri, collected);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { }

        var rawHeader = string.Join("; ", collected.Select(kv => $"{kv.Key}={kv.Value}"));
        var normalized = ValidateAndNormalizeCookie(rawHeader);
        return new BaiduSession(normalized, deviceId);
    }

    private static void CollectSetCookies(HttpResponseMessage resp, Dictionary<string, string> target)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var headers)) return;
        foreach (var header in headers)
        {
            var first = header.Split(';', 2)[0];
            var sep = first.IndexOf('=');
            if (sep <= 0) continue;
            var name = first[..sep].Trim();
            var value = first[(sep + 1)..].Trim();
            if (name.Length > 0 && value.Length > 0)
                target[name] = value;
        }
    }

    private static void MergeContainerCookies(CookieContainer jar, string passportBase, string panBase, Dictionary<string, string> target)
    {
        foreach (var uriText in new[] { passportBase, panBase })
        {
            if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri)) continue;
            foreach (Cookie cookie in jar.GetCookies(uri))
            {
                if (!string.IsNullOrEmpty(cookie.Name) && !string.IsNullOrEmpty(cookie.Value))
                    target[cookie.Name] = cookie.Value;
            }
        }
    }

    private static void TryMergeBodyBduss(string text, Dictionary<string, string> target)
    {
        try
        {
            using var doc = ParseJsonOrJsonp(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out _) && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                root = data;
            if (root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            {
                var b = GetString(user, "bduss");
                if (!string.IsNullOrEmpty(b)) target.TryAdd("BDUSS", b);
                var s = GetString(user, "stokenList");
                if (!string.IsNullOrEmpty(s))
                {
                    var stokenMatch = Regex.Match(s, @"netdisk#([^""&\s]+)", RegexOptions.IgnoreCase);
                    if (stokenMatch.Success) target.TryAdd("STOKEN", stokenMatch.Groups[1].Value);
                }
            }
        }
        catch { }
    }

    private static JsonDocument ParseJsonOrJsonp(string raw)
    {
        var text = (raw ?? "").Trim();
        if (!text.StartsWith('{'))
        {
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
                text = text[start..(end + 1)];
        }
        try { return JsonDocument.Parse(text); }
        catch (JsonException)
        {
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度登录接口响应格式无效。");
        }
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var node)) return "";
        return node.ValueKind switch
        {
            JsonValueKind.String => node.GetString() ?? "",
            JsonValueKind.Number => node.GetRawText(),
            _ => ""
        };
    }

    private static int GetInt(JsonElement obj, string name, int fallback = 0)
    {
        var s = GetString(obj, name);
        return int.TryParse(s, out var v) ? v : fallback;
    }
}
