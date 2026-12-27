using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.Launcher;

/// <summary>夸克网盘统一协议适配器，薄封装现有 QuarkOpenClient 与 QuarkPackClient。</summary>
public sealed class QuarkNetdiskAdapter(
    QuarkOpenClient openClient,
    QuarkPackClient packClient,
    QuarkOpenSessionStore sessionStore) : INetdiskProvider
{
    public NetdiskProviderKind Kind => NetdiskProviderKind.Quark;
    public bool SupportsCloudDelete => QuarkOpenClient.SupportsCloudDelete;

    public async Task<NetdiskAccountInfo> GetAccountInfoAsync(CancellationToken token)
    {
        var session = RequireSession();
        try
        {
            var info = await openClient.GetAccountInfoAsync(session, token).ConfigureAwait(false);
            var unified = new NetdiskAccountInfo
            {
                Kind = NetdiskProviderKind.Quark,
                UserId = info.UserId,
                Nickname = info.Nickname,
                VipLabel = info.DisplayVipType,
                IsVip = info.IsVip,
                UsedBytes = info.UsedBytes,
                CapacityBytes = info.CapacityBytes,
                VipUrl = info.SkillVipUrl
            };
            sessionStore.SaveCachedAccountInfo(info);
            return unified;
        }
        catch (QuarkOpenException ex)
        {
            throw MapException(ex);
        }
    }

    public async Task<NetdiskShareListing> ListShareAsync(NetdiskShareLink link, string? directoryPath, CancellationToken token)
    {
        if (link is null || link.Kind != NetdiskProviderKind.Quark)
            throw new NetdiskException(NetdiskProviderKind.Quark, NetdiskErrorKind.Unknown, "夸克分享链接无效。");

        var session = sessionStore.Load();
        try
        {
            var raw = session is { HasRefreshableToken: true }
                ? await openClient.ListShareAsync(session, link.CanonicalUrl, directoryPath, token).ConfigureAwait(false)
                : await packClient.ListAsync(link.CanonicalUrl, directoryPath, token).ConfigureAwait(false);
            return new NetdiskShareListing(
                NetdiskProviderKind.Quark,
                raw.Path,
                raw.Truncated,
                raw.Entries.Select(e => new NetdiskShareEntry(
                    e.Name,
                    e.Path,
                    e.Directory,
                    e.Size,
                    e.ShareFile is null
                        ? null
                        : new NetdiskShareFile(
                            NetdiskProviderKind.Quark,
                            link.CanonicalUrl,
                            e.ShareFile.PwdId,
                            link.Passcode,
                            e.ShareFile.Fid,
                            e.ShareFile.FileName,
                            e.ShareFile.Size,
                            null,
                            e.Path,
                            stoken: e.ShareFile.Stoken,
                            shareFidToken: e.ShareFile.ShareFidToken))).ToArray());
        }
        catch (QuarkOpenException ex)
        {
            throw MapException(ex);
        }
    }

    public async Task<NetdiskResolvedDownload> ResolveDownloadAsync(NetdiskShareFile file, CancellationToken token)
    {
        var session = RequireSession();
        if (file is null || file.Kind != NetdiskProviderKind.Quark)
            throw new NetdiskException(NetdiskProviderKind.Quark, NetdiskErrorKind.Unknown, "夸克分享文件无效。");

        try
        {
            var quarkFile = new QuarkShareFile(file.ShareId, file.Stoken, file.FileId, file.ShareFidToken, file.FileName, file.Size);
            var owned = await openClient.ResolveOwnedAsync(session, quarkFile, token).ConfigureAwait(false);
            return ToResolved(owned);
        }
        catch (QuarkOpenException ex)
        {
            throw MapException(ex);
        }
    }

    public async Task<NetdiskResolvedDownload> RefreshDownloadAsync(NetdiskResolvedDownload previous, CancellationToken token)
    {
        var session = RequireSession();
        if (previous is null || string.IsNullOrWhiteSpace(previous.RefreshToken))
            throw new NetdiskException(NetdiskProviderKind.Quark, NetdiskErrorKind.Unknown, "缺少夸克文件刷新信息。");

        RefreshPayload? payload;
        try { payload = JsonSerializer.Deserialize<RefreshPayload>(previous.RefreshToken); }
        catch (JsonException) { payload = null; }
        var ownedFid = payload?.OwnedFid ?? previous.CleanupToken;
        if (string.IsNullOrWhiteSpace(ownedFid))
            throw new NetdiskException(NetdiskProviderKind.Quark, NetdiskErrorKind.Unknown, "夸克文件 ID 无效。");

        try
        {
            var owned = await openClient.RefreshDownloadAsync(session, ownedFid, previous.FileName, previous.ExpectedSize, token).ConfigureAwait(false);
            return ToResolved(owned);
        }
        catch (QuarkOpenException ex)
        {
            throw MapException(ex);
        }
    }

    public async Task<bool> DeleteOwnedAsync(string cleanupToken, CancellationToken token)
    {
        var session = RequireSession();
        if (string.IsNullOrWhiteSpace(cleanupToken)) return false;
        try
        {
            return await openClient.DeleteOwnedFileAsync(session, cleanupToken, token).ConfigureAwait(false);
        }
        catch (QuarkOpenException ex)
        {
            throw MapException(ex);
        }
    }

    private QuarkOpenSession RequireSession() =>
        sessionStore.Load() is { HasRefreshableToken: true } s
            ? s
            : throw new NetdiskException(NetdiskProviderKind.Quark, NetdiskErrorKind.AuthRequired, "请先授权夸克网盘。");

    private static NetdiskResolvedDownload ToResolved(QuarkOwnedDownload owned) =>
        new(
            NetdiskProviderKind.Quark,
            owned.Download.Url,
            owned.Download.FileName,
            owned.ExpectedSize,
            owned.Download.Headers,
            expectedMd5: null,
            savedToDrive: owned.SavedToDrive,
            reusedExisting: owned.ReusedExisting,
            cleanupToken: owned.OwnedFid,
            refreshToken: JsonSerializer.Serialize(new RefreshPayload { OwnedFid = owned.OwnedFid }),
            profile: "quark");

    internal static NetdiskException MapException(QuarkOpenException ex)
    {
        var errorKind = ex.ErrorCode switch
        {
            11001 or 31001 => NetdiskErrorKind.AuthExpired,
            41007 => NetdiskErrorKind.InvalidPasscode,
            41008 => NetdiskErrorKind.PasscodeRequired,
            41006 or 41009 or 41011 or 41012 or 41019 or 41038 => NetdiskErrorKind.ShareExpired,
            23018 or 32003 or 32004 or 41014 or 41035 => NetdiskErrorKind.QuotaOrSizeLimited,
            45058 => NetdiskErrorKind.RateLimited,
            _ => NetdiskErrorKind.Unknown
        };
        return new NetdiskException(NetdiskProviderKind.Quark, errorKind, ex.Message, ex.ErrorCode, ex.SavedToDrive, ex.MemberHint, ex.VipUrl, ex);
    }

    private sealed class RefreshPayload
    {
        public string OwnedFid { get; set; } = "";
    }
}
