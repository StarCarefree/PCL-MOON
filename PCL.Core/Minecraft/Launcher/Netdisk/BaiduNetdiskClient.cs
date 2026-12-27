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

public sealed class BaiduNetdiskClientOptions
{
    public string PanBaseUri { get; init; } = "https://pan.baidu.com";
    public string PassportBaseUri { get; init; } = "https://passport.baidu.com";
    public string PcsBaseUri { get; init; } = "https://d.pcs.baidu.com";
    public string AppId { get; init; } = BaiduLocalPreviewClient.DefaultAppId;
    public TimeSpan ConfirmDelay { get; init; } = TimeSpan.FromMilliseconds(400);
    public Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; init; }
}

public sealed class BaiduNetdiskClient
{
    private const string WebUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
    private const string TempRootDir = "/PCL-MOON";
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private static readonly Regex TempDirRegex = new(
        @"^/PCL-MOON/tr_(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$",
        RegexOptions.CultureInvariant);
    private static readonly Regex NumericIdRegex = new(@"^\d+$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly BaiduNetdiskClientOptions _options;
    private readonly BaiduLocalPreviewClient _localPreview;

    public BaiduNetdiskClient(HttpClient http, BaiduNetdiskClientOptions? options = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? new BaiduNetdiskClientOptions();
        _localPreview = new BaiduLocalPreviewClient(http, _options.PassportBaseUri, _options.PanBaseUri, _options.PcsBaseUri);
    }

    private string PanBase => _options.PanBaseUri.TrimEnd('/');
    private Task WaitAsync(TimeSpan delay, CancellationToken token) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : (_options.DelayAsync?.Invoke(delay, token) ?? Task.Delay(delay, token));

    public static bool IsSafeTempDirectory(string? path) =>
        !string.IsNullOrEmpty(path) && TempDirRegex.IsMatch(path);

    public async Task<NetdiskAccountInfo> GetAccountInfoAsync(BaiduSession session, CancellationToken token)
    {
        RequireSession(session);
        var quotaParams = BuildAppParams(session);
        quotaParams["checkrecycle"] = "1";
        using var quotaDoc = await GetJsonAsync(
            PanBase + "/api/quota?" + BaiduLocalPreviewClient.BuildSortedForm(quotaParams),
            DiskHeaders(session.Cookie),
            token).ConfigureAwait(false);
        var quotaRoot = CheckEnvelope(quotaDoc.RootElement);
        var used = Math.Max(0L, GetLong(quotaRoot, "used"));
        var total = Math.Max(0L, GetLong(quotaRoot, "total"));

        var info = new NetdiskAccountInfo
        {
            Kind = NetdiskProviderKind.Baidu,
            Nickname = string.IsNullOrEmpty(session.Nickname) ? "百度用户" : session.Nickname,
            UserId = session.UserId,
            UsedBytes = used,
            CapacityBytes = total,
            VipLabel = "普通用户"
        };

        try
        {
            var profile = await FetchProfileAsync(session, token).ConfigureAwait(false);
            var nick = GetString(profile, "netdisk_name");
            if (string.IsNullOrEmpty(nick)) nick = GetString(profile, "baidu_name");
            if (!string.IsNullOrEmpty(nick)) info.Nickname = nick;
            var uk = GetString(profile, "uk");
            if (!string.IsNullOrEmpty(uk)) info.UserId = uk;
            var vipType = GetInt(profile, "vip_type");
            info.IsVip = vipType is 1 or 2;
            info.VipLabel = vipType switch
            {
                2 => "超级会员",
                1 => "普通会员",
                _ => "普通用户"
            };
        }
        catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { }

        return info;
    }

    public async Task<NetdiskShareListing> ListShareAsync(
        NetdiskShareLink link,
        string? directoryPath,
        BaiduSession? session,
        CancellationToken token)
    {
        if (link is null || link.Kind != NetdiskProviderKind.Baidu || string.IsNullOrWhiteSpace(link.ShareId))
            throw Error(NetdiskErrorKind.Unknown, "百度分享链接无效。");

        var parts = NetdiskLinkParser.ValidateDirectory(directoryPath);
        var cookie = session?.Cookie ?? "";
        var shortId = link.ShareId;
        var sekey = "";

        if (!string.IsNullOrEmpty(link.Passcode))
        {
            sekey = await VerifySharePasscodeAsync(shortId, link.Passcode, cookie, token).ConfigureAwait(false);
        }

        var remoteDir = parts.Length == 0 ? "/" : "/" + string.Join("/", parts);
        var entries = new List<NetdiskShareEntry>();
        var truncated = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var prefix = parts.Length == 0 ? "" : string.Join("/", parts);
        var shareNumericId = "";
        var uk = "";

        for (var page = 1; page <= 100; page++)
        {
            var query = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["method"] = "list",
                ["shorturl"] = shortId,
                ["page"] = page.ToString(CultureInfo.InvariantCulture),
                ["num"] = "100",
                ["root"] = remoteDir == "/" ? "1" : "0",
                ["dir"] = remoteDir
            };
            if (!string.IsNullOrEmpty(sekey))
                query["sekey"] = DecodeShareKey(sekey);

            var headers = WebHeaders(BuildShareCookie(cookie, sekey));
            headers["Referer"] = $"https://pan.baidu.com/s/1{shortId}";

            using var doc = await GetJsonAsync(
                PanBase + "/rest/2.0/xpan/share?" + BaiduLocalPreviewClient.BuildSortedForm(query),
                headers,
                token).ConfigureAwait(false);
            var root = CheckEnvelope(doc.RootElement, missingShareKey: string.IsNullOrEmpty(sekey));
            if (string.IsNullOrEmpty(shareNumericId)) shareNumericId = GetString(root, "share_id");
            if (string.IsNullOrEmpty(uk)) uk = GetString(root, "uk");

            if (!root.TryGetProperty("list", out var listNode) || listNode.ValueKind != JsonValueKind.Array)
                throw Error(NetdiskErrorKind.Unknown, "百度分享文件列表响应不完整。");

            var count = listNode.GetArrayLength();
            var fresh = 0;
            foreach (var item in listNode.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (entries.Count >= NetdiskShareListing.MaxEntries) { truncated = true; break; }
                var isDir = GetBoolOrOne(item, "isdir");
                var remotePath = GetString(item, "path");
                var fsId = GetString(item, "fs_id");
                var name = GetString(item, "server_filename");
                if (string.IsNullOrEmpty(fsId) && isDir) fsId = remotePath;
                if (string.IsNullOrEmpty(fsId) || !NetdiskLinkParser.IsSafeEntryName(name)) continue;
                if (!seen.Add(fsId)) continue;
                fresh++;
                var size = isDir ? 0L : Math.Max(0L, GetLong(item, "size"));
                var relative = prefix.Length == 0 ? name : prefix + "/" + name;
                NetdiskShareFile? sf = isDir
                    ? null
                    : new NetdiskShareFile(
                        NetdiskProviderKind.Baidu,
                        link.CanonicalUrl,
                        shortId,
                        link.Passcode,
                        fsId,
                        name,
                        size,
                        null,
                        relative,
                        shareNumericId: shareNumericId,
                        uk: uk,
                        sekey: sekey,
                        remotePath: remotePath);
                entries.Add(new NetdiskShareEntry(name, relative, isDir, size, sf));
            }

            if (entries.Count >= NetdiskShareListing.MaxEntries)
            {
                truncated = truncated || count >= 100;
                break;
            }
            if (count < 100 || fresh == 0) break;
            if (page >= 100) { truncated = true; break; }
        }

        return new NetdiskShareListing(NetdiskProviderKind.Baidu, prefix, truncated, entries);
    }

    public async Task<NetdiskResolvedDownload> ResolveDownloadAsync(
        BaiduSession session,
        NetdiskShareFile file,
        CancellationToken token)
    {
        RequireSession(session);
        if (file is null || file.Kind != NetdiskProviderKind.Baidu || string.IsNullOrEmpty(file.FileId))
            throw Error(NetdiskErrorKind.Unknown, "百度分享文件信息无效。");

        var isOwnShare = await IsOwnShareAsync(session, file.Uk, token).ConfigureAwait(false);
        if (isOwnShare)
        {
            var ownResolved = await _localPreview.ResolveAsync(
                session.Cookie,
                session.DeviceId,
                file.RemotePath,
                file.FileId,
                _options.AppId,
                token).ConfigureAwait(false);
            return new NetdiskResolvedDownload(
                NetdiskProviderKind.Baidu,
                ownResolved.Url,
                file.FileName,
                file.Size,
                BuildDownloadHeaders(session.Cookie),
                savedToDrive: false,
                reusedExisting: false,
                cleanupToken: "",
                refreshToken: JsonSerializer.Serialize(new TransferRecord
                {
                    Directory = "",
                    FileId = file.FileId,
                    RemotePath = file.RemotePath,
                    FileName = file.FileName,
                    Size = file.Size
                }),
                profile: ownResolved.Profile);
        }

        var tempDir = $"{TempRootDir}/tr_{Guid.NewGuid():N}";
        await CreateDirectoryAsync(session, TempRootDir, allowExisting: true, token).ConfigureAwait(false);
        await CreateDirectoryAsync(session, tempDir, allowExisting: false, token).ConfigureAwait(false);

        try
        {
            var (savedFsId, savedPath) = await TransferOneAsync(session, file, tempDir, token).ConfigureAwait(false);
            if (!IsInsideTransferDirectory(savedPath, tempDir))
                throw Error(NetdiskErrorKind.Unknown, "百度转存未返回合法的临时文件路径。");

            var confirmed = await ConfirmTransferredAsync(session, tempDir, savedFsId, savedPath, file.Size, token).ConfigureAwait(false);
            if (confirmed is null)
                throw Error(NetdiskErrorKind.Unknown, "百度转存文件尚未就绪，请稍后重试。");

            var resolved = await _localPreview.ResolveAsync(
                session.Cookie,
                session.DeviceId,
                confirmed.Value.RemotePath,
                confirmed.Value.FileId,
                _options.AppId,
                token).ConfigureAwait(false);

            var record = JsonSerializer.Serialize(new TransferRecord
            {
                Directory = tempDir,
                FileId = confirmed.Value.FileId,
                RemotePath = confirmed.Value.RemotePath,
                FileName = file.FileName,
                Size = file.Size > 0 ? file.Size : confirmed.Value.Size
            });

            return new NetdiskResolvedDownload(
                NetdiskProviderKind.Baidu,
                resolved.Url,
                file.FileName,
                file.Size > 0 ? file.Size : confirmed.Value.Size,
                BuildDownloadHeaders(session.Cookie),
                savedToDrive: true,
                reusedExisting: false,
                cleanupToken: tempDir,
                refreshToken: record,
                profile: resolved.Profile);
        }
        catch
        {
            // 转存后取链失败时尝试回滚临时目录，不遮盖原异常。
            try { await DeleteTemporaryFolderAsync(session, tempDir, CancellationToken.None).ConfigureAwait(false); }
            catch { }
            throw;
        }
    }

    public async Task<NetdiskResolvedDownload> RefreshDownloadAsync(
        BaiduSession session,
        NetdiskResolvedDownload previous,
        CancellationToken token)
    {
        RequireSession(session);
        if (previous is null || string.IsNullOrWhiteSpace(previous.RefreshToken))
            throw Error(NetdiskErrorKind.Unknown, "缺少百度文件刷新信息。");

        TransferRecord? record;
        try { record = JsonSerializer.Deserialize<TransferRecord>(previous.RefreshToken); }
        catch (JsonException) { record = null; }
        if (record is null || string.IsNullOrEmpty(record.FileId))
            throw Error(NetdiskErrorKind.Unknown, "百度文件刷新信息无效。");

        if (!string.IsNullOrEmpty(record.Directory))
        {
            if (!IsSafeTempDirectory(record.Directory) || !IsInsideTransferDirectory(record.RemotePath, record.Directory))
                throw Error(NetdiskErrorKind.Unknown, "百度临时目录记录无效。");
            var expectedSize = previous.ExpectedSize > 0 ? previous.ExpectedSize : record.Size;
            var confirmed = await ConfirmTransferredAsync(session, record.Directory, record.FileId, record.RemotePath, expectedSize, token).ConfigureAwait(false);
            if (confirmed is null)
                throw Error(NetdiskErrorKind.Unknown, "百度临时转存副本不存在，请重新解析。");
            record.RemotePath = confirmed.Value.RemotePath;
            record.FileId = confirmed.Value.FileId;
        }

        var resolved = await _localPreview.ResolveAsync(
            session.Cookie,
            session.DeviceId,
            record.RemotePath,
            record.FileId,
            _options.AppId,
            token).ConfigureAwait(false);

        return new NetdiskResolvedDownload(
            NetdiskProviderKind.Baidu,
            resolved.Url,
            previous.FileName,
            previous.ExpectedSize > 0 ? previous.ExpectedSize : record.Size,
            BuildDownloadHeaders(session.Cookie),
            expectedMd5: previous.ExpectedMd5,
            savedToDrive: previous.SavedToDrive,
            reusedExisting: true,
            cleanupToken: previous.CleanupToken,
            refreshToken: previous.RefreshToken,
            profile: resolved.Profile);
    }

    public async Task<bool> DeleteTemporaryFolderAsync(BaiduSession session, string cleanupToken, CancellationToken token)
    {
        RequireSession(session);
        var path = (cleanupToken ?? "").Trim();
        if (!IsSafeTempDirectory(path)) return false;

        var query = BuildAppParams(session);
        query["async"] = "0";
        query["onnest"] = "fail";
        query["opera"] = "delete";
        query["newVerify"] = "1";
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["filelist"] = JsonSerializer.Serialize(new[] { path })
        };
        using var doc = await PostFormJsonAsync(
            PanBase + "/api/filemanager?" + BaiduLocalPreviewClient.BuildSortedForm(query),
            form,
            DiskHeaders(session.Cookie),
            token).ConfigureAwait(false);
        CheckEnvelope(doc.RootElement);
        return true;
    }

    private static IReadOnlyDictionary<string, string> BuildDownloadHeaders(string cookie) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cookie"] = cookie,
            ["User-Agent"] = BaiduLocalPreviewClient.DefaultUserAgent,
            ["Referer"] = "https://pan.baidu.com/",
            ["Accept-Encoding"] = "identity",
            ["Content-Transfer-Encoding"] = "binary"
        };

    private async Task<JsonElement> FetchProfileAsync(BaiduSession session, CancellationToken token)
    {
        var query = BuildAppParams(session);
        query["method"] = "uinfo";
        using var doc = await GetJsonAsync(
            PanBase + "/rest/2.0/xpan/nas?" + BaiduLocalPreviewClient.BuildSortedForm(query),
            DiskHeaders(session.Cookie),
            token).ConfigureAwait(false);
        return CheckEnvelope(doc.RootElement).Clone();
    }

    private async Task<bool> IsOwnShareAsync(BaiduSession session, string shareUk, CancellationToken token)
    {
        if (string.IsNullOrEmpty(shareUk)) return false;
        try
        {
            var profile = await FetchProfileAsync(session, token).ConfigureAwait(false);
            return string.Equals(GetString(profile, "uk"), shareUk, StringComparison.Ordinal);
        }
        catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.AuthExpired) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private async Task<string> VerifySharePasscodeAsync(string shortId, string passcode, string cookie, CancellationToken token)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pwd"] = passcode,
            ["vcode_str"] = "",
            ["vcode"] = ""
        };
        var headers = WebHeaders(cookie);
        headers["Referer"] = $"https://pan.baidu.com/s/1{shortId}";
        using var doc = await PostFormJsonAsync(
            $"{PanBase}/share/verify?surl={Uri.EscapeDataString(shortId)}",
            form,
            headers,
            token).ConfigureAwait(false);
        var root = CheckEnvelope(doc.RootElement);
        var randsk = GetString(root, "randsk");
        if (string.IsNullOrEmpty(randsk))
            throw Error(NetdiskErrorKind.InvalidPasscode, "百度未返回分享凭证，请检查提取码。");
        return randsk;
    }

    private async Task CreateDirectoryAsync(BaiduSession session, string path, bool allowExisting, CancellationToken token)
    {
        var query = BuildAppParams(session);
        query["a"] = "commit";
        query["norename"] = "";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["path"] = path,
            ["isdir"] = "1",
            ["size"] = "0",
            ["block_list"] = "[]",
            ["local_ctime"] = now,
            ["local_mtime"] = now
        };
        using var doc = await PostFormJsonAsync(
            PanBase + "/api/create?" + BaiduLocalPreviewClient.BuildSortedForm(query),
            form,
            DiskHeaders(session.Cookie),
            token).ConfigureAwait(false);
        CheckEnvelope(doc.RootElement, allowExisting: allowExisting);
    }

    private async Task<(string FileId, string RemotePath)> TransferOneAsync(
        BaiduSession session,
        NetdiskShareFile file,
        string targetDir,
        CancellationToken token)
    {
        if (!NumericIdRegex.IsMatch(file.FileId))
            throw Error(NetdiskErrorKind.Unknown, "百度文件标识缺失，请重新打开分享列表。");
        var shareId = file.ShareNumericId;
        var uk = file.Uk;
        var sekey = file.Sekey;
        if (string.IsNullOrEmpty(shareId) || string.IsNullOrEmpty(uk))
            throw Error(NetdiskErrorKind.Unknown, "百度分享信息不完整，请重新解析链接。");

        var query = BuildAppParams(session);
        query["shareid"] = shareId;
        query["from"] = uk;
        query["ondup"] = "newcopy";
        if (!string.IsNullOrEmpty(sekey))
            query["sekey"] = DecodeShareKey(sekey);

        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fsidlist"] = JsonSerializer.Serialize(new[] { file.FileId }),
            ["path"] = targetDir,
            ["force"] = "1"
        };
        var headers = DiskHeaders(BuildShareCookie(session.Cookie, sekey));
        headers["Origin"] = "https://pan.baidu.com";
        headers["Referer"] = "https://pan.baidu.com/s/";

        using var doc = await PostFormJsonAsync(
            PanBase + "/share/transfer?" + BaiduLocalPreviewClient.BuildSortedForm(query),
            form,
            headers,
            token).ConfigureAwait(false);
        var root = CheckEnvelope(doc.RootElement);
        if (!root.TryGetProperty("extra", out var extra) || extra.ValueKind != JsonValueKind.Object
            || !extra.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() == 0)
        {
            throw Error(NetdiskErrorKind.Unknown, "百度转存未返回文件信息。");
        }
        var item = list[0];
        var toFsId = GetString(item, "to_fs_id");
        var toPath = GetString(item, "to");
        if (string.IsNullOrEmpty(toFsId))
            throw Error(NetdiskErrorKind.Unknown, "百度转存未返回目标文件 ID。");
        return (toFsId, toPath);
    }

    private async Task<(string FileId, string RemotePath, long Size)?> ConfirmTransferredAsync(
        BaiduSession session,
        string directory,
        string fileId,
        string expectedPath,
        long expectedSize,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                await WaitAsync(TimeSpan.FromTicks(_options.ConfirmDelay.Ticks * attempt), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var query = BuildAppParams(session);
            query["start"] = "0";
            query["limit"] = "100";
            query["preset"] = "0";
            query["order"] = "time";
            query["desc"] = "1";
            query["dir"] = directory;

            JsonDocument doc;
            try
            {
                doc = await GetJsonAsync(
                    PanBase + "/api/list?" + BaiduLocalPreviewClient.BuildSortedForm(query),
                    DiskHeaders(session.Cookie),
                    token).ConfigureAwait(false);
            }
            catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.ShareExpired)
            {
                continue;
            }

            using (doc)
            {
                JsonElement root;
                try { root = CheckEnvelope(doc.RootElement); }
                catch (NetdiskException ex) when (ex.ErrorKind == NetdiskErrorKind.ShareExpired) { continue; }

                if (root.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (GetString(item, "fs_id") != fileId) continue;
                        var isDir = GetBoolOrOne(item, "isdir");
                        var path = GetString(item, "path");
                        var size = Math.Max(0L, GetLong(item, "size"));
                        if (isDir || !IsInsideTransferDirectory(path, directory)
                            || (!string.IsNullOrEmpty(expectedPath) && path != expectedPath)
                            || (expectedSize > 0 && size != expectedSize))
                        {
                            throw Error(NetdiskErrorKind.Unknown, "百度转存文件信息发生变化，请重新解析。");
                        }
                        return (fileId, path, size);
                    }
                }
            }
        }
        return null;
    }

    private static bool IsInsideTransferDirectory(string path, string directory)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(directory)) return false;
        var prefix = directory + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var name = path[prefix.Length..];
        return name.Length > 0 && name is not ("." or "..") && !name.Contains('/');
    }

    private Dictionary<string, string> BuildAppParams(BaiduSession session)
    {
        BaiduQrLoginClient.TryExtractBduss(session.Cookie, out var bduss);
        var p = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app_id"] = _options.AppId,
            ["clienttype"] = "1",
            ["version"] = BaiduLocalPreviewClient.ClientVersion,
            ["channel"] = "",
            ["devuid"] = session.DeviceId,
            ["cuid"] = session.DeviceId,
            ["freeisp"] = "0",
            ["queryfree"] = "2",
            ["apn_id"] = "0_0"
        };
        if (!string.IsNullOrEmpty(bduss))
            p["bdstoken"] = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(bduss))).ToLowerInvariant();
        return p;
    }

    private static Dictionary<string, string> WebHeaders(string cookie)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = WebUserAgent
        };
        if (!string.IsNullOrEmpty(cookie)) h["Cookie"] = cookie;
        return h;
    }

    private static Dictionary<string, string> DiskHeaders(string cookie) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Cookie"] = cookie,
            ["User-Agent"] = BaiduLocalPreviewClient.DefaultUserAgent
        };

    private static string DecodeShareKey(string value)
    {
        try
        {
            var decoded = Uri.UnescapeDataString(value);
            if (decoded.Any(char.IsControl))
                throw Error(NetdiskErrorKind.InvalidPasscode, "百度分享凭证无效。");
            return decoded;
        }
        catch (UriFormatException)
        {
            throw Error(NetdiskErrorKind.InvalidPasscode, "百度分享凭证无效。");
        }
    }

    private static string BuildShareCookie(string cookie, string sekey)
    {
        var pairs = BaiduQrLoginClient.ParseCookiePairs(cookie);
        pairs.Remove("BDCLND");
        if (!string.IsNullOrEmpty(sekey))
            pairs["BDCLND"] = Uri.EscapeDataString(DecodeShareKey(sekey));
        return string.Join("; ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static JsonElement CheckEnvelope(JsonElement root, bool allowExisting = false, bool missingShareKey = false)
    {
        var hasCode = root.TryGetProperty("errno", out var node) || root.TryGetProperty("error_code", out node);
        var errno = hasCode ? ParseIntNode(node, -1) : -1;
        if (errno == -6)
            throw Error(NetdiskErrorKind.AuthExpired, "百度登录已失效，请重新扫码或粘贴 Cookie。", -6);
        if (errno == 0 || (allowExisting && errno is -8 or 12))
        {
            if (root.TryGetProperty("info", out var infoArr) && infoArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in infoArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("errno", out var itemErr))
                    {
                        var ie = ParseIntNode(itemErr, -1);
                        if (ie != 0)
                            throw Error(NetdiskErrorKind.Unknown, "百度部分文件操作失败，请重试。", ie);
                    }
                }
            }
            return root;
        }
        if (missingShareKey && errno is 2 or -12)
            throw Error(NetdiskErrorKind.PasscodeRequired, "该百度分享需要提取码。", errno);
        if (errno == -12)
            throw Error(NetdiskErrorKind.InvalidPasscode, "百度提取码错误，请重新输入。", errno);
        if (errno is -9 or 31066 or 403 or -7 or 115 or 105)
            throw Error(NetdiskErrorKind.ShareExpired, "百度分享或文件已失效。", errno);
        if (errno is 429 or 31326)
            throw Error(NetdiskErrorKind.RateLimited, "百度请求过于频繁，请稍后重试。", errno);
        if (errno is -10 or 31024 or 31034)
            throw Error(NetdiskErrorKind.QuotaOrSizeLimited, "百度网盘空间或额度不足。", errno);
        if (errno == -62)
            throw Error(NetdiskErrorKind.CaptchaRequired, "百度要求完成安全验证，请稍后再试。", errno);
        throw Error(NetdiskErrorKind.Unknown, $"百度请求失败（errno={errno}）。", errno);
    }

    private async Task<JsonDocument> GetJsonAsync(string url, Dictionary<string, string> headers, CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        return await SendJsonAsync(req, token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> PostFormJsonAsync(
        string url,
        Dictionary<string, string> form,
        Dictionary<string, string> headers,
        CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(BaiduLocalPreviewClient.BuildSortedForm(form), Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        return await SendJsonAsync(req, token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage req, CancellationToken token)
    {
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw Error(NetdiskErrorKind.AuthExpired, "百度登录已失效，请重新登录。", 401);
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw Error(NetdiskErrorKind.RateLimited, "百度请求过于频繁，请稍后重试。", 429);
        if (!resp.IsSuccessStatusCode)
            throw Error(NetdiskErrorKind.NetworkError, "百度接口请求失败。", (int)resp.StatusCode);
        if (resp.Content.Headers.ContentLength > MaxJsonBytes)
            throw Error(NetdiskErrorKind.Unknown, "百度响应体过大。");
        await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buf, token).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > MaxJsonBytes)
                throw Error(NetdiskErrorKind.Unknown, "百度响应体过大。");
            ms.Write(buf, 0, read);
        }
        try { return JsonDocument.Parse(ms.ToArray()); }
        catch (JsonException) { throw Error(NetdiskErrorKind.Unknown, "百度响应格式无效。"); }
    }

    private static void RequireSession(BaiduSession? session)
    {
        if (session is null || !session.HasCookie)
            throw Error(NetdiskErrorKind.AuthRequired, "请先登录百度网盘。");
    }

    private static NetdiskException Error(NetdiskErrorKind kind, string message, int code = 0) =>
        new(NetdiskProviderKind.Baidu, kind, message, code);

    private static int ParseIntNode(JsonElement node, int fallback)
    {
        if (node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var n)) return n;
        if (node.ValueKind == JsonValueKind.String && int.TryParse(node.GetString(), out var s)) return s;
        return fallback;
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

    private static int GetInt(JsonElement obj, string name, int fallback = 0) =>
        int.TryParse(GetString(obj, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static long GetLong(JsonElement obj, string name, long fallback = 0) =>
        long.TryParse(GetString(obj, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static bool GetBoolOrOne(JsonElement obj, string name)
    {
        var raw = GetString(obj, name);
        return raw is "1" or "true";
    }

    private sealed class TransferRecord
    {
        public string Directory { get; set; } = "";
        public string FileId { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public string FileName { get; set; } = "";
        public long Size { get; set; }
    }
}

public sealed class BaiduNetdiskProvider(BaiduNetdiskClient client, BaiduSessionStore store) : INetdiskProvider
{
    public NetdiskProviderKind Kind => NetdiskProviderKind.Baidu;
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

    private BaiduSession RequireSession() =>
        store.Load() is { HasCookie: true } s
            ? s
            : throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "请先登录百度网盘。");
}
