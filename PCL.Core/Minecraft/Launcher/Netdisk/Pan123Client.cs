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

public sealed class Pan123ClientOptions
{
    public string UserBaseUri { get; init; } = "https://user.123pan.cn";
    public string YunBaseUri { get; init; } = "https://yun.123pan.cn";
    public string MShareHostTemplate { get; init; } = "https://{0}.mshare.123pan.cn";
    public TimeSpan ListDelay { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan TaskDelay { get; init; } = TimeSpan.FromSeconds(1);
    public Func<TimeSpan, CancellationToken, Task>? ListWait { get; init; }
    public Func<TimeSpan, CancellationToken, Task>? TaskWait { get; init; }
    public Func<DateTimeOffset>? Now { get; init; }
}

public sealed class Pan123Client
{
    public const string WebUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/127.0.0.0 Safari/537.36";
    private const string DartUserAgent = "Dart/3.12 (dart:io)";
    private const string SignTable = "adefghlmyijnopkqrstubcvwsz";
    private const string TempRootName = "PCL-MOON";
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private static readonly int[] ExpiredCodes = [401, 20101];
    private static readonly int[] RateLimitCodes = [100011, 429];
    private static readonly int[] RetryBackoffSeconds = [2, 5, 10];
    private static readonly Regex TempFolderNameRegex = new(
        @"^tmp_(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$",
        RegexOptions.CultureInvariant);
    private static readonly Regex NodeRegex = new(@"^[A-Za-z0-9]+$", RegexOptions.CultureInvariant);
    private static readonly Regex Md5HexRegex = new(@"^[A-Fa-f0-9]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex CaptchaHintRegex = new(
        @"验证码|滑块|安全验证|验证失败|captcha|verify",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RateHintRegex = new(@"频繁|频率|次数|稍后", RegexOptions.CultureInvariant);
    private static readonly Regex PasscodeRequiredRegex = new(
        @"请输入.{0,4}(?:提取码|访问码|密码)|需要.{0,4}(?:提取码|访问码|密码)|提取码不能为空|密码不能为空",
        RegexOptions.CultureInvariant);
    private static readonly Regex InvalidPasscodeRegex = new(
        @"提取码.{0,4}(?:错误|不正确|有误)|访问码.{0,4}(?:错误|不正确|有误)|密码.{0,4}(?:错误|不正确|有误)",
        RegexOptions.CultureInvariant);
    private static readonly Regex ShareExpiredRegex = new(
        @"已过期|已失效|已取消|不存在|被删除",
        RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly Pan123ClientOptions _options;
    private readonly SemaphoreSlim _listingGate = new(1, 1);
    private readonly object _renewLock = new();
    private readonly Dictionary<string, (Pan123Session Owner, Task<Pan123Session> Task)> _renewing = new(StringComparer.Ordinal);
    private DateTimeOffset? _nextListingAt;
    private TimeSpan _listingInterval;

    public event Action<Pan123Session>? SessionRefreshed;

    public Pan123Client(HttpClient http, Pan123ClientOptions? options = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? new Pan123ClientOptions();
        _listingInterval = _options.ListDelay;
    }

    private DateTimeOffset UtcNow => (_options.Now ?? (() => DateTimeOffset.UtcNow))();
    private Task WaitListAsync(TimeSpan delay, CancellationToken token) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : (_options.ListWait?.Invoke(delay, token) ?? Task.Delay(delay, token));
    private Task WaitTaskAsync(TimeSpan delay, CancellationToken token) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : (_options.TaskWait?.Invoke(delay, token) ?? Task.Delay(delay, token));

    public static string Crc32Hex(string value)
    {
        uint crc = 0xffffffff;
        foreach (var b in Encoding.UTF8.GetBytes(value ?? ""))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        // 与 Dart toRadixString(16) 一致：小写十六进制且不补前导零。
        return (crc ^ 0xffffffffu).ToString("x", CultureInfo.InvariantCulture);
    }

    public static (string AuthKey, string AuthValue) MakeSign(string path, long? epochSeconds = null, int? nonce = null)
    {
        var seconds = epochSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var stamp = DateTimeOffset.FromUnixTimeSeconds(seconds + 57600);
        var minute = string.Create(12, stamp, static (span, dt) =>
        {
            span[0] = (char)('0' + (dt.Year / 1000) % 10);
            span[1] = (char)('0' + (dt.Year / 100) % 10);
            span[2] = (char)('0' + (dt.Year / 10) % 10);
            span[3] = (char)('0' + dt.Year % 10);
            span[4] = (char)('0' + dt.Month / 10);
            span[5] = (char)('0' + dt.Month % 10);
            span[6] = (char)('0' + dt.Day / 10);
            span[7] = (char)('0' + dt.Day % 10);
            span[8] = (char)('0' + dt.Hour / 10);
            span[9] = (char)('0' + dt.Hour % 10);
            span[10] = (char)('0' + dt.Minute / 10);
            span[11] = (char)('0' + dt.Minute % 10);
        });
        var mapped = new char[minute.Length];
        for (var i = 0; i < minute.Length; i++)
            mapped[i] = SignTable[minute[i] - '0'];
        var authKey = Crc32Hex(new string(mapped));
        var n = nonce ?? RandomNumberGenerator.GetInt32(0, 10_000_000);
        var authValue = $"{seconds}-{n}-{Crc32Hex($"{seconds}|{n}|{path}|web|3|{authKey}")}";
        return (authKey, authValue);
    }

    public static string? DecodeDownloadUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var input = value.Trim();
        string? raw;
        if (input.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return null;
            raw = NetdiskLinkParser.ExtractQueryParam(uri.Query, "params");
        }
        else
        {
            raw = input;
        }
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var normalized = raw.Replace('-', '+').Replace('_', '/');
            var pad = normalized.Length % 4;
            if (pad > 0) normalized += new string('=', 4 - pad);
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
            return NetdiskLinkParser.IsSafeHttpUrl(decoded, out _) ? decoded : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static bool IsTokenExpiringSoon(string? token, DateTimeOffset nowUtc, int leadSeconds = 60)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 16384) return false;
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        try
        {
            var payloadPart = parts[1].Replace('-', '+').Replace('_', '/');
            var pad = payloadPart.Length % 4;
            if (pad > 0) payloadPart += new string('=', 4 - pad);
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payloadPart));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("exp", out var expNode)) return false;
            long exp;
            if (expNode.ValueKind == JsonValueKind.Number && expNode.TryGetInt64(out var n)) exp = n;
            else if (expNode.ValueKind == JsonValueKind.String && long.TryParse(expNode.GetString(), out var s)) exp = s;
            else return false;
            return exp <= nowUtc.ToUnixTimeSeconds() + leadSeconds;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    public async Task<(Pan123Session Session, NetdiskAccountInfo Account)> LoginWithPasswordAsync(
        string username,
        string password,
        bool rememberPassword,
        string? loginUuid,
        CancellationToken token)
    {
        var user = (username ?? "").Trim();
        if (user.Length == 0 || string.IsNullOrEmpty(password))
            throw Error(NetdiskErrorKind.AuthRequired, "请输入 123 网盘账号和密码。");
        if (user.Length > 254 || password.Length > 256)
            throw Error(NetdiskErrorKind.AuthRequired, "账号或密码长度超出限制。");

        var uuid = string.IsNullOrWhiteSpace(loginUuid) ? Guid.NewGuid().ToString("N") : loginUuid.Trim();
        var jwt = await RequestPasswordTokenAsync(user, password, uuid, token).ConfigureAwait(false);
        var (account, userId) = await FetchUserInfoByTokenAsync(jwt, uuid, token).ConfigureAwait(false);
        var session = new Pan123Session(
            jwt,
            user,
            rememberPassword ? password : "",
            rememberPassword,
            userId,
            uuid,
            autoLoginBlocked: false);
        account.UserId = userId;
        return (session, account);
    }

    public async Task<(Pan123Session Session, NetdiskAccountInfo Account)> LoginWithTokenAsync(
        string authorToken,
        string? loginUuid,
        CancellationToken token)
    {
        var clean = (authorToken ?? "").Trim();
        if (clean.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            clean = clean[7..].Trim();
        if (clean.Length == 0 || clean.Length > 16384 || clean.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw Error(NetdiskErrorKind.AuthRequired, "请输入有效的 123 网盘 authorToken。");

        var uuid = string.IsNullOrWhiteSpace(loginUuid) ? Guid.NewGuid().ToString("N") : loginUuid.Trim();
        var (account, userId) = await FetchUserInfoByTokenAsync(clean, uuid, token).ConfigureAwait(false);
        var session = new Pan123Session(clean, "", "", false, userId, uuid, autoLoginBlocked: false);
        account.UserId = userId;
        return (session, account);
    }

    public async Task<NetdiskAccountInfo> GetAccountInfoAsync(Pan123Session session, CancellationToken token)
    {
        var (active, doc) = await SendAuthorizedJsonAsync(
            session,
            HttpMethod.Get,
            _options.YunBaseUri.TrimEnd('/') + "/b/api/user/info",
            "/b/api/user/info",
            null,
            token).ConfigureAwait(false);
        using (doc)
        {
            var data = RequireDataObject(doc.RootElement, "123 用户信息响应不完整。");
            var info = ParseAccountInfo(data);
            return info;
        }
    }

    public async Task<NetdiskShareListing> ListShareAsync(
        NetdiskShareLink link,
        string? directoryPath,
        Pan123Session? session,
        CancellationToken token)
    {
        if (link is null || link.Kind != NetdiskProviderKind.Pan123 || string.IsNullOrWhiteSpace(link.ShareId))
            throw Error(NetdiskErrorKind.Unknown, "123 分享链接无效。");

        var parts = NetdiskLinkParser.ValidateDirectory(directoryPath);
        var parentId = "0";
        foreach (var segment in parts)
        {
            var folder = await FindShareFolderAsync(link.ShareId, link.Passcode, parentId, segment, token).ConfigureAwait(false);
            if (!folder.Directory)
                throw Error(NetdiskErrorKind.Unknown, "分享路径不是目录。");
            parentId = folder.FileId;
        }

        var entries = new List<NetdiskShareEntry>();
        var truncated = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var prefix = parts.Length == 0 ? "" : string.Join("/", parts);

        for (var page = 1; page <= 100; page++)
        {
            using var doc = await RequestSharePageAsync(link.ShareId, link.Passcode, parentId, page, token).ConfigureAwait(false);
            var data = RequireDataObject(doc.RootElement, "123 分享响应不完整。");
            if (GetBool(data, "Expired"))
                throw Error(NetdiskErrorKind.ShareExpired, "123 分享链接已失效或过期。");

            var list = ExtractInfoList(data);
            var fresh = 0;
            foreach (var item in list)
            {
                if (entries.Count >= NetdiskShareListing.MaxEntries) { truncated = true; break; }
                var fileId = GetString(item, "FileId");
                var name = GetString(item, "FileName");
                if (string.IsNullOrEmpty(fileId) || !NetdiskLinkParser.IsSafeEntryName(name)) continue;
                if (!seen.Add(fileId)) continue;
                fresh++;
                var isDir = GetInt(item, "Type") == 1;
                var size = isDir ? 0L : Math.Max(0L, GetLong(item, "Size"));
                var etag = GetString(item, "Etag");
                var md5 = Md5HexRegex.IsMatch(etag) ? etag.ToLowerInvariant() : null;
                var relative = prefix.Length == 0 ? name : prefix + "/" + name;
                NetdiskShareFile? sf = isDir
                    ? null
                    : new NetdiskShareFile(
                        NetdiskProviderKind.Pan123,
                        link.CanonicalUrl,
                        link.ShareId,
                        link.Passcode,
                        fileId,
                        name,
                        size,
                        md5,
                        relative,
                        s3KeyFlag: GetString(item, "S3KeyFlag"),
                        etag: etag,
                        storageNode: GetString(item, "StorageNode"));
                entries.Add(new NetdiskShareEntry(name, relative, isDir, size, sf));
            }

            if (entries.Count >= NetdiskShareListing.MaxEntries)
            {
                truncated = truncated || list.Count >= 100;
                break;
            }
            var next = GetString(data, "Next");
            if (list.Count == 0 || fresh == 0 || next == "-1") break;
            if (page >= 100) { truncated = true; break; }
        }

        return new NetdiskShareListing(NetdiskProviderKind.Pan123, prefix, truncated, entries);
    }

    public async Task<NetdiskResolvedDownload> ResolveDownloadAsync(
        Pan123Session session,
        NetdiskShareFile file,
        CancellationToken token)
    {
        if (session is null || !session.IsReusable)
            throw Error(NetdiskErrorKind.AuthRequired, "请先登录 123 网盘。");
        if (file is null || file.Kind != NetdiskProviderKind.Pan123 || string.IsNullOrEmpty(file.FileId))
            throw Error(NetdiskErrorKind.Unknown, "123 分享文件信息无效。");

        var node = file.S3KeyFlag.Split('-')[0];
        if (!NodeRegex.IsMatch(node))
            throw Error(NetdiskErrorKind.Unknown, "无法识别 123 分享存储节点。");

        var active = session;
        var rootFolderId = await EnsureFolderAsync(active, "0", TempRootName, s => active = s, token).ConfigureAwait(false);
        var tempName = "tmp_" + Guid.NewGuid().ToString("N");
        var tempFolderId = await CreateFolderAsync(active, rootFolderId, tempName, s => active = s, token).ConfigureAwait(false);

        var cleanupToken = SerializeCleanup(new CleanupPayload
        {
            FolderId = tempFolderId,
            Name = tempName,
            RootFolderId = rootFolderId
        });

        try
        {
            await CopySaveOneAsync(active, file, node, tempFolderId, s => active = s, token).ConfigureAwait(false);
            var saved = await WaitForTransferredFileAsync(active, tempFolderId, file, s => active = s, token).ConfigureAwait(false);
            var downloadUrl = await GetPersonalDownloadUrlAsync(active, saved, s => active = s, token).ConfigureAwait(false);
            var refreshToken = JsonSerializer.Serialize(new RefreshPayload
            {
                FileId = saved.FileId,
                FileName = file.FileName,
                Size = saved.Size > 0 ? saved.Size : file.Size,
                S3KeyFlag = saved.S3KeyFlag,
                Etag = saved.Etag,
                FolderId = tempFolderId,
                FolderName = tempName
            });
            var md5 = Md5HexRegex.IsMatch(saved.Etag) ? saved.Etag.ToLowerInvariant()
                : (!string.IsNullOrEmpty(file.Md5) ? file.Md5 : null);
            return new NetdiskResolvedDownload(
                NetdiskProviderKind.Pan123,
                downloadUrl,
                file.FileName,
                file.Size > 0 ? file.Size : saved.Size,
                BuildDownloadHeaders(),
                expectedMd5: md5,
                savedToDrive: true,
                reusedExisting: false,
                cleanupToken: cleanupToken,
                refreshToken: refreshToken,
                profile: "pan123");
        }
        catch
        {
            // 转存后取链失败时尽量回滚临时子目录，不遮盖原始异常。
            try { await DeleteTemporaryFolderAsync(active, cleanupToken, CancellationToken.None).ConfigureAwait(false); }
            catch { }
            throw;
        }
    }

    public async Task<NetdiskResolvedDownload> RefreshDownloadAsync(
        Pan123Session session,
        NetdiskResolvedDownload previous,
        CancellationToken token)
    {
        if (session is null || !session.IsReusable)
            throw Error(NetdiskErrorKind.AuthRequired, "请先登录 123 网盘。");
        if (previous is null || string.IsNullOrWhiteSpace(previous.RefreshToken))
            throw Error(NetdiskErrorKind.Unknown, "缺少 123 文件刷新信息。");

        RefreshPayload? payload;
        try { payload = JsonSerializer.Deserialize<RefreshPayload>(previous.RefreshToken); }
        catch (JsonException) { payload = null; }
        if (payload is null || string.IsNullOrEmpty(payload.FileId))
            throw Error(NetdiskErrorKind.Unknown, "123 文件刷新信息无效。");

        var active = session;
        var saved = new SavedFileInfo(payload.FileId, payload.FileName, payload.Size, payload.S3KeyFlag, payload.Etag);
        var url = await GetPersonalDownloadUrlAsync(active, saved, s => active = s, token).ConfigureAwait(false);
        var md5 = Md5HexRegex.IsMatch(saved.Etag) ? saved.Etag.ToLowerInvariant() : previous.ExpectedMd5;
        return new NetdiskResolvedDownload(
            NetdiskProviderKind.Pan123,
            url,
            previous.FileName,
            previous.ExpectedSize > 0 ? previous.ExpectedSize : saved.Size,
            BuildDownloadHeaders(),
            expectedMd5: md5,
            savedToDrive: previous.SavedToDrive,
            reusedExisting: true,
            cleanupToken: previous.CleanupToken,
            refreshToken: previous.RefreshToken,
            profile: "pan123");
    }

    public async Task<bool> DeleteTemporaryFolderAsync(Pan123Session session, string cleanupToken, CancellationToken token)
    {
        if (session is null || !session.IsReusable)
            throw Error(NetdiskErrorKind.AuthRequired, "请先登录 123 网盘。");
        CleanupPayload? payload;
        try { payload = JsonSerializer.Deserialize<CleanupPayload>(cleanupToken ?? ""); }
        catch (JsonException) { return false; }

        if (payload is null
            || !long.TryParse(payload.FolderId, out var folderId) || folderId <= 0
            || string.IsNullOrEmpty(payload.Name)
            || !TempFolderNameRegex.IsMatch(payload.Name)
            || string.Equals(payload.FolderId, payload.RootFolderId, StringComparison.Ordinal))
        {
            return false;
        }

        const string path = "/b/api/file/trash";
        var jsonBody = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["driveId"] = 0,
            ["fileTrashInfoList"] = new[]
            {
                new
                {
                    FileId = folderId,
                    FileName = payload.Name,
                    Type = 1,
                    Size = 0L,
                    S3KeyFlag = "",
                    Etag = ""
                }
            },
            ["operation"] = true,
            ["event"] = "intoRecycle",
            ["operatePlace"] = 1,
            ["safeBox"] = false
        });
        var (_, doc) = await SendAuthorizedJsonAsync(
            session,
            HttpMethod.Post,
            _options.YunBaseUri.TrimEnd('/') + path,
            path,
            jsonBody,
            token).ConfigureAwait(false);
        doc.Dispose();
        return true;
    }

    private static IReadOnlyDictionary<string, string> BuildDownloadHeaders() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://yun.123pan.cn/",
            ["User-Agent"] = WebUserAgent
        };

    private async Task<string> RequestPasswordTokenAsync(string username, string password, string loginUuid, CancellationToken token)
    {
        var url = _options.UserBaseUri.TrimEnd('/') + "/api/user/sign_in";
        var payload = JsonSerializer.Serialize(new { passport = username, password, remember = false });
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("platform", "web");
        req.Headers.TryAddWithoutValidation("app-version", "132");
        req.Headers.TryAddWithoutValidation("loginuuid", loginUuid);
        req.Headers.TryAddWithoutValidation("Origin", _options.UserBaseUri.TrimEnd('/'));
        req.Headers.TryAddWithoutValidation("Referer", _options.UserBaseUri.TrimEnd('/') + "/");
        req.Headers.TryAddWithoutValidation("User-Agent", WebUserAgent);

        var (status, _, body) = await SendRawAsync(req, token).ConfigureAwait(false);
        if (status is >= 300 and < 400)
            throw Error(NetdiskErrorKind.Unknown, "123 登录接口发生重定向，请稍后重试。");
        if (status == 429)
            throw Error(NetdiskErrorKind.RateLimited, "123 登录请求过于频繁，请稍后重试。", 429);
        if (status >= 500)
            throw Error(NetdiskErrorKind.NetworkError, "123 登录服务暂时不可用，请稍后重试。", status);

        using var doc = ParseJson(body, "123 登录响应无效。");
        var root = doc.RootElement;
        var code = GetInt(root, "code", -1);
        var msg = GetString(root, "message");
        if (status is < 200 or >= 300 || code != 200)
        {
            if (code == 429 || RateHintRegex.IsMatch(msg))
                throw Error(NetdiskErrorKind.RateLimited, "123 登录请求过于频繁，请稍后重试。", code);
            if (CaptchaHintRegex.IsMatch(msg))
                throw Error(NetdiskErrorKind.CaptchaRequired, "123 网盘要求安全验证，请改用粘贴 authorToken 登录。", code);
            throw Error(NetdiskErrorKind.AuthRequired, "123 登录失败，请检查账号和密码后重试。", code);
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw Error(NetdiskErrorKind.AuthRequired, "123 登录未返回有效令牌。");
        var jwt = GetString(data, "token");
        if (jwt.Length == 0 || jwt.Length > 16384 || jwt.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw Error(NetdiskErrorKind.AuthRequired, "123 登录未返回有效令牌。");
        return jwt;
    }

    private async Task<(NetdiskAccountInfo Account, string UserId)> FetchUserInfoByTokenAsync(
        string accessToken,
        string loginUuid,
        CancellationToken token)
    {
        const string path = "/b/api/user/info";
        using var req = CreateAuthorizedRequest(
            HttpMethod.Get,
            _options.YunBaseUri.TrimEnd('/') + path,
            path,
            accessToken,
            loginUuid,
            null);
        var (status, _, body) = await SendRawAsync(req, token).ConfigureAwait(false);
        if (status == 401)
            throw Error(NetdiskErrorKind.AuthExpired, "123 登录令牌已失效。", 401);
        if (status == 429)
            throw Error(NetdiskErrorKind.RateLimited, "123 请求过于频繁，请稍后重试。", 429);
        if (status >= 500)
            throw Error(NetdiskErrorKind.NetworkError, "123 服务暂时不可用，请稍后重试。", status);
        if (status is < 200 or >= 300)
            throw Error(NetdiskErrorKind.AuthExpired, "123 登录校验失败。", status);

        using var doc = ParseJson(body, "123 用户信息响应无效。");
        var code = GetInt(doc.RootElement, "code", -1);
        if (ExpiredCodes.Contains(code))
            throw Error(NetdiskErrorKind.AuthExpired, "123 登录令牌已失效。", code);
        if (code != 0)
            throw Error(NetdiskErrorKind.Unknown, SafeMessage(GetString(doc.RootElement, "message"), "123 用户信息获取失败。"), code);

        var data = RequireDataObject(doc.RootElement, "123 用户信息响应不完整。");
        var userId = FirstNonEmpty(data, "UID", "Uid", "uid", "UserId", "userId");
        var info = ParseAccountInfo(data);
        info.UserId = userId;
        return (info, userId);
    }

    private static NetdiskAccountInfo ParseAccountInfo(JsonElement data)
    {
        var used = Math.Max(0L, GetLong(data, "SpaceUsed"));
        var permanent = Math.Max(0L, GetLong(data, "SpacePermanent"));
        var temp = Math.Max(0L, GetLong(data, "SpaceTemp"));
        var vip = GetBool(data, "Vip");
        var nickname = GetString(data, "Nickname");
        return new NetdiskAccountInfo
        {
            Kind = NetdiskProviderKind.Pan123,
            UserId = FirstNonEmpty(data, "UID", "Uid", "uid", "UserId", "userId"),
            Nickname = string.IsNullOrEmpty(nickname) ? "123 用户" : nickname,
            IsVip = vip,
            VipLabel = vip ? "会员" : "普通用户",
            UsedBytes = used,
            CapacityBytes = permanent + temp
        };
    }

    private async Task<JsonDocument> RequestSharePageAsync(
        string shareKey,
        string passcode,
        string parentFileId,
        int page,
        CancellationToken token)
    {
        var query = new List<string>
        {
            "limit=100",
            "next=0",
            "orderBy=file_name",
            "orderDirection=asc",
            "shareKey=" + Uri.EscapeDataString(shareKey),
            "ParentFileId=" + Uri.EscapeDataString(parentFileId),
            "Page=" + page.ToString(CultureInfo.InvariantCulture)
        };
        if (!string.IsNullOrEmpty(passcode))
            query.Add("SharePwd=" + Uri.EscapeDataString(passcode));
        var url = _options.YunBaseUri.TrimEnd('/') + "/b/api/share/get?" + string.Join("&", query);

        await _listingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var now = UtcNow;
                if (_nextListingAt.HasValue && _nextListingAt.Value > now)
                    await WaitListAsync(_nextListingAt.Value - now, token).ConfigureAwait(false);
                _nextListingAt = UtcNow + _listingInterval;

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", DartUserAgent);
                var (status, retryAfter, body) = await SendRawAsync(req, token).ConfigureAwait(false);

                if (status == 429)
                {
                    if (HandleRateLimit(attempt, retryAfter)) continue;
                    throw Error(NetdiskErrorKind.RateLimited, "123 请求过于频繁，请稍后重试。", 429);
                }
                if (status >= 500)
                    throw Error(NetdiskErrorKind.NetworkError, "123 服务暂时不可用，请稍后重试。", status);
                if (status is < 200 or >= 300)
                    throw Error(NetdiskErrorKind.Unknown, "123 分享请求失败。", status);

                var doc = ParseJson(body, "123 分享响应无效。");
                var code = GetInt(doc.RootElement, "code", -1);
                if (RateLimitCodes.Contains(code))
                {
                    doc.Dispose();
                    if (HandleRateLimit(attempt, retryAfter)) continue;
                    throw Error(NetdiskErrorKind.RateLimited, "123 请求过于频繁，请稍后重试。", code);
                }
                if (code != 0)
                {
                    var msg = GetString(doc.RootElement, "message");
                    doc.Dispose();
                    throw ClassifyShareError(code, msg, string.IsNullOrEmpty(passcode));
                }
                return doc;
            }
        }
        finally
        {
            _listingGate.Release();
        }
    }

    private bool HandleRateLimit(int attempt, string? retryAfter)
    {
        if (_listingInterval < TimeSpan.FromSeconds(1))
            _listingInterval = TimeSpan.FromSeconds(1);
        var delay = TimeSpan.FromSeconds(RetryBackoffSeconds[Math.Min(attempt, RetryBackoffSeconds.Length - 1)]);
        if (!string.IsNullOrWhiteSpace(retryAfter))
        {
            if (int.TryParse(retryAfter.Trim(), out var sec) && sec >= 0 && TimeSpan.FromSeconds(sec) > delay)
                delay = TimeSpan.FromSeconds(sec);
            else if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                var diff = dt - UtcNow;
                if (diff > delay) delay = diff;
            }
        }
        _nextListingAt = UtcNow + delay;
        return attempt < 2;
    }

    private static NetdiskException ClassifyShareError(int code, string message, bool passcodeEmpty)
    {
        if (passcodeEmpty && (PasscodeRequiredRegex.IsMatch(message) || InvalidPasscodeRegex.IsMatch(message) || code is 5103 or 5104))
            return Error(NetdiskErrorKind.PasscodeRequired, "该 123 分享需要提取码。", code);
        if (InvalidPasscodeRegex.IsMatch(message) || code == 5104)
            return Error(NetdiskErrorKind.InvalidPasscode, "123 分享提取码错误，请重新输入。", code);
        if (PasscodeRequiredRegex.IsMatch(message) || code == 5103)
            return Error(NetdiskErrorKind.PasscodeRequired, "该 123 分享需要提取码。", code);
        if (ShareExpiredRegex.IsMatch(message))
            return Error(NetdiskErrorKind.ShareExpired, "123 分享链接已失效或过期。", code);
        return Error(NetdiskErrorKind.Unknown, SafeMessage(message, $"123 分享请求失败（{code}）。"), code);
    }

    private async Task<(string FileId, bool Directory)> FindShareFolderAsync(
        string shareKey,
        string passcode,
        string parentId,
        string name,
        CancellationToken token)
    {
        for (var page = 1; page <= 100; page++)
        {
            using var doc = await RequestSharePageAsync(shareKey, passcode, parentId, page, token).ConfigureAwait(false);
            var data = RequireDataObject(doc.RootElement, "123 分享响应不完整。");
            if (GetBool(data, "Expired"))
                throw Error(NetdiskErrorKind.ShareExpired, "123 分享链接已失效或过期。");
            var list = ExtractInfoList(data);
            foreach (var item in list)
            {
                if (string.Equals(GetString(item, "FileName"), name, StringComparison.Ordinal))
                    return (GetString(item, "FileId"), GetInt(item, "Type") == 1);
            }
            if (list.Count == 0 || GetString(data, "Next") == "-1") break;
        }
        throw Error(NetdiskErrorKind.Unknown, "未找到指定的分享目录。");
    }

    private async Task<string> EnsureFolderAsync(
        Pan123Session session,
        string parentId,
        string name,
        Action<Pan123Session> onSession,
        CancellationToken token)
    {
        const string listPath = "/b/api/file/list/new";
        var url = _options.YunBaseUri.TrimEnd('/') + listPath +
                  "?driveId=0&limit=100&next=0&orderBy=update_time&orderDirection=desc&parentFileId=" +
                  Uri.EscapeDataString(parentId) +
                  "&trashed=false&SearchData=&Page=1&OnlyLookAbnormalFile=0&event=homeListFile&operateType=1&inDirectSpace=false";
        var (active, doc) = await SendAuthorizedJsonAsync(session, HttpMethod.Get, url, listPath, null, token).ConfigureAwait(false);
        onSession(active);
        using (doc)
        {
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in ExtractInfoList(data))
                {
                    if (GetInt(item, "Type") == 1 && string.Equals(GetString(item, "FileName"), name, StringComparison.Ordinal))
                    {
                        var existingId = GetString(item, "FileId");
                        if (long.TryParse(existingId, out var parsed) && parsed > 0) return existingId;
                    }
                }
            }
        }
        return await CreateFolderAsync(active, parentId, name, onSession, token).ConfigureAwait(false);
    }

    private async Task<string> CreateFolderAsync(
        Pan123Session session,
        string parentId,
        string name,
        Action<Pan123Session> onSession,
        CancellationToken token)
    {
        const string path = "/b/api/file/upload_request";
        var body = JsonSerializer.Serialize(new
        {
            driveId = 0,
            parentFileId = long.TryParse(parentId, out var pid) ? pid : 0L,
            fileName = name,
            size = 0,
            type = 1,
            etag = "",
            duplicate = 1,
            NotReuse = true,
            RequestSource = (string?)null
        });
        var (active, doc) = await SendAuthorizedJsonAsync(
            session,
            HttpMethod.Post,
            _options.YunBaseUri.TrimEnd('/') + path,
            path,
            body,
            token).ConfigureAwait(false);
        onSession(active);
        using (doc)
        {
            var data = RequireDataObject(doc.RootElement, "123 未返回目录创建结果。");
            var id = "";
            if (data.TryGetProperty("Info", out var info) && info.ValueKind == JsonValueKind.Object)
                id = FirstNonEmpty(info, "FileId", "fileId");
            if (string.IsNullOrEmpty(id))
                id = FirstNonEmpty(data, "FileId", "fileId");
            if (!long.TryParse(id, out var parsed) || parsed <= 0)
                throw Error(NetdiskErrorKind.Unknown, "123 未返回有效的临时目录 ID。");
            return id;
        }
    }

    private async Task CopySaveOneAsync(
        Pan123Session session,
        NetdiskShareFile file,
        string node,
        string targetFolderId,
        Action<Pan123Session> onSession,
        CancellationToken token)
    {
        var baseUri = string.Format(CultureInfo.InvariantCulture, _options.MShareHostTemplate, node).TrimEnd('/');
        const string path = "/b/api/restful/goapi/v1/file/copy/save";
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["fileList"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["fileID"] = long.TryParse(file.FileId, out var fid) ? fid : 0L,
                    ["fileId"] = long.TryParse(file.FileId, out var fid2) ? fid2 : 0L,
                    ["size"] = file.Size,
                    ["etag"] = file.Etag,
                    ["type"] = 0,
                    ["parentFileID"] = long.TryParse(targetFolderId, out var pid) ? pid : 0L,
                    ["parentFileId"] = long.TryParse(targetFolderId, out var pid2) ? pid2 : 0L,
                    ["fileName"] = file.FileName,
                    ["driveID"] = 0,
                    ["driveId"] = 0,
                    ["s3keyFlag"] = file.S3KeyFlag,
                    ["S3KeyFlag"] = file.S3KeyFlag,
                    ["StorageNode"] = file.StorageNode
                }
            },
            ["shareKey"] = file.ShareId,
            ["sharePwd"] = file.Passcode,
            ["currentLevel"] = 1,
            ["superAdmin"] = null
        });

        var (active, doc) = await SendAuthorizedJsonAsync(
            session,
            HttpMethod.Post,
            baseUri + path,
            path,
            body,
            token,
            userAgent: DartUserAgent).ConfigureAwait(false);
        onSession(active);
        string taskId;
        using (doc)
        {
            var data = RequireDataObject(doc.RootElement, "123 转存未返回任务信息。");
            taskId = FirstNonEmpty(data, "taskID", "taskId");
            if (string.IsNullOrEmpty(taskId) || taskId == "0")
                throw Error(NetdiskErrorKind.Unknown, "123 转存未返回有效任务 ID。");
        }

        const string pollPath = "/b/api/restful/goapi/v1/file/copy/save/get";
        for (var attempt = 0; attempt < 15; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await WaitTaskAsync(_options.TaskDelay, token).ConfigureAwait(false);
            var pollUrl = baseUri + pollPath + "?taskID=" + Uri.EscapeDataString(taskId);
            var (pollActive, pollDoc) = await SendAuthorizedJsonAsync(
                active,
                HttpMethod.Get,
                pollUrl,
                pollPath,
                null,
                token,
                userAgent: DartUserAgent).ConfigureAwait(false);
            active = pollActive;
            onSession(active);
            using (pollDoc)
            {
                var data = RequireDataObject(pollDoc.RootElement, "123 转存任务响应无效。");
                var state = GetString(data, "state").ToLowerInvariant();
                var status = GetInt(data, "status");
                var errCode = GetInt(data, "error_code");
                if (state is "failed" or "error" or "cancelled" || status is 4 or 5 or -1 || errCode != 0)
                    throw Error(NetdiskErrorKind.Unknown, SafeMessage(GetString(data, "message"), "123 转存任务失败。"), errCode);

                if (GetBool(data, "finished")
                    || status is 2 or 3
                    || state is "success" or "done" or "2"
                    || !string.IsNullOrEmpty(FirstNonEmpty(data, "newFileId", "FileId", "fileId")))
                {
                    return;
                }
            }
        }
        throw Error(NetdiskErrorKind.NetworkError, "123 转存任务超时，请稍后重试。");
    }

    private async Task<SavedFileInfo> WaitForTransferredFileAsync(
        Pan123Session session,
        string tempFolderId,
        NetdiskShareFile expected,
        Action<Pan123Session> onSession,
        CancellationToken token)
    {
        const string path = "/b/api/file/list/new";
        var active = session;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var url = _options.YunBaseUri.TrimEnd('/') + path +
                      "?driveId=0&limit=100&next=0&orderBy=update_time&orderDirection=desc&parentFileId=" +
                      Uri.EscapeDataString(tempFolderId) +
                      "&trashed=false&SearchData=&Page=1&OnlyLookAbnormalFile=0&event=homeListFile&operateType=1&inDirectSpace=false";
            var (nextActive, doc) = await SendAuthorizedJsonAsync(active, HttpMethod.Get, url, path, null, token).ConfigureAwait(false);
            active = nextActive;
            onSession(active);
            using (doc)
            {
                var data = RequireDataObject(doc.RootElement, "123 临时目录查询失败。");
                var matches = ExtractInfoList(data)
                    .Where(item => GetInt(item, "Type") == 0
                                   && string.Equals(GetString(item, "FileName"), expected.FileName, StringComparison.Ordinal)
                                   && (expected.Size <= 0 || GetLong(item, "Size") == expected.Size))
                    .ToList();
                if (matches.Count == 1)
                {
                    var item = matches[0];
                    var etag = GetString(item, "Etag");
                    if (!string.IsNullOrEmpty(expected.Md5) && Md5HexRegex.IsMatch(etag)
                        && !string.Equals(expected.Md5, etag, StringComparison.OrdinalIgnoreCase))
                    {
                        throw Error(NetdiskErrorKind.Unknown, "转存后的文件校验标识不一致。");
                    }
                    return new SavedFileInfo(
                        GetString(item, "FileId"),
                        GetString(item, "FileName"),
                        GetLong(item, "Size"),
                        GetString(item, "S3KeyFlag"),
                        etag);
                }
                if (matches.Count > 1)
                    throw Error(NetdiskErrorKind.Unknown, "临时目录存在多个同名文件，无法确定下载目标。");
            }
            await WaitTaskAsync(_options.TaskDelay, token).ConfigureAwait(false);
        }
        throw Error(NetdiskErrorKind.Unknown, "转存已提交，但目标文件暂不可见，请稍后重试。");
    }

    private async Task<string> GetPersonalDownloadUrlAsync(
        Pan123Session session,
        SavedFileInfo saved,
        Action<Pan123Session> onSession,
        CancellationToken token)
    {
        const string path = "/api/file/download_info";
        var body = JsonSerializer.Serialize(new
        {
            driveId = 0,
            type = 0,
            etag = saved.Etag,
            fileId = long.TryParse(saved.FileId, out var fid) ? fid : 0L,
            s3keyFlag = saved.S3KeyFlag,
            fileName = saved.FileName,
            size = saved.Size
        });
        var (active, doc) = await SendAuthorizedJsonAsync(
            session,
            HttpMethod.Post,
            _options.YunBaseUri.TrimEnd('/') + path,
            path,
            body,
            token).ConfigureAwait(false);
        onSession(active);
        string wrapped;
        using (doc)
        {
            var data = RequireDataObject(doc.RootElement, "123 没有返回下载信息。");
            wrapped = GetString(data, "DownloadUrl");
            if (string.IsNullOrEmpty(wrapped))
                throw Error(NetdiskErrorKind.Unknown, "123 没有返回下载地址。");
        }

        var decoded = DecodeDownloadUrl(wrapped);
        if (decoded is null)
        {
            if (Uri.TryCreate(wrapped, UriKind.Absolute, out var wrappedUri)
                && wrappedUri.AbsolutePath.Contains("download-v2", StringComparison.OrdinalIgnoreCase))
                throw Error(NetdiskErrorKind.Unknown, "123 下载包装地址无法解码。");
            decoded = wrapped;
        }
        return await FollowRedirectsAsync(decoded, token).ConfigureAwait(false);
    }

    private async Task<string> FollowRedirectsAsync(string initial, CancellationToken token)
    {
        var current = initial;
        for (var i = 0; i < 5; i++)
        {
            if (!NetdiskLinkParser.IsSafeHttpUrl(current, out _))
                throw Error(NetdiskErrorKind.Unknown, "123 返回的下载地址无效。");

            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("Referer", "https://yun.123pan.cn/");
            req.Headers.TryAddWithoutValidation("User-Agent", DartUserAgent);
            try
            {
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (!contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    var headBuf = new byte[1];
                    await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    var n = await stream.ReadAsync(headBuf.AsMemory(0, 1), token).ConfigureAwait(false);
                    if (n == 0 || headBuf[0] != (byte)'{') return current;
                    using var ms = new MemoryStream();
                    ms.WriteByte(headBuf[0]);
                    var buf = new byte[4096];
                    int read;
                    while ((read = await stream.ReadAsync(buf, token).ConfigureAwait(false)) > 0)
                    {
                        if (ms.Length + read > 65536) return current;
                        ms.Write(buf, 0, read);
                    }
                    using var doc = JsonDocument.Parse(ms.ToArray());
                    var next = ExtractRedirectUrl(doc.RootElement);
                    if (string.IsNullOrEmpty(next) || next == current) return current;
                    current = next;
                }
                else
                {
                    var body = await ReadBoundedStringAsync(resp, 65536, token).ConfigureAwait(false);
                    if (!body.TrimStart().StartsWith('{')) return current;
                    using var doc = JsonDocument.Parse(body);
                    var next = ExtractRedirectUrl(doc.RootElement);
                    if (string.IsNullOrEmpty(next) || next == current) return current;
                    current = next;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                return current;
            }
        }
        throw Error(NetdiskErrorKind.Unknown, "123 下载地址跳转层数过多。");
    }

    private static string ExtractRedirectUrl(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object)
        {
            return GetString(data, "redirect_url");
        }
        return "";
    }

    private async Task<(Pan123Session Session, JsonDocument Document)> SendAuthorizedJsonAsync(
        Pan123Session session,
        HttpMethod method,
        string url,
        string signPath,
        string? jsonBody,
        CancellationToken token,
        string userAgent = WebUserAgent)
    {
        var current = session;
        if (current.AutoLoginBlocked)
            throw Error(NetdiskErrorKind.AuthExpired, "123 自动续期已熔断，请重新登录。");

        var renewed = false;
        if (current.HasPasswordCredentials && (!current.HasToken || IsTokenExpiringSoon(current.AccessToken, UtcNow)))
        {
            current = await RenewSharedAsync(current, current.AccessToken, token).ConfigureAwait(false);
            renewed = true;
        }
        if (!current.HasToken)
            throw Error(NetdiskErrorKind.AuthRequired, "请先登录 123 网盘。");

        try
        {
            var doc = await ExecuteAuthorizedOnceAsync(current, method, url, signPath, jsonBody, userAgent, token).ConfigureAwait(false);
            return (current, doc);
        }
        catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired)
        {
            if (!current.HasPasswordCredentials) throw;
            if (renewed)
            {
                BlockAutoLogin(current);
                throw Error(NetdiskErrorKind.AuthExpired, "123 自动续期失败，请重新登录或粘贴 authorToken。");
            }
        }

        current = await RenewSharedAsync(current, current.AccessToken, token).ConfigureAwait(false);
        try
        {
            var doc = await ExecuteAuthorizedOnceAsync(current, method, url, signPath, jsonBody, userAgent, token).ConfigureAwait(false);
            return (current, doc);
        }
        catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired)
        {
            BlockAutoLogin(current);
            throw Error(NetdiskErrorKind.AuthExpired, "123 自动续期失败，请重新登录或粘贴 authorToken。");
        }
    }

    private async Task<JsonDocument> ExecuteAuthorizedOnceAsync(
        Pan123Session session,
        HttpMethod method,
        string url,
        string signPath,
        string? jsonBody,
        string userAgent,
        CancellationToken token)
    {
        using var req = CreateAuthorizedRequest(method, url, signPath, session.AccessToken, session.LoginUuid, jsonBody, userAgent);
        var (status, _, body) = await SendRawAsync(req, token).ConfigureAwait(false);
        if (status == 401)
            throw Error(NetdiskErrorKind.AuthExpired, "123 登录已失效，请重新登录。", 401);
        if (status == 429)
            throw Error(NetdiskErrorKind.RateLimited, "123 请求过于频繁，请稍后重试。", 429);
        if (status >= 500)
            throw Error(NetdiskErrorKind.NetworkError, "123 服务暂时不可用，请稍后重试。", status);
        if (status is < 200 or >= 300)
            throw Error(NetdiskErrorKind.Unknown, "123 请求失败。", status);

        var doc = ParseJson(body, "123 响应格式无效。");
        var code = GetInt(doc.RootElement, "code", -1);
        if (ExpiredCodes.Contains(code))
        {
            doc.Dispose();
            throw Error(NetdiskErrorKind.AuthExpired, "123 登录已失效，请重新登录。", code);
        }
        if (RateLimitCodes.Contains(code))
        {
            doc.Dispose();
            throw Error(NetdiskErrorKind.RateLimited, "123 请求过于频繁，请稍后重试。", code);
        }
        if (code != 0)
        {
            var msg = GetString(doc.RootElement, "message");
            doc.Dispose();
            throw Error(NetdiskErrorKind.Unknown, SafeMessage(msg, $"123 请求失败（{code}）。"), code);
        }
        return doc;
    }

    private async Task<Pan123Session> RenewSharedAsync(Pan123Session owner, string rejectedToken, CancellationToken token)
    {
        var key = owner.LoginUuid;
        Task<Pan123Session> shared;
        lock (_renewLock)
        {
            if (_renewing.TryGetValue(key, out var existing))
            {
                shared = existing.Task;
            }
            else
            {
                var task = PerformRenewalAsync(owner, rejectedToken);
                _renewing[key] = (owner, task);
                shared = task;
                _ = task.ContinueWith(_ =>
                {
                    lock (_renewLock)
                    {
                        if (_renewing.TryGetValue(key, out var current) && ReferenceEquals(current.Task, task))
                            _renewing.Remove(key);
                    }
                }, TaskScheduler.Default);
            }
        }
        return await shared.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<Pan123Session> PerformRenewalAsync(Pan123Session owner, string rejectedToken)
    {
        try
        {
            var jwt = await RequestPasswordTokenAsync(owner.Username, owner.Password, owner.LoginUuid, CancellationToken.None).ConfigureAwait(false);
            var (_, userId) = await FetchUserInfoByTokenAsync(jwt, owner.LoginUuid, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(owner.UserId) && !string.IsNullOrEmpty(userId) && owner.UserId != userId)
                throw Error(NetdiskErrorKind.AuthExpired, "123 自动续期账号校验不一致。");
            var updated = owner.WithAccessToken(jwt, userId, autoLoginBlocked: false);
            SessionRefreshed?.Invoke(updated);
            return updated;
        }
        catch (Exception)
        {
            BlockAutoLogin(owner);
            throw Error(NetdiskErrorKind.AuthExpired, "123 自动续期失败，请重新登录或粘贴 authorToken。");
        }
    }

    private void BlockAutoLogin(Pan123Session owner)
    {
        var blocked = owner.WithAutoLoginBlocked(true);
        SessionRefreshed?.Invoke(blocked);
    }

    private HttpRequestMessage CreateAuthorizedRequest(
        HttpMethod method,
        string url,
        string signPath,
        string accessToken,
        string loginUuid,
        string? jsonBody,
        string userAgent = WebUserAgent)
    {
        var req = new HttpRequestMessage(method, url);
        var (authKey, authValue) = MakeSign(signPath, UtcNow.ToUnixTimeSeconds());
        req.Headers.TryAddWithoutValidation("platform", "web");
        req.Headers.TryAddWithoutValidation("app-version", "3");
        req.Headers.TryAddWithoutValidation("authorization", "Bearer " + accessToken);
        req.Headers.TryAddWithoutValidation("loginuuid", loginUuid);
        req.Headers.TryAddWithoutValidation("auth-key", authKey);
        req.Headers.TryAddWithoutValidation("auth-value", authValue);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<(int Status, string? RetryAfter, string Body)> SendRawAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var retryAfter = resp.Headers.TryGetValues("Retry-After", out var vals) ? vals.FirstOrDefault() : null;
        var body = await ReadBoundedStringAsync(resp, MaxJsonBytes, token).ConfigureAwait(false);
        return ((int)resp.StatusCode, retryAfter, body);
    }

    private static async Task<string> ReadBoundedStringAsync(HttpResponseMessage response, int maxBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
            throw Error(NetdiskErrorKind.Unknown, "123 响应体过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buf, token).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw Error(NetdiskErrorKind.Unknown, "123 响应体过大。");
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonDocument ParseJson(string raw, string fallbackMessage)
    {
        try { return JsonDocument.Parse(raw); }
        catch (JsonException) { throw Error(NetdiskErrorKind.Unknown, fallbackMessage); }
    }

    private static JsonElement RequireDataObject(JsonElement root, string message)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw Error(NetdiskErrorKind.Unknown, message);
        return data;
    }

    private static List<JsonElement> ExtractInfoList(JsonElement data)
    {
        JsonElement raw = default;
        if (data.TryGetProperty("InfoList", out var upper)) raw = upper;
        else if (data.TryGetProperty("infoList", out var lower)) raw = lower;
        else return [];

        if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("list", out var nested))
            raw = nested;
        if (raw.ValueKind != JsonValueKind.Array) return [];
        var list = new List<JsonElement>(raw.GetArrayLength());
        foreach (var item in raw.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object) list.Add(item);
        }
        return list;
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var node)) return "";
        return node.ValueKind switch
        {
            JsonValueKind.String => node.GetString() ?? "",
            JsonValueKind.Number => node.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static string FirstNonEmpty(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            var v = GetString(obj, n);
            if (!string.IsNullOrEmpty(v)) return v;
        }
        return "";
    }

    private static int GetInt(JsonElement obj, string name, int fallback = 0)
    {
        var raw = GetString(obj, name);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    private static long GetLong(JsonElement obj, string name, long fallback = 0)
    {
        var raw = GetString(obj, name);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    private static bool GetBool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var node)) return false;
        return node.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => node.TryGetInt32(out var n) && n != 0,
            JsonValueKind.String => node.GetString() is "true" or "1",
            _ => false
        };
    }

    private static string SafeMessage(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 120) return fallback;
        if (raw.Contains("token", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("bearer", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("password", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("http://", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("https://", StringComparison.OrdinalIgnoreCase))
            return fallback;
        return raw.Trim();
    }

    private static NetdiskException Error(NetdiskErrorKind kind, string message, int code = 0) =>
        new(NetdiskProviderKind.Pan123, kind, message, code);

    private static string SerializeCleanup(CleanupPayload payload) => JsonSerializer.Serialize(payload);

    private sealed class CleanupPayload
    {
        public string FolderId { get; set; } = "";
        public string Name { get; set; } = "";
        public string RootFolderId { get; set; } = "";
    }

    private sealed class RefreshPayload
    {
        public string FileId { get; set; } = "";
        public string FileName { get; set; } = "";
        public long Size { get; set; }
        public string S3KeyFlag { get; set; } = "";
        public string Etag { get; set; } = "";
        public string FolderId { get; set; } = "";
        public string FolderName { get; set; } = "";
    }

    private sealed record SavedFileInfo(string FileId, string FileName, long Size, string S3KeyFlag, string Etag);
}

public sealed class Pan123NetdiskProvider(Pan123Client client, Pan123SessionStore store) : INetdiskProvider
{
    public NetdiskProviderKind Kind => NetdiskProviderKind.Pan123;
    public bool SupportsCloudDelete => true;

    public async Task<NetdiskAccountInfo> GetAccountInfoAsync(CancellationToken token)
    {
        var session = RequireSession();
        var info = await client.GetAccountInfoAsync(session, token).ConfigureAwait(false);
        store.SaveCachedAccountInfo(info);
        return info;
    }

    public Task<NetdiskShareListing> ListShareAsync(NetdiskShareLink link, string? directoryPath, CancellationToken token) =>
        client.ListShareAsync(link, directoryPath, store.Load(), token);

    public Task<NetdiskResolvedDownload> ResolveDownloadAsync(NetdiskShareFile file, CancellationToken token) =>
        client.ResolveDownloadAsync(RequireSession(), file, token);

    public Task<NetdiskResolvedDownload> RefreshDownloadAsync(NetdiskResolvedDownload previous, CancellationToken token) =>
        client.RefreshDownloadAsync(RequireSession(), previous, token);

    public Task<bool> DeleteOwnedAsync(string cleanupToken, CancellationToken token) =>
        client.DeleteTemporaryFolderAsync(RequireSession(), cleanupToken, token);

    private Pan123Session RequireSession() =>
        store.Load() is { IsReusable: true } s
            ? s
            : throw new NetdiskException(NetdiskProviderKind.Pan123, NetdiskErrorKind.AuthRequired, "请先登录 123 网盘。");
}
