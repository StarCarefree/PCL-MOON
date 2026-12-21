using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.Launcher;

/// <summary>User-authorized Quark open-platform session. ToString never includes tokens.</summary>
public sealed class QuarkOpenSession
{
    internal string AccessToken { get; }
    internal string RefreshToken { get; }
    public string DeviceId { get; }
    public long AccessExpiresAt { get; }
    public long RefreshExpiresAt { get; }

    public QuarkOpenSession(string accessToken, string refreshToken, string deviceId, long accessExpiresAt, long refreshExpiresAt)
    {
        AccessToken = accessToken ?? "";
        RefreshToken = refreshToken ?? "";
        DeviceId = deviceId ?? "";
        AccessExpiresAt = accessExpiresAt;
        RefreshExpiresAt = refreshExpiresAt;
    }

    public bool HasRefreshableToken => AccessToken.Length > 0 && RefreshToken.Length > 0;
    public bool IsReusable => HasRefreshableToken &&
        (RefreshExpiresAt == 0 || RefreshExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public override string ToString() => "QuarkOpenSession";

    public bool Matches(string accessToken, string refreshToken)
    {
        var access = Encoding.UTF8.GetBytes(AccessToken);
        var refresh = Encoding.UTF8.GetBytes(RefreshToken);
        var expectedAccess = Encoding.UTF8.GetBytes(accessToken ?? "");
        var expectedRefresh = Encoding.UTF8.GetBytes(refreshToken ?? "");
        var sameAccess = access.Length == expectedAccess.Length && CryptographicOperations.FixedTimeEquals(access, expectedAccess);
        var sameRefresh = refresh.Length == expectedRefresh.Length && CryptographicOperations.FixedTimeEquals(refresh, expectedRefresh);
        return sameAccess && sameRefresh;
    }
}

/// <summary>Authorize-page handle. ToString never includes the page code.</summary>
public sealed class QuarkAuthorizeStart
{
    public string PageUrl { get; }
    internal string PageCode { get; }
    public string DeviceId { get; }
    public string ClientDeviceId { get; }

    public QuarkAuthorizeStart(string pageUrl, string pageCode, string deviceId, string clientDeviceId = "")
    {
        PageUrl = pageUrl;
        PageCode = pageCode;
        DeviceId = deviceId ?? "";
        ClientDeviceId = clientDeviceId ?? "";
    }

    public override string ToString() => "QuarkAuthorizeStart";
}

public sealed class QuarkOwnedDownload
{
    public QuarkDownload Download { get; }
    public QuarkOpenSession Session { get; }
    public bool SavedToDrive { get; }
    /// <summary>Exact archive size from the selected share file; zero when not supplied.</summary>
    public long ExpectedSize { get; }
    public string OwnedFid { get; }
    public bool ReusedExisting { get; }

    public QuarkOwnedDownload(
        QuarkDownload download,
        QuarkOpenSession session,
        bool savedToDrive = true,
        long expectedSize = 0,
        string ownedFid = "",
        bool reusedExisting = false)
    {
        Download = download;
        Session = session;
        SavedToDrive = savedToDrive;
        ExpectedSize = expectedSize;
        OwnedFid = ownedFid ?? "";
        ReusedExisting = reusedExisting;
    }

    public override string ToString() => Download.FileName;
}

public sealed class QuarkAccountInfo
{
    public string UserId { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public string VipType { get; set; } = "";
    public long VipExpiresIn { get; set; }
    public long UsedBytes { get; set; }
    public long CapacityBytes { get; set; }
    public string SkillVipUrl { get; set; } = "";

    public long RemainingBytes => CapacityBytes > UsedBytes ? CapacityBytes - UsedBytes : 0L;
    public bool IsVip => !string.IsNullOrWhiteSpace(VipType) && !VipType.Equals("NORMAL", StringComparison.OrdinalIgnoreCase);

    public string DisplayVipType => VipType.ToUpperInvariant() switch
    {
        "SUPER_VIP" or "SVIP" => "超级会员",
        "VIP" => "会员",
        "SVIP_PLUS" or "SVIP+" => "SVIP+",
        _ => "普通用户"
    };
}

public sealed class QuarkOpenException : InvalidOperationException
{
    public bool SavedToDrive { get; }
    public int ErrorCode { get; }
    public string? MemberHint { get; }
    public string? VipUrl { get; }

    public QuarkOpenException(
        string message,
        bool savedToDrive = false,
        int errorCode = 0,
        string? memberHint = null,
        string? vipUrl = null) : base(message)
    {
        SavedToDrive = savedToDrive;
        ErrorCode = errorCode;
        MemberHint = memberHint;
        VipUrl = vipUrl;
    }
}

/// <summary>
/// User OAuth against the published Quark open platform, then save one owned file and download it.
/// Does not read browser cookies, does not send save_all, and does not use fr=pc.
/// </summary>
public sealed class QuarkOpenClient
{
    public const string Gateway = "https://open-api-drive.quark.cn";
    public const string ClientId = "third_party_agent";
    public const string OAuthScope = "clouddrive.base clouddrive.netdisk";
    public const string AgentId = "mooncl";
    public const string DeviceName = "PCL-MOON";
    public const long MaxSaveBytes = 512L * 1024 * 1024;
    public const bool SupportsCloudDelete = true;

    private const string SignKey = "cf134812e2de4032bd1cb7c3727e84b3";
    private const string FolderName = "PCL-MOON";
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const string SingleDownloadPath = "/open/v1/file/get_download_url";
    private const string BatchDownloadPath = "/open/v1/file/multi_get_download_url";
    private const string DeleteFilePath = "/open/v1/file/delete";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly QuarkPackClient _packs;
    private QuarkOpenSession? _session;
    private string? _cachedFolderFid;
    private string? _cachedFolderDeviceId;

    /// <summary>Persist rotated credentials immediately, even if a later save/download fails.</summary>
    public event Action<QuarkOpenSession>? SessionRefreshed;

    public QuarkOpenClient(HttpClient http) : this(http, new QuarkPackClient(http)) { }

    public QuarkOpenClient(HttpClient http, QuarkPackClient packs)
    {
        _http = http;
        _packs = packs;
    }

    public static string Sign(string method, string path, string timestamp) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(method + "&" + path + "&" + timestamp + "&" + SignKey))).ToLowerInvariant();

    public static bool IsDownloadUrlExpiringSoon(string? url, TimeSpan? leadTime = null)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var leadSeconds = (long)(leadTime ?? TimeSpan.FromMinutes(5)).TotalSeconds;
        var query = ParseQuery(uri.Query);
        if (query.TryGetValue("auth_key", out var authKey) && !string.IsNullOrEmpty(authKey))
        {
            var sep = authKey.IndexOf('-');
            var tsPart = sep > 0 ? authKey[..sep] : authKey;
            if (long.TryParse(tsPart, out var authExpiry) && authExpiry > 0)
                return now + leadSeconds >= authExpiry;
        }
        if ((query.TryGetValue("Expires", out var expires) || query.TryGetValue("expires", out expires))
            && long.TryParse(expires, out var expUnix) && expUnix > 0)
        {
            return now + leadSeconds >= expUnix;
        }
        return false;
    }

    public Task<QuarkAuthorizeStart> BeginAuthorizeAsync(CancellationToken token) =>
        BeginAuthorizeAsync("pcl-moon-" + Guid.NewGuid().ToString("N"), token);

    public async Task<QuarkAuthorizeStart> BeginAuthorizeAsync(string clientDeviceId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(clientDeviceId))
            clientDeviceId = "pcl-moon-" + Guid.NewGuid().ToString("N");
        try
        {
            using var document = await CallAsync(HttpMethod.Post, "/agent/v1/get_authorize_page_url", null,
                new
                {
                    client_device_id = clientDeviceId,
                    device_name = DeviceName,
                    agent_id = AgentId,
                    client_id = ClientId,
                    work_dir = FolderName,
                    is_cloud_agent = "false",
                    is_unsure_agent = "false"
                }, token, null, false).ConfigureAwait(false);
            var data = Data(document);
            var page = Text(data, "authorize_page_url");
            if (!QuarkClientLaunch.IsAuthorizePage(page) || page.Length > 2048)
                throw new QuarkOpenException("夸克授权页地址无效。未保存令牌。");
            var code = Text(data, "page_code");
            var device = Text(data, "device_id");
            return new QuarkAuthorizeStart(page, code, device, clientDeviceId);
        }
        catch (Exception ex) when (ex is not QuarkOpenException and not OperationCanceledException and not TimeoutException)
        {
            throw new QuarkOpenException("无法请求夸克授权页。未保存令牌。");
        }
    }

    public async Task<QuarkOpenSession?> PollAsync(QuarkAuthorizeStart start, CancellationToken token)
    {
        if (start is null || string.IsNullOrEmpty(start.PageCode)) throw new QuarkOpenException("夸克授权尚未开始。");
        try
        {
            using var polled = await CallAsync(HttpMethod.Get, "/agent/v1/oauth/get_aac_by_pagecode", null, null, token,
                new Dictionary<string, string> { ["page_code"] = start.PageCode }, false).ConfigureAwait(false);
            var data = Data(polled);
            // 优先认 agent_auth_code，避免因服务端 status 字段取值变化丢弃已下发的授权码。
            if (!data.TryGetProperty("agent_auth_code", out var codeNode) || codeNode.ValueKind != JsonValueKind.String)
                return null;
            var code = codeNode.GetString();
            if (string.IsNullOrEmpty(code)) return null;
            return await ExchangeAuthCodeAsync(code, start.ClientDeviceId, start.DeviceId, token).ConfigureAwait(false);
        }
        catch (QuarkOpenException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch { throw new QuarkOpenException("夸克授权结果无效。未保存令牌。"); }
    }

    public async Task<QuarkOpenSession> ExchangeAuthCodeAsync(string agentAuthCode, string clientDeviceId, string deviceId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(agentAuthCode))
            throw new QuarkOpenException("授权码不能为空。");
        try
        {
            var query = new Dictionary<string, string>
            {
                ["agent_auth_code"] = agentAuthCode.Trim(),
                ["client_device_id"] = clientDeviceId ?? "",
                ["device_name"] = DeviceName,
                ["agent_id"] = AgentId,
                ["work_dir"] = FolderName
            };
            using var exchanged = await CallAsync(HttpMethod.Get, "/agent/v1/oauth/agent_auth_code", null, null, token, query, false).ConfigureAwait(false);
            return SessionFrom(Data(exchanged), deviceId);
        }
        catch (QuarkOpenException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch { throw new QuarkOpenException("授权码换取令牌失败，请检查授权码是否有效或已过期。"); }
    }

    public async Task<QuarkAccountInfo> GetAccountInfoAsync(QuarkOpenSession session, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken)
            throw new QuarkOpenException("尚未授权夸克网盘。");
        _session = await EnsureFreshAsync(session, token).ConfigureAwait(false);
        using var userDoc = await CallAsync(HttpMethod.Get, "/open/v1/user/info", _session, null, token, null, true).ConfigureAwait(false);
        var userData = Data(userDoc);
        var info = new QuarkAccountInfo
        {
            UserId = OptionalText(userData, "user_id"),
            Nickname = OptionalText(userData, "nickname"),
            AvatarUrl = SafeHttpsUrl(OptionalText(userData, "avatar_url")) ?? "",
            SkillVipUrl = SafeQuarkVipUrl(OptionalText(userData, "skill_vip_url")) ?? ""
        };
        try
        {
            using var vipDoc = await CallAsync(HttpMethod.Get, "/open/v1/user/get_vip_info", _session, null, token, null, true).ConfigureAwait(false);
            var vipData = Data(vipDoc);
            info.VipType = OptionalText(vipData, "vip_type");
            if (vipData.TryGetProperty("expires_in", out var exp) && exp.TryGetInt64(out var expVal)) info.VipExpiresIn = expVal;
            if (vipData.TryGetProperty("used", out var used) && used.TryGetInt64(out var usedVal)) info.UsedBytes = usedVal;
            if (vipData.TryGetProperty("capacity", out var cap) && cap.TryGetInt64(out var capVal)) info.CapacityBytes = capVal;
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (QuarkOpenException) { }
        return info;
    }

    public async Task RevokeAsync(QuarkOpenSession session, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken) return;
        try
        {
            using var _ = await CallAsync(HttpMethod.Post, "/api/v3/oauth_access_token/revoke_auth", session, new { }, token, null, false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (QuarkOpenException) { }
        finally
        {
            _cachedFolderFid = null;
            _cachedFolderDeviceId = null;
        }
    }

    public async Task<bool> DeleteOwnedFileAsync(QuarkOpenSession session, string ownedFid, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken)
            throw new QuarkOpenException("尚未授权夸克网盘。");
        if (string.IsNullOrWhiteSpace(ownedFid))
            throw new QuarkOpenException("网盘文件身份无效，已取消删除。");
        _session = await EnsureFreshAsync(session, token).ConfigureAwait(false);
        try
        {
            using var document = await CallAsync(HttpMethod.Post, DeleteFilePath, _session,
                new { fid_list = new[] { ownedFid } }, token, null, true).ConfigureAwait(false);
            var code = BusinessCode(document.RootElement);
            if (code is 0 or 21001) return true;
            throw BusinessError(document.RootElement, code);
        }
        catch (QuarkOpenException ex) when (ex.ErrorCode == 21001)
        {
            return true;
        }
    }

    public async Task<QuarkShareListing> ListShareAsync(QuarkOpenSession session, string shareUrl, string? directoryPath, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken)
            throw new QuarkOpenException("尚未授权夸克网盘。");
        if (!QuarkPackClient.TryParseShareUrl(shareUrl, out var pwdId, out var passcode))
            throw new QuarkOpenException("夸克分享地址无效。");
        var parts = QuarkPackClient.ValidateDirectory(directoryPath);
        _session = await EnsureFreshAsync(session, token).ConfigureAwait(false);

        using var detailDoc = await CallAsync(HttpMethod.Post, "/open/v1/share/detail", _session,
            new { pwd_id = pwdId, passcode, page = 1, size = 100, force = 0 },
            token,
            new Dictionary<string, string> { ["pr"] = "ucpro", ["fr"] = "third" },
            true).ConfigureAwait(false);
        var detailData = Data(detailDoc);
        var stoken = detailData.TryGetProperty("token_info", out var tokenInfo) && tokenInfo.ValueKind == JsonValueKind.Object
            ? OptionalText(tokenInfo, "stoken")
            : "";
        if (string.IsNullOrEmpty(stoken))
            throw new QuarkOpenException("分享详情中缺少 stoken，请稍后重试。");

        var parent = "0";
        for (var depth = 0; depth < parts.Length; depth++)
        {
            var match = await FindShareNamedAsync(pwdId, stoken, parent, parts[depth], token).ConfigureAwait(false);
            if (!match.TryGetProperty("dir", out var dirNode) || dirNode.ValueKind != JsonValueKind.True)
                throw new QuarkOpenException("分享路径不是目录。");
            parent = Text(match, "fid");
        }

        var entries = new List<QuarkShareEntry>();
        var truncated = false;
        var scanned = 0;
        for (var page = 1; ; page++)
        {
            var query = new Dictionary<string, string>
            {
                ["pwd_id"] = pwdId,
                ["stoken"] = stoken,
                ["pdir_fid"] = parent,
                ["_page"] = page.ToString(),
                ["_size"] = "100",
                ["_fetch_total"] = "1",
                ["_fetch_share"] = "1",
                ["pr"] = "ucpro",
                ["fr"] = "third"
            };
            using var pageDoc = await CallAsync(HttpMethod.Get, "/open/v1/share/page_detail", _session, null, token, query, true).ConfigureAwait(false);
            var list = Data(pageDoc).GetProperty("list");
            var count = list.GetArrayLength();
            scanned += count;
            if (count > 100 || scanned > 10000) throw new QuarkOpenException("分享文件列表过大或无效。");
            foreach (var item in list.EnumerateArray())
            {
                if (entries.Count >= QuarkShareListing.MaxEntries) { truncated = true; break; }
                var name = OptionalText(item, "file_name");
                if (name.Length == 0 || !QuarkPackClient.IsSafeName(name)) continue;
                if (!item.TryGetProperty("dir", out var childDir) || childDir.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                var directory = childDir.GetBoolean();
                long size = 0;
                if (!directory && item.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out var parsed) && parsed > 0) size = parsed;
                var relative = parts.Length == 0 ? name : string.Join("/", parts) + "/" + name;
                QuarkShareFile? shareFile = null;
                if (!directory)
                {
                    var fid = OptionalText(item, "fid");
                    var shareFidToken = OptionalText(item, "share_fid_token");
                    if (fid.Length > 0 && shareFidToken.Length > 0)
                        shareFile = new QuarkShareFile(pwdId, stoken, fid, shareFidToken, name, size);
                }
                entries.Add(new QuarkShareEntry(name, relative, directory, size, shareFile));
            }
            if (entries.Count >= QuarkShareListing.MaxEntries)
            {
                truncated = truncated || count == 100;
                break;
            }
            if (count < 100) break;
            if (page >= 100) { truncated = true; break; }
        }
        return new QuarkShareListing(parts.Length == 0 ? "" : string.Join("/", parts), truncated, entries);
    }

    public async Task<QuarkOwnedDownload> ResolveOwnedAsync(QuarkOpenSession session, string shareUrl, string sharePath, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken) throw new QuarkOpenException("尚未授权夸克网盘，没有转存或下载。");
        try
        {
            _session = await EnsureFreshAsync(session, token).ConfigureAwait(false);
            var file = await _packs.LocateAsync(shareUrl, sharePath, token).ConfigureAwait(false);
            return await ResolveOwnedCoreAsync(file, token).ConfigureAwait(false);
        }
        catch (QuarkOpenException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch { throw new QuarkOpenException("夸克网盘下载失败。没有转存整个分享。"); }
    }

    public async Task<QuarkOwnedDownload> ResolveOwnedAsync(QuarkOpenSession session, QuarkShareFile file, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken) throw new QuarkOpenException("尚未授权夸克网盘，没有转存或下载。");
        if (file is null || string.IsNullOrEmpty(file.Fid) || string.IsNullOrEmpty(file.ShareFidToken))
            throw new QuarkOpenException("分享文件身份无效，已停止转存。");
        try
        {
            _session = await EnsureFreshAsync(session, token).ConfigureAwait(false);
            return await ResolveOwnedCoreAsync(file, token).ConfigureAwait(false);
        }
        catch (QuarkOpenException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch { throw new QuarkOpenException("夸克网盘下载失败。没有转存整个分享。"); }
    }

    public async Task<QuarkOwnedDownload> RefreshDownloadAsync(QuarkOpenSession session, string ownedFid, string fileName, long expectedSize, CancellationToken token)
    {
        if (session is null || !session.HasRefreshableToken)
            throw new QuarkOpenException("尚未授权夸克网盘，无法刷新下载链接。");
        if (string.IsNullOrWhiteSpace(ownedFid))
            throw new QuarkOpenException("网盘文件身份无效，无法刷新下载链接。");
        _session = await EnsureFreshAsync(session, token).ConfigureAwait(false);
        var synthetic = new QuarkShareFile("", "", ownedFid, "", fileName, expectedSize);
        var refreshed = await DownloadForAsync(ownedFid, synthetic, token, savedToDrive: false, allowAutoRenamedName: true).ConfigureAwait(false);
        return new QuarkOwnedDownload(refreshed, _session, savedToDrive: false, expectedSize: expectedSize, ownedFid: ownedFid, reusedExisting: true);
    }

    private async Task<QuarkOwnedDownload> ResolveOwnedCoreAsync(QuarkShareFile file, CancellationToken token)
    {
        if (file.Size <= 0)
            throw new QuarkOpenException("无法确认这是单个可转存的整合包，已停止。没有转存整个分享。");

        var savedToDrive = false;
        try
        {
            var folder = await GetOrCreateFolderAsync(token).ConfigureAwait(false);

            // 转存前查重，避免重复转存占用网盘空间。
            var existingFid = await TryFindExistingBeforeSaveAsync(file, folder, token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(existingFid))
            {
                try
                {
                    var reused = await DownloadForAsync(existingFid, file, token, savedToDrive: false).ConfigureAwait(false);
                    return new QuarkOwnedDownload(reused, _session!, savedToDrive: false, expectedSize: file.Size, ownedFid: existingFid, reusedExisting: true);
                }
                catch (QuarkOpenException ex) when (ex.ErrorCode is not (23018 or 11001 or 31001))
                {
                    // 已存在文件若失效或不可下载，回退到正常转存流程。
                }
            }

            JsonElement saved;
            try
            {
                saved = await SaveOneAsync(file, folder, token).ConfigureAwait(false);
            }
            catch (QuarkOpenException ex) when (ex.ErrorCode == 41017)
            {
                // Quark rejects copying your own share; its selected FID is already owned.
                var original = await DownloadForAsync(file.Fid, file, token, savedToDrive: false).ConfigureAwait(false);
                return new QuarkOwnedDownload(original, _session!, savedToDrive: false, expectedSize: file.Size, ownedFid: file.Fid, reusedExisting: false);
            }
            var ownedFid = await OwnedFidAsync(saved, file, folder, token).ConfigureAwait(false);
            savedToDrive = true;
            var download = await DownloadForAsync(ownedFid, file, token, savedToDrive: true, allowAutoRenamedName: true).ConfigureAwait(false);
            return new QuarkOwnedDownload(download, _session!, savedToDrive: true, expectedSize: file.Size, ownedFid: ownedFid, reusedExisting: false);
        }
        catch (QuarkOpenException ex) when (savedToDrive && !ex.SavedToDrive)
        {
            throw new QuarkOpenException(ex.Message, savedToDrive: true, errorCode: ex.ErrorCode, memberHint: ex.MemberHint, vipUrl: ex.VipUrl);
        }
    }

    private async Task<JsonElement> FindShareNamedAsync(string pwdId, string stoken, string parent, string name, CancellationToken token)
    {
        JsonElement? match = null;
        var entries = 0;
        for (var page = 1; ; page++)
        {
            var query = new Dictionary<string, string>
            {
                ["pwd_id"] = pwdId,
                ["stoken"] = stoken,
                ["pdir_fid"] = parent,
                ["_page"] = page.ToString(),
                ["_size"] = "100",
                ["_fetch_total"] = "1",
                ["_fetch_share"] = "1",
                ["pr"] = "ucpro",
                ["fr"] = "third"
            };
            using var listing = await CallAsync(HttpMethod.Get, "/open/v1/share/page_detail", _session, null, token, query, true).ConfigureAwait(false);
            var list = Data(listing).GetProperty("list");
            var count = list.GetArrayLength();
            entries += count;
            if (count > 100 || entries > 10000) throw new QuarkOpenException("分享文件列表过大或无效。");
            foreach (var item in list.EnumerateArray())
            {
                if (!string.Equals(OptionalText(item, "file_name"), name, StringComparison.Ordinal)) continue;
                if (match.HasValue) throw new QuarkOpenException("分享路径存在重名目录。");
                match = item.Clone();
            }
            if (count < 100) break;
            if (page >= 100 || entries >= 10000) throw new QuarkOpenException("分享文件列表过大或无效。");
        }
        return match ?? throw new QuarkOpenException("未找到指定的分享目录。");
    }

    private async Task<string?> TryFindExistingBeforeSaveAsync(QuarkShareFile file, string folderFid, CancellationToken token)
    {
        try
        {
            var found = await MatchSavedFolderAsync(file, folderFid, allowAutoRenamed: false, token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(found)) return found;
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (QuarkOpenException) { }

        if (!string.IsNullOrEmpty(file.PwdId) && !string.IsNullOrEmpty(file.Stoken))
        {
            try
            {
                using var saveDirDoc = await CallAsync(HttpMethod.Post, "/open/v1/share/save_as_dir", _session,
                    new { pwd_id = file.PwdId, stoken = file.Stoken }, token, null, true).ConfigureAwait(false);
                var pdirFid = OptionalText(Data(saveDirDoc), "pdir_fid");
                if (!string.IsNullOrEmpty(pdirFid) && !string.Equals(pdirFid, folderFid, StringComparison.Ordinal))
                {
                    var found = await MatchSavedFolderAsync(file, pdirFid, allowAutoRenamed: false, token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (TimeoutException) { throw; }
            catch (QuarkOpenException) { }
        }
        return null;
    }

    private async Task<QuarkOpenSession> EnsureFreshAsync(QuarkOpenSession session, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (session.RefreshExpiresAt > 0 && now >= session.RefreshExpiresAt)
            throw new QuarkOpenException("夸克授权已失效，请重新授权。");
        if (session.AccessExpiresAt == 0 || session.AccessExpiresAt - 60_000 > now) return session;
        return await RefreshAsync(session, token).ConfigureAwait(false);
    }

    private async Task<QuarkOpenSession> RefreshAsync(QuarkOpenSession session, CancellationToken token)
    {
        using var document = await CallAsync(HttpMethod.Post, "/agent/v1/oauth/access_token/rotate", null,
            new { refresh_token = session.RefreshToken, device_id = session.DeviceId }, token, null, false).ConfigureAwait(false);
        var refreshed = SessionFrom(Data(document), session.DeviceId);
        _session = refreshed;
        SessionRefreshed?.Invoke(refreshed);
        return refreshed;
    }

    private async Task<string> GetOrCreateFolderAsync(CancellationToken token)
    {
        var deviceId = _session?.DeviceId ?? "";
        if (!string.IsNullOrEmpty(_cachedFolderFid) && string.Equals(_cachedFolderDeviceId, deviceId, StringComparison.Ordinal))
            return _cachedFolderFid;
        using var document = await CallAsync(HttpMethod.Post, "/open/v1/dir", _session,
            new { dir_path = FolderName, pdir_fid = "0" }, token, null, true).ConfigureAwait(false);
        var fid = Text(Data(document), "fid");
        _cachedFolderFid = fid;
        _cachedFolderDeviceId = deviceId;
        return fid;
    }

    private async Task<JsonElement> SaveOneAsync(QuarkShareFile file, string folderFid, CancellationToken token)
    {
        if (string.IsNullOrEmpty(file.Fid) || string.IsNullOrEmpty(file.ShareFidToken))
            throw new QuarkOpenException("分享文件身份无效，已停止转存。");
        using var document = await CallAsync(HttpMethod.Post, "/open/v1/share/saveas", _session,
            new
            {
                pwd_id = file.PwdId,
                stoken = file.Stoken,
                to_pdir_fid = folderFid,
                fid_list = new[] { file.Fid },
                fid_token_list = new[] { file.ShareFidToken }
            }, token, null, true).ConfigureAwait(false);
        return Data(document).Clone();
    }

    private async Task<string> OwnedFidAsync(JsonElement saved, QuarkShareFile file, string folderFid, CancellationToken token)
    {
        var current = saved;
        folderFid = SavedFolder(current, folderFid);
        var hasTask = current.TryGetProperty("task_id", out var taskNode)
            && taskNode.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(taskNode.GetString());
        var status = Int(current, "status", hasTask ? 0 : 2);
        if (status is 0 or 1)
        {
            var taskId = Text(current, "task_id");
            for (var attempt = 0; attempt < 24; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                using var document = await CallAsync(HttpMethod.Post, "/open/v1/task/query", _session,
                    new { task_id = taskId }, token, null, true).ConfigureAwait(false);
                current = Data(document).Clone();
                folderFid = SavedFolder(current, folderFid);
                status = Int(current, "status", -1);
                if (status is 0 or 1) continue;
                break;
            }
        }
        if (status != 2) throw new QuarkOpenException("夸克转存未完成，没有下载文件。", savedToDrive: false);
        var fid = FirstFid(current);
        if (!string.IsNullOrEmpty(fid)) return fid;
        return await FindSavedAsync(file, folderFid, token).ConfigureAwait(false);
    }

    private static string SavedFolder(JsonElement data, string fallback)
    {
        if (data.TryGetProperty("save_as", out var save) && save.ValueKind == JsonValueKind.Object
            && save.TryGetProperty("to_pdir_fid", out var folder) && folder.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(folder.GetString()))
            return folder.GetString()!; // "0" is a valid destination (root).
        return fallback;
    }

    private async Task<string> FindSavedAsync(QuarkShareFile file, string folderFid, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            var found = await MatchSavedFolderAsync(file, folderFid, allowAutoRenamed: true, token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(found)) return found;
        }
        throw new QuarkOpenException("已转存，但没有找到目标文件，已停止下载。", savedToDrive: true);
    }

    private async Task<string?> MatchSavedFolderAsync(QuarkShareFile file, string folderFid, bool allowAutoRenamed, CancellationToken token)
    {
        JsonElement? cursor = null;
        string? renamedMatch = null;
        for (var page = 0; page < 5; page++)
        {
            object body = cursor is null
                ? new { parent_fid = folderFid, sort = "updated_at:desc", size = 100 }
                : new { parent_fid = folderFid, sort = "updated_at:desc", size = 100, query_cursor = cursor.Value };
            using var document = await CallAsync(HttpMethod.Post, "/open/v1/file/list", _session, body, token, null, true).ConfigureAwait(false);
            var data = Data(document);
            if (data.TryGetProperty("file_list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (IsDirectory(item)) continue;
                    var name = SavedItemName(item);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (item.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out var size) && size != file.Size) continue;
                    if (ParentMismatch(item, "parent_fid", folderFid) || ParentMismatch(item, "pdir_fid", folderFid)) continue;
                    var fid = item.TryGetProperty("fid", out var fidNode) && fidNode.ValueKind == JsonValueKind.String ? fidNode.GetString() : null;
                    if (string.IsNullOrEmpty(fid)) continue;
                    // 列表已按 updated_at:desc 排序，精确同名优先取最新一条。
                    if (string.Equals(name, file.FileName, StringComparison.Ordinal))
                        return fid;
                    if (allowAutoRenamed && renamedMatch is null && IsAutoRenamedMatch(name, file.FileName))
                        renamedMatch = fid;
                }
            }
            if (!data.TryGetProperty("last_page", out var last) || last.ValueKind != JsonValueKind.False
                || !data.TryGetProperty("next_query_cursor", out var next) || next.ValueKind != JsonValueKind.Object)
                return renamedMatch;
            cursor = next.Clone();
        }
        return renamedMatch;
    }

    private static string? SavedItemName(JsonElement item) =>
        item.TryGetProperty("filename", out var filename) && filename.ValueKind == JsonValueKind.String
            ? filename.GetString()
            : item.TryGetProperty("file_name", out var fileName) && fileName.ValueKind == JsonValueKind.String
                ? fileName.GetString()
                : null;

    internal static bool IsAutoRenamedMatch(string actualName, string expectedName)
    {
        if (string.Equals(actualName, expectedName, StringComparison.Ordinal)) return true;
        var ext = Path.GetExtension(expectedName);
        var stem = expectedName[..^ext.Length];
        if (!actualName.EndsWith(ext, StringComparison.Ordinal) || !actualName.StartsWith(stem, StringComparison.Ordinal))
            return false;
        var middle = actualName[stem.Length..^ext.Length];
        return Regex.IsMatch(middle, @"\A ?\([1-9][0-9]{0,3}\)\z", RegexOptions.CultureInvariant);
    }

    private static bool ParentMismatch(JsonElement item, string key, string folderFid)
    {
        if (!item.TryGetProperty(key, out var parent) || parent.ValueKind != JsonValueKind.String) return false;
        var value = parent.GetString();
        // List responses can contain randomized opaque IDs (~...|...), unlike /dir's raw FID.
        return !string.IsNullOrEmpty(value) && !IsOpaqueFid(value) && !IsOpaqueFid(folderFid)
            && !string.Equals(value, folderFid, StringComparison.Ordinal);
    }

    private static bool IsOpaqueFid(string fid) => fid.StartsWith('~') && fid.IndexOf('|') > 1;

    private static bool IsDirectory(JsonElement item)
    {
        if (item.TryGetProperty("dir", out var dir) && dir.ValueKind == JsonValueKind.True) return true;
        if (!item.TryGetProperty("file_type", out var type)) return false;
        if (type.ValueKind == JsonValueKind.Number && type.TryGetInt32(out var number)) return number == 0;
        return type.ValueKind == JsonValueKind.String && type.GetString() == "0";
    }

    private async Task<QuarkDownload> DownloadForAsync(string fid, QuarkShareFile file, CancellationToken token, bool savedToDrive = true, bool allowAutoRenamedName = false)
    {
        if (string.IsNullOrWhiteSpace(fid))
            throw new QuarkOpenException("网盘文件身份无效，已停止下载。", savedToDrive);

        // 批量接口无单文件 50 MiB 限制（get_download_url 对 >50 MiB 会报 23018），优先走批量接口。
        try
        {
            using var document = await CallAsync(HttpMethod.Post, BatchDownloadPath, _session,
                new { fids = new[] { fid } }, token, null, true).ConfigureAwait(false);
            var results = Data(document);
            if (results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != 1
                || results[0].ValueKind != JsonValueKind.Object)
                throw new QuarkOpenException("夸克下载结果不唯一或无效，已停止下载。", savedToDrive);
            return BuildDownloadFromItem(results[0], fid, file, savedToDrive, allowAutoRenamedName);
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (QuarkOpenException ex) when (ex.ErrorCode is 23018 or 11001 or 31001 or 32003 or 32004)
        {
            throw new QuarkOpenException(ex.Message, savedToDrive, ex.ErrorCode, ex.MemberHint, ex.VipUrl);
        }
        catch (QuarkOpenException)
        {
            // 回退到 get_download_url
        }

        using var singleDoc = await CallAsync(HttpMethod.Post, SingleDownloadPath, _session,
            new { fid }, token, null, true).ConfigureAwait(false);
        var singleData = Data(singleDoc);
        if (singleData.ValueKind != JsonValueKind.Object)
            throw new QuarkOpenException("夸克下载结果不唯一或无效，已停止下载。", savedToDrive);
        return BuildDownloadFromItem(singleData, fid, file, savedToDrive, allowAutoRenamedName);
    }

    private QuarkDownload BuildDownloadFromItem(JsonElement data, string fid, QuarkShareFile file, bool savedToDrive, bool allowAutoRenamedName)
    {
        if (IsDirectory(data) || !data.TryGetProperty("fid", out var fidNode) || fidNode.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(fidNode.GetString()))
            throw new QuarkOpenException("网盘文件身份无效，已停止下载。", savedToDrive);
        var returnedFid = fidNode.GetString()!;
        if (!IsOpaqueFid(fid) && !IsOpaqueFid(returnedFid) && !string.Equals(fid, returnedFid, StringComparison.Ordinal))
            throw new QuarkOpenException("网盘文件身份与请求不一致，已停止下载。", savedToDrive);
        if (!data.TryGetProperty("size", out var sizeNode) || sizeNode.ValueKind != JsonValueKind.Number
            || !sizeNode.TryGetInt64(out var size) || size != file.Size)
            throw new QuarkOpenException("网盘文件大小与分享文件不一致，已停止下载。", savedToDrive);
        if (!data.TryGetProperty("file_name", out var nameNode) || nameNode.ValueKind != JsonValueKind.String)
            throw new QuarkOpenException("网盘文件名与分享文件不一致，已停止下载。", savedToDrive);
        var returnedName = nameNode.GetString() ?? "";
        var nameMatches = allowAutoRenamedName
            ? IsAutoRenamedMatch(returnedName, file.FileName)
            : string.Equals(returnedName, file.FileName, StringComparison.Ordinal);
        if (!nameMatches)
            throw new QuarkOpenException("网盘文件名与分享文件不一致，已停止下载。", savedToDrive);
        if (!data.TryGetProperty("download_url", out var urlNode) || urlNode.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(urlNode.GetString(), UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new QuarkOpenException("夸克下载地址无效。", savedToDrive);
        var session = _session ?? throw new QuarkOpenException("夸克授权已丢失。", savedToDrive);
        if (session.AccessToken.Length == 0 || session.AccessToken.IndexOfAny(";,\r\n ".ToCharArray()) >= 0)
            throw new QuarkOpenException("夸克授权无效，请重新授权。", savedToDrive);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = UserAgent,
            ["Referer"] = "https://pan.quark.cn/",
            ["Cookie"] = "x_pan_client_id=" + ClientId + ";x_pan_access_token=" + session.AccessToken
        };
        return new QuarkDownload(uri.AbsoluteUri, file.FileName, headers);
    }

    private static string BuildAuthorizePageUrl(string baseUrl, string serverDeviceId, string clientDeviceId)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return baseUrl;
        var query = ParseQuery(uri.Query);
        query["client_id"] = ClientId;
        query["scope"] = OAuthScope;
        if (!query.ContainsKey("device_id") && !string.IsNullOrEmpty(serverDeviceId))
            query["device_id"] = serverDeviceId;
        query["client_device_id"] = clientDeviceId;
        query["device_name"] = DeviceName;
        query["agent_id"] = AgentId;
        var builder = new UriBuilder(uri)
        {
            Query = string.Join("&", query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)))
        };
        return builder.Uri.AbsoluteUri;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;
        var trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            var key = idx < 0 ? Uri.UnescapeDataString(part) : Uri.UnescapeDataString(part[..idx]);
            var val = idx < 0 ? "" : Uri.UnescapeDataString(part[(idx + 1)..]);
            result[key] = val;
        }
        return result;
    }

    private async Task<JsonDocument> CallAsync(HttpMethod method, string path, QuarkOpenSession? session, object? body,
        CancellationToken token, IReadOnlyDictionary<string, string>? extraQuery, bool allowRefresh)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            var tm = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            var query = new List<string> { "req_id=" + Uri.EscapeDataString(Guid.NewGuid().ToString()) };
            if (session is not null)
            {
                query.Add("access_token=" + Uri.EscapeDataString(session.AccessToken));
                if (session.DeviceId.Length > 0 && path != BatchDownloadPath && path != SingleDownloadPath)
                    query.Add("device_id=" + Uri.EscapeDataString(session.DeviceId));
            }
            if (extraQuery is not null)
                foreach (var pair in extraQuery) query.Add(Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value));
            using var request = new HttpRequestMessage(method, Gateway + path + "?" + string.Join("&", query));
            request.Headers.TryAddWithoutValidation("x-pan-client-id", ClientId);
            request.Headers.TryAddWithoutValidation("x-pan-tm", tm);
            request.Headers.TryAddWithoutValidation("x-pan-token", Sign(method.Method, path, tm));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (session is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxJsonBytes) throw new QuarkOpenException("夸克开放平台响应无效。");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[32768];
            int read;
            while ((read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaxJsonBytes) throw new QuarkOpenException("夸克开放平台响应无效。");
                output.Write(buffer, 0, read);
            }
            JsonDocument document;
            try { document = JsonDocument.Parse(output.ToArray()); }
            catch (JsonException) when (!response.IsSuccessStatusCode)
            {
                throw new QuarkOpenException("夸克开放平台 HTTP 请求失败（" + (int)response.StatusCode + "）。");
            }
            if (allowRefresh && session is not null && AuthExpired(document))
            {
                document.Dispose();
                _session = await RefreshAsync(session, token).ConfigureAwait(false);
                return await CallAsync(method, path, _session, body, token, extraQuery, false).ConfigureAwait(false);
            }
            if (!response.IsSuccessStatusCode)
            {
                var code = BusinessCode(document.RootElement);
                var error = code == 0 ? null : BusinessError(document.RootElement, code);
                document.Dispose();
                if (error is not null) throw error;
                throw new QuarkOpenException("夸克开放平台 HTTP 请求失败（" + (int)response.StatusCode + "）。");
            }
            return document;
        }
        catch (OperationCanceledException)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException("夸克网盘操作已取消。", token);
            throw new TimeoutException("夸克开放平台请求超时。");
        }
        catch (QuarkOpenException) { throw; }
        catch (TimeoutException) { throw; }
        catch { throw new QuarkOpenException("夸克开放平台请求失败。"); }
    }

    private static bool AuthExpired(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty("errno", out var errno) || !errno.TryGetInt32(out var code)) return false;
        return code is 11001 or 31001;
    }

    private static int BusinessCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return 0;
        var errno = Int(root, "errno", 0);
        return errno != 0 ? errno : Int(root, "status", 0);
    }

    private static QuarkOpenException BusinessError(JsonElement root, int code)
    {
        var message = Map(code);
        // Extract only the documented numeric limit, never echo server error_info or tokens.
        if (code == 23018 && root.TryGetProperty("error_info", out var info) && info.ValueKind == JsonValueKind.String)
        {
            var match = Regex.Match(info.GetString() ?? "", @"\Adownload file size limit\[([0-9]{1,18})\]\z", RegexOptions.CultureInvariant);
            if (match.Success && long.TryParse(match.Groups[1].Value, out var limit) && limit > 0)
            {
                var size = limit % (1024 * 1024) == 0 ? (limit / (1024 * 1024)) + " MiB" : limit + " 字节";
                message = "夸克开放平台限制单文件下载大小为 " + size + "，此文件超出限制。请在夸克客户端手动下载后导入。";
            }
        }
        var memberHint = ExtractSafeMemberHint(root);
        var vipUrl = ExtractSafeVipUrl(root);
        return new QuarkOpenException(message, errorCode: code, memberHint: memberHint, vipUrl: vipUrl);
    }

    private static string? ExtractSafeMemberHint(JsonElement root)
    {
        if (!root.TryGetProperty("member_hint", out var node) || node.ValueKind != JsonValueKind.String)
            return null;
        var value = node.GetString()?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 200) return null;
        if (value.Contains("token", StringComparison.OrdinalIgnoreCase)
            || value.Contains("http://", StringComparison.OrdinalIgnoreCase)
            || value.Contains("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        return value;
    }

    private static string? ExtractSafeVipUrl(JsonElement root)
    {
        if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            var url = SafeQuarkVipUrl(OptionalText(meta, "skill_vip_url"));
            if (url is not null) return url;
        }
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var url = SafeQuarkVipUrl(OptionalText(data, "skill_vip_url"));
            if (url is not null) return url;
        }
        return null;
    }

    private static string? SafeHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return uri.AbsoluteUri;
    }

    private static string? SafeQuarkVipUrl(string? url)
    {
        var safe = SafeHttpsUrl(url);
        if (safe is null || !Uri.TryCreate(safe, UriKind.Absolute, out var uri)) return null;
        if (!uri.Host.EndsWith("quark.cn", StringComparison.OrdinalIgnoreCase)) return null;
        return safe;
    }

    private static JsonElement Data(JsonDocument document)
    {
        var root = document.RootElement;
        var code = BusinessCode(root);
        if (code != 0) throw BusinessError(root, code);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new QuarkOpenException("夸克开放平台响应无效。");
        return data;
    }

    private static string Map(int code) => code switch
    {
        10001 => "夸克开放平台拒绝了请求签名。",
        11001 or 31001 => "夸克授权已失效，请重新授权。",
        14019 => "该私密分享链接存在访问限制，请前往夸克客户端查看。",
        23018 => "夸克开放平台限制了此文件的下载大小。请在夸克客户端手动下载后导入。",
        32003 => "夸克网盘主盘空间不足，未下载文件。",
        32004 => "单文件大小超出夸克网盘限制，未下载文件。",
        41004 => "夸克分享文件列表为空。",
        41006 => "夸克分享链接不存在，无法访问。",
        41007 => "夸克分享提取码有误，无法访问。",
        41008 => "该夸克分享为加密链接，需要提取码才能访问。",
        41009 => "分享文件已被删除。",
        41010 => "该分享链接存在部分违规文件，无法转存。",
        41011 => "该夸克分享链接已失效。",
        41012 => "该夸克分享链接已被取消分享。",
        41014 => "该分享文件数超出系统最大可转存数量限制。",
        41017 => "此分享属于当前账号，无需再次转存。",
        41019 => "该夸克分享链接已过期。",
        41031 => "该链接分享者已被封禁，无法访问。",
        41035 => "该分享文件数超出当前账号最大可转存数量限制。",
        41038 => "需转存的文件未在该分享链接下找到，可能已失效或被删除。",
        45058 => "该分享链接已超最大可访问人数限制。",
        _ => "夸克开放平台拒绝了请求（" + code + "）。"
    };

    private static QuarkOpenSession SessionFrom(JsonElement data, string fallbackDevice)
    {
        var access = Text(data, "access_token");
        var refresh = Text(data, "refresh_token");
        var device = data.TryGetProperty("device_id", out var deviceNode) ? deviceNode.GetString() : fallbackDevice;
        if (string.IsNullOrEmpty(device)) device = fallbackDevice;
        if (string.IsNullOrEmpty(device)) throw new QuarkOpenException("夸克授权结果无效。未保存令牌。");
        return new QuarkOpenSession(access, refresh, device, Expiry(data, "access_token_expires_at", "access_token_expired_at"),
            Expiry(data, "refresh_token_expires_at", "refresh_token_expired_at"));
    }

    private static long Expiry(JsonElement data, string primary, string alternate)
    {
        if (data.TryGetProperty(primary, out var first) && first.TryGetInt64(out var value)) return value;
        if (data.TryGetProperty(alternate, out var second) && second.TryGetInt64(out value)) return value;
        return 0;
    }

    private static string? FirstFid(JsonElement data)
    {
        if (data.TryGetProperty("save_as", out var save))
        {
            var nested = FirstFid(save);
            if (!string.IsNullOrEmpty(nested)) return nested;
        }
        foreach (var name in new[] { "save_as_top_fids", "fid_list" })
        {
            if (!data.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 1) continue;
            if (list[0].ValueKind == JsonValueKind.String) return list[0].GetString();
            if (list[0].ValueKind == JsonValueKind.Object && list[0].TryGetProperty("fid", out var fid)) return fid.GetString();
        }
        return data.TryGetProperty("fid", out var direct) && direct.ValueKind == JsonValueKind.String && direct.GetString() != "0"
            ? direct.GetString() : null;
    }

    private static int Int(JsonElement data, string name, int fallback) =>
        data.TryGetProperty(name, out var node) && node.TryGetInt32(out var value) ? value : fallback;

    private static string OptionalText(JsonElement element, string key) =>
        element.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() ?? "" : "";

    private static string Text(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var node)) throw new QuarkOpenException("夸克开放平台响应无效。");
        var value = node.GetString();
        return string.IsNullOrEmpty(value) ? throw new QuarkOpenException("夸克开放平台响应无效。") : value;
    }
}

public static class QuarkOpenSessionFile
{
    private sealed class Stored
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public long AccessExpiresAt { get; set; }
        public long RefreshExpiresAt { get; set; }
    }

    public static QuarkOpenSession? TryLoad(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            var json = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            var stored = JsonSerializer.Deserialize<Stored>(json);
            if (stored is null || stored.AccessToken.Length == 0 || stored.RefreshToken.Length == 0) return null;
            return new QuarkOpenSession(stored.AccessToken, stored.RefreshToken, stored.DeviceId, stored.AccessExpiresAt, stored.RefreshExpiresAt);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static void Save(string path, QuarkOpenSession session)
    {
        if (session is null || !session.HasRefreshableToken) throw new QuarkOpenException("没有可保存的夸克授权。");
        var protectedBytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(new Stored
        {
            AccessToken = session.AccessToken,
            RefreshToken = session.RefreshToken,
            DeviceId = session.DeviceId,
            AccessExpiresAt = session.AccessExpiresAt,
            RefreshExpiresAt = session.RefreshExpiresAt
        }), null, DataProtectionScope.CurrentUser);
        var directory = Path.GetDirectoryName(path) ?? throw new QuarkOpenException("无法保存夸克授权。");
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
