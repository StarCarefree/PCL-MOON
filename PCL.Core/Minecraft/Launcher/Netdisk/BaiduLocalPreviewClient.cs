using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.Launcher;

public sealed class BaiduResolvedLink
{
    public string Url { get; }
    public bool IsPreview { get; }
    public string Profile { get; }

    public BaiduResolvedLink(string url, bool isPreview, string? profile = null)
    {
        Url = url ?? "";
        IsPreview = isPreview;
        Profile = string.IsNullOrWhiteSpace(profile) ? (isPreview ? "baidu_preview" : "baidu") : profile;
    }

    public override string ToString() => Profile;
}

public sealed class BaiduLocalPreviewClient
{
    public const string ClientVersion = "13.15.4";
    public const string DefaultAppId = "250528";
    public const string DefaultModel = "PCL-MOON";
    public const string DefaultOsVersion = "13";
    public const string DefaultUserAgent =
        "netdisk;13.15.4;PCL-MOON;android-android;13;JSbridge4.4.0;jointBridge;1.1.0;";
    private const string SapiSignKey = "0c2d71b9d3aee3947c59a7480df05e85";
    private const int MaxJsonBytes = 2 * 1024 * 1024;
    private static readonly string[] AllowedDomains = ["baidu.com", "baidupcs.com", "baidubce.com"];
    private static readonly Regex NumericIdRegex = new(@"^\d{1,32}$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly string _passportBaseUri;
    private readonly string _panBaseUri;
    private readonly string _pcsBaseUri;

    public BaiduLocalPreviewClient(
        HttpClient http,
        string passportBaseUri = "https://passport.baidu.com",
        string panBaseUri = "https://pan.baidu.com",
        string pcsBaseUri = "https://d.pcs.baidu.com")
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _passportBaseUri = passportBaseUri.TrimEnd('/');
        _panBaseUri = panBaseUri.TrimEnd('/');
        _pcsBaseUri = pcsBaseUri.TrimEnd('/');
    }

    public static bool IsAllowedDownloadUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192) return false;
        if (value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;
        var host = uri.Host.ToLowerInvariant();
        return AllowedDomains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));
    }

    public static byte[] Rc4Transform(byte[] key, byte[] input)
    {
        if (key.Length == 0) throw new ArgumentException("RC4 key must not be empty.", nameof(key));
        var s = new byte[256];
        for (var i = 0; i < 256; i++) s[i] = (byte)i;
        var j = 0;
        for (var i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var output = new byte[input.Length];
        var x = 0;
        var y = 0;
        for (var k = 0; k < input.Length; k++)
        {
            x = (x + 1) & 255;
            y = (y + s[x]) & 255;
            (s[x], s[y]) = (s[y], s[x]);
            output[k] = (byte)(input[k] ^ s[(s[x] + s[y]) & 255]);
        }
        CryptographicOperations.ZeroMemory(s);
        return output;
    }

    public static string BuildSortedForm(IDictionary<string, string> parameters)
    {
        return string.Join("&",
            parameters.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => FormEncode(kv.Key) + "=" + FormEncode(kv.Value)));
    }

    private static string FormEncode(string value) =>
        Uri.EscapeDataString(value ?? "").Replace("%20", "+", StringComparison.Ordinal).Replace("%7E", "~", StringComparison.Ordinal);

    private static string Md5Hex(string text) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Sha1Hex(string text) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public async Task<BaiduResolvedLink> ResolveAsync(
        string cookie,
        string deviceId,
        string remotePath,
        string fileId,
        string appId = DefaultAppId,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(cookie) || cookie.Length > 32768 || cookie.Any(char.IsControl))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "百度登录信息无效。");
        if (!BaiduQrLoginClient.TryExtractBduss(cookie, out var bduss))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "请先登录百度网盘。");
        if (!BaiduSession.IsValidDeviceId(deviceId))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度客户端设备标识无效。");

        var effectiveAppId = string.IsNullOrWhiteSpace(appId) ? DefaultAppId : appId;
        var hasNumericId = NumericIdRegex.IsMatch(fileId ?? "");
        if (!NumericIdRegex.IsMatch(effectiveAppId) || (!(remotePath ?? "").StartsWith('/') && !hasNumericId))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度文件标识无效。");

        var baseParams = BuildBaseParams(bduss, deviceId, effectiveAppId);
        var channel = $"android_{DefaultOsVersion}_{DefaultModel}_bd-netdisk_1";

        if ((remotePath ?? "").StartsWith('/'))
        {
            var vip = "";
            try
            {
                var uinfoQuery = new Dictionary<string, string>(baseParams, StringComparer.Ordinal)
                {
                    ["method"] = "uinfo"
                };
                using var member = await RequestJsonAsync(
                    _panBaseUri + "/rest/2.0/xpan/nas",
                    cookie,
                    uinfoQuery,
                    null,
                    DefaultUserAgent,
                    false,
                    token).ConfigureAwait(false);
                var vt = GetString(member.RootElement, "vip_type");
                if (vt is "0" or "1" or "2") vip = vt;
            }
            catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired) { throw; }
            catch (OperationCanceledException) { throw; }
            catch { }

            // 第 1 层：本地预览会话（getuinfo -> report/user -> RC4 -> locatedownload use=1）
            try
            {
                var extra = await ActivatePreviewAsync(cookie, bduss, deviceId, baseParams, channel, vip, token).ConfigureAwait(false);
                var previewUrl = await LocateDownloadAsync(cookie, baseParams, remotePath!, extra, token).ConfigureAwait(false);
                return new BaiduResolvedLink(previewUrl, isPreview: true, profile: "baidu_preview");
            }
            catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired) { throw; }
            catch (OperationCanceledException) { throw; }
            catch { }

            // 第 2 层：官方普通 locatedownload 回退
            try
            {
                var extra = new Dictionary<string, string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(vip)) extra["vip"] = vip;
                var normalUrl = await LocateDownloadAsync(cookie, baseParams, remotePath!, extra, token).ConfigureAwait(false);
                return new BaiduResolvedLink(normalUrl, isPreview: false, profile: "baidu");
            }
            catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired) { throw; }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (!hasNumericId) throw;
            }
        }

        // 第 3 层：filemetas?dlink=1 回退
        var metaQuery = new Dictionary<string, string>(baseParams, StringComparer.Ordinal)
        {
            ["dlink"] = "1",
            ["fsids"] = JsonSerializer.Serialize(new[] { fileId })
        };
        using var metaDoc = await RequestJsonAsync(
            _panBaseUri + "/api/filemetas",
            cookie,
            metaQuery,
            null,
            DefaultUserAgent,
            false,
            token).ConfigureAwait(false);
        var dlink = ExtractDlink(metaDoc.RootElement, fileId!);
        if (!IsAllowedDownloadUrl(dlink))
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度未返回可用下载链接。");
        return new BaiduResolvedLink(dlink!, isPreview: false, profile: "baidu");
    }

    private async Task<Dictionary<string, string>> ActivatePreviewAsync(
        string cookie,
        string bduss,
        string deviceId,
        Dictionary<string, string> baseParams,
        string channel,
        string vip,
        CancellationToken token)
    {
        var identityForm = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bduss"] = bduss,
            ["client"] = "android",
            ["tpl"] = "netdisk",
            ["appid"] = "1",
            ["app_version"] = ClientVersion,
            ["sdk_version"] = "9.0.0.0.3",
            ["sdkversion"] = "9.0.0.0.3",
            ["clientid"] = deviceId,
            ["cuid"] = deviceId
        };
        identityForm["sig"] = Md5Hex(BuildSortedForm(identityForm) + "&sign_key=" + SapiSignKey);

        string uid;
        using (var idDoc = await RequestJsonAsync(
                   _passportBaseUri + "/v2/sapi/center/getuinfo",
                   cookie,
                   null,
                   identityForm,
                   "tpl:netdisk;android_sapi_v9.0.0.0.3",
                   false,
                   token).ConfigureAwait(false))
        {
            uid = GetString(idDoc.RootElement, "uid");
            if (string.IsNullOrEmpty(uid)) uid = GetString(idDoc.RootElement, "userid");
            if (!NumericIdRegex.IsMatch(uid))
                throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度预览会话暂不可用。");
        }

        var reportQuery = new Dictionary<string, string>(baseParams, StringComparer.Ordinal)
        {
            ["channel"] = channel,
            ["action"] = "ANDROID_ACTIVE_FRONTDESK",
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        };
        if (!string.IsNullOrEmpty(vip)) reportQuery["vip"] = vip;

        string encoded;
        using (var actDoc = await RequestJsonAsync(
                   _panBaseUri + "/api/report/user",
                   cookie,
                   reportQuery,
                   null,
                   DefaultUserAgent,
                   false,
                   token).ConfigureAwait(false))
        {
            encoded = GetString(actDoc.RootElement, "uinfo");
            if (string.IsNullOrEmpty(encoded) || encoded.Length > 4096)
                throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度预览会话暂不可用。");
        }

        var keyBytes = Encoding.UTF8.GetBytes(uid);
        byte[] cipherBytes;
        try { cipherBytes = Convert.FromBase64String(encoded); }
        catch (FormatException)
        {
            CryptographicOperations.ZeroMemory(keyBytes);
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度预览凭证格式无效。");
        }

        var plainBytes = Rc4Transform(keyBytes, cipherBytes);
        try
        {
            var secret = Encoding.UTF8.GetString(plainBytes);
            if (string.IsNullOrEmpty(secret))
                throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度预览会话暂不可用。");
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var bdussSha1 = Sha1Hex(bduss);
            var rand = Sha1Hex(bdussSha1 + uid + secret + stamp + deviceId);
            var result = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["devuid"] = deviceId,
                ["cuid"] = deviceId,
                ["freeisp"] = "0",
                ["queryfree"] = "2",
                ["apn_id"] = "0_0",
                ["channel"] = channel,
                ["time"] = stamp,
                ["rand"] = rand,
                ["use"] = "1"
            };
            if (!string.IsNullOrEmpty(vip)) result["vip"] = vip;
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
            CryptographicOperations.ZeroMemory(cipherBytes);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private async Task<string> LocateDownloadAsync(
        string cookie,
        Dictionary<string, string> baseParams,
        string path,
        Dictionary<string, string> extra,
        CancellationToken token)
    {
        var query = new Dictionary<string, string>(baseParams, StringComparer.Ordinal)
        {
            ["method"] = "locatedownload",
            ["ver"] = "2.0",
            ["check_blue"] = "1",
            ["esl"] = "1",
            ["dtype"] = "0",
            ["ehps"] = "1",
            ["path"] = path
        };
        foreach (var kv in extra) query[kv.Key] = kv.Value;

        using var doc = await RequestJsonAsync(
            _pcsBaseUri + "/rest/2.0/pcs/file",
            cookie,
            query,
            null,
            DefaultUserAgent,
            allowMissingCode: true,
            token).ConfigureAwait(false);

        string? fallback = null;
        if (doc.RootElement.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in urls.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("encrypt", out _) && GetString(item, "encrypt") != "0") continue;
                var url = GetString(item, "url");
                if (!IsAllowedDownloadUrl(url)) continue;
                if (url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return url;
                fallback ??= url;
            }
        }
        if (fallback is null)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度没有返回可用下载链接。");
        return fallback;
    }

    private static Dictionary<string, string> BuildBaseParams(string bduss, string deviceId, string appId) =>
        new(StringComparer.Ordinal)
        {
            ["devuid"] = deviceId,
            ["cuid"] = deviceId,
            ["freeisp"] = "0",
            ["queryfree"] = "2",
            ["apn_id"] = "0_0",
            ["app_id"] = appId,
            ["clienttype"] = "1",
            ["version"] = ClientVersion,
            ["channel"] = "",
            ["bdstoken"] = Md5Hex(bduss)
        };

    private static string? ExtractDlink(JsonElement root, string fileId)
    {
        if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array) return null;
        JsonElement? matched = null;
        foreach (var item in info.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (GetString(item, "fs_id") == fileId) { matched = item; break; }
        }
        if (!matched.HasValue && info.GetArrayLength() == 1 && info[0].ValueKind == JsonValueKind.Object
            && string.IsNullOrEmpty(GetString(info[0], "fs_id")))
        {
            matched = info[0];
        }
        return matched.HasValue ? GetString(matched.Value, "dlink") : null;
    }

    private async Task<JsonDocument> RequestJsonAsync(
        string endpoint,
        string cookie,
        Dictionary<string, string>? query,
        Dictionary<string, string>? body,
        string userAgent,
        bool allowMissingCode,
        CancellationToken token)
    {
        var url = query is { Count: > 0 } ? endpoint + "?" + BuildSortedForm(query) : endpoint;
        using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        if (body is not null)
            req.Content = new StringContent(BuildSortedForm(body), Encoding.UTF8, "application/x-www-form-urlencoded");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthExpired, "百度登录已失效，请重新登录。", 401);
        if (!resp.IsSuccessStatusCode)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.NetworkError, "百度本地取链暂不可用。", (int)resp.StatusCode);
        if (resp.Content.Headers.ContentLength > MaxJsonBytes)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度响应过大。");

        await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buf, token).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > MaxJsonBytes)
                throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度响应过大。");
            ms.Write(buf, 0, read);
        }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(ms.ToArray()); }
        catch (JsonException)
        {
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度本地取链响应格式无效。");
        }

        var root = doc.RootElement;
        var hasCode = root.TryGetProperty("errno", out var codeNode) || root.TryGetProperty("error_code", out codeNode);
        if (!hasCode)
        {
            if (allowMissingCode) return doc;
            doc.Dispose();
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度本地取链响应缺少状态。");
        }
        var raw = codeNode.ValueKind == JsonValueKind.Number ? codeNode.GetRawText()
            : (codeNode.ValueKind == JsonValueKind.String ? codeNode.GetString() ?? "" : "");
        if (!int.TryParse(raw, out var errno))
        {
            doc.Dispose();
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度本地取链响应状态无效。");
        }
        if (errno == -6)
        {
            doc.Dispose();
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthExpired, "百度登录已失效，请重新登录。", -6);
        }
        if (errno != 0)
        {
            doc.Dispose();
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "百度本地取链失败。", errno);
        }
        return doc;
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
}
