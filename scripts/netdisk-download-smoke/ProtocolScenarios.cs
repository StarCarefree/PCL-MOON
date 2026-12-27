using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using PCL.Core.Minecraft.Launcher;

namespace NetdiskDownloadSmoke;

internal static class ProtocolScenarios
{

    internal static async Task<NetdiskResolvedDownload> RunPan123ProtocolE2EAsync(string scratch, string cdnUrl, long fileSize, MemoryProfiler profiler)
    {
        var backend = new MockPan123Backend
        {
            ShareFileSize = fileSize,
            ShareFileMd5 = SmokeHelpers.ComputeDeterministicMd5Hex(fileSize),
            CdnTargetUrl = cdnUrl
        };

        using var handler = new MockRouteHttpHandler(backend.HandleAsync);
        using var http = new HttpClient(handler);
        var waitCalls = 0;
        var client = new Pan123Client(http, new Pan123ClientOptions
        {
            ListDelay = TimeSpan.FromMilliseconds(10),
            TaskDelay = TimeSpan.FromMilliseconds(10),
            ListWait = (_, _) => { Interlocked.Increment(ref waitCalls); return Task.CompletedTask; },
            TaskWait = (_, _) => Task.CompletedTask
        });
        profiler.TrackWeakRef("pan123-client-e2e", client, 0);

        // 1. 独立签名与 Base64 DecodeDownloadUrl 核对
        var (ak, av) = Pan123Client.MakeSign("/b/api/user/info", 1700000000L, 123456);
        SmokeHelpers.Check(!string.IsNullOrEmpty(ak) && av.StartsWith("1700000000-123456-", StringComparison.Ordinal),
            "Pan123 MakeSign format invalid");
        var sampleDecoded = Pan123Client.DecodeDownloadUrl("https://download.123pan.cn/dl?params=" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("https://cdn.example.com/a.zip")));
        SmokeHelpers.Check(sampleDecoded == "https://cdn.example.com/a.zip", "Pan123 DecodeDownloadUrl failed");

        // 2. 独立目录 SessionStore（绝不污染 %LocalAppData%\PCL-MOON）
        var storeDir = Path.Combine(scratch, "store-pan123");
        var store = new Pan123SessionStore(storeDir);
        var loginUuid = store.GetOrCreateLoginUuid();
        SmokeHelpers.Check(!string.IsNullOrEmpty(loginUuid), "Pan123 loginUuid empty");

        // 3. 滑块风控 CaptchaRequired 识别
        backend.RequireCaptchaOnSignIn = true;
        try
        {
            await client.LoginWithPasswordAsync(MockPan123Backend.ValidUser, MockPan123Backend.ValidPass, true, loginUuid, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected CaptchaRequired on Pan123 sign_in");
        }
        catch (NetdiskException ex)
        {
            SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.CaptchaRequired, $"Expected CaptchaRequired, got {ex.ErrorKind}");
            SmokeHelpers.Check(!ex.ToString().Contains(MockPan123Backend.ValidPass, StringComparison.Ordinal), "Pan123 error leaked password");
        }
        backend.RequireCaptchaOnSignIn = false;

        // 4. 正常账号密码登录 + DPAPI 持久化 + ToString 脱敏
        var (session, account) = await client.LoginWithPasswordAsync(
            MockPan123Backend.ValidUser, MockPan123Backend.ValidPass, rememberPassword: true, loginUuid, CancellationToken.None);
        SmokeHelpers.Check(session.HasToken && session.HasPasswordCredentials && !session.AutoLoginBlocked, "Pan123 password login session invalid");
        SmokeHelpers.Check(!session.ToString().Contains(MockPan123Backend.ValidPass, StringComparison.Ordinal), "Pan123Session.ToString leaked password");
        SmokeHelpers.Check(account.Nickname == "模拟123用户" && account.CapacityBytes > account.UsedBytes, "Pan123 account info mismatch");
        store.Save(session);
        var loadedSession = store.Load();
        SmokeHelpers.Check(loadedSession is not null && loadedSession.HasToken && loadedSession.HasPasswordCredentials, "Pan123 DPAPI roundtrip failed");

        // 5. 并发静默续期：即将过期 JWT（提前 30s < 60s）并发 6 路仅触发 1 次 sign_in
        Pan123Session? latestRefreshed = null;
        client.SessionRefreshed += s => latestRefreshed = s;

        var expiringJwt = backend.IssueToken(ttlSeconds: 30);
        var expiringSession = loadedSession!.WithAccessToken(expiringJwt);
        SmokeHelpers.Check(Pan123Client.IsTokenExpiringSoon(expiringJwt, DateTimeOffset.UtcNow), "Expiring JWT not detected");
        var beforeRenewSignIns = Volatile.Read(ref backend.SignInCalls);
        backend.SignInDelayMs = 80;
        var concurrentTasks = Enumerable.Range(0, 6)
            .Select(_ => client.GetAccountInfoAsync(expiringSession, CancellationToken.None))
            .ToArray();
        var results = await Task.WhenAll(concurrentTasks);
        backend.SignInDelayMs = 0;
        SmokeHelpers.Check(results.All(r => r.Nickname == "模拟123用户"), "Concurrent Pan123 renewal failed");
        SmokeHelpers.Check(Volatile.Read(ref backend.SignInCalls) - beforeRenewSignIns == 1,
            $"Concurrent Pan123 renewal must call sign_in exactly once, got {Volatile.Read(ref backend.SignInCalls) - beforeRenewSignIns}");
        SmokeHelpers.Check(latestRefreshed is not null && !latestRefreshed.AutoLoginBlocked, "SessionRefreshed event not fired");

        // 6. HTTP 401 与业务码 20101 自动静默续期
        var activeSession = latestRefreshed!;
        var signInsBefore401 = Volatile.Read(ref backend.SignInCalls);
        backend.Inject401OnNextUserInfo = 1;
        _ = await client.GetAccountInfoAsync(activeSession, CancellationToken.None);
        SmokeHelpers.Check(Volatile.Read(ref backend.SignInCalls) == signInsBefore401 + 1, "HTTP 401 must trigger silent renewal");
        activeSession = latestRefreshed!;

        var signInsBefore20101 = Volatile.Read(ref backend.SignInCalls);
        backend.Inject20101OnNextUserInfo = 1;
        _ = await client.GetAccountInfoAsync(activeSession, CancellationToken.None);
        SmokeHelpers.Check(Volatile.Read(ref backend.SignInCalls) == signInsBefore20101 + 1, "Code 20101 must trigger silent renewal");
        activeSession = latestRefreshed!;

        // 7. 自动续期失败一次 -> AutoLoginBlocked 熔断
        var blockedSession = activeSession.WithAccessToken(backend.IssueToken(ttlSeconds: 10));
        backend.FailSignInForAutoLoginTest = true;
        var signInsBeforeFail = Volatile.Read(ref backend.SignInCalls);
        try
        {
            await client.GetAccountInfoAsync(blockedSession, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected AuthExpired when auto-login fails");
        }
        catch (NetdiskException ex)
        {
            SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.AuthExpired, $"Expected AuthExpired on renew fail, got {ex.ErrorKind}");
        }
        SmokeHelpers.Check(Volatile.Read(ref backend.SignInCalls) == signInsBeforeFail + 1, "Failed renew should attempt sign_in once");
        SmokeHelpers.Check(latestRefreshed is not null && latestRefreshed.AutoLoginBlocked, "Failed renew must set AutoLoginBlocked=true");

        var signInsBeforeCircuitCheck = Volatile.Read(ref backend.SignInCalls);
        try
        {
            await client.GetAccountInfoAsync(latestRefreshed!, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected circuit-breaker AuthExpired on blocked session");
        }
        catch (NetdiskException ex)
        {
            SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.AuthExpired, $"Expected AuthExpired from circuit breaker, got {ex.ErrorKind}");
        }
        SmokeHelpers.Check(Volatile.Read(ref backend.SignInCalls) == signInsBeforeCircuitCheck, "AutoLoginBlocked must not call sign_in again");
        backend.FailSignInForAutoLoginTest = false;

        // 8. 公开分享：缺码 / 错码 / 过期 / 429 + 100011 退避重试 + 2 页分页列目录
        var shareNoPwd = new NetdiskShareLink(NetdiskProviderKind.Pan123, $"https://www.123pan.com/s/{MockPan123Backend.ValidShareKey}", MockPan123Backend.ValidShareKey);
        try
        {
            await client.ListShareAsync(shareNoPwd, "", null, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected PasscodeRequired");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.PasscodeRequired, $"Expected PasscodeRequired, got {ex.ErrorKind}"); }

        try
        {
            await client.ListShareAsync(shareNoPwd.WithPasscode("wrong"), "", null, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected InvalidPasscode");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.InvalidPasscode, $"Expected InvalidPasscode, got {ex.ErrorKind}"); }

        backend.MarkShareExpired = true;
        try
        {
            await client.ListShareAsync(shareNoPwd.WithPasscode(MockPan123Backend.ValidSharePwd), "", null, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected ShareExpired");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.ShareExpired, $"Expected ShareExpired, got {ex.ErrorKind}"); }
        backend.MarkShareExpired = false;

        backend.InjectShare429Remaining = 1;
        backend.InjectShare100011Remaining = 1;
        var shareValid = shareNoPwd.WithPasscode(MockPan123Backend.ValidSharePwd);
        var listing = await client.ListShareAsync(shareValid, "", null, CancellationToken.None);
        SmokeHelpers.Check(listing.Entries.Count == 3, $"Expected 3 paginated entries across 2 pages, got {listing.Entries.Count}");
        SmokeHelpers.Check(Volatile.Read(ref waitCalls) >= 2, $"Expected rate-limit/paging backoff waits >= 2, got {waitCalls}");
        var targetFile = listing.Entries.First(e => !e.Directory && e.Name == "pack-page1.zip").ShareFile!;
        SmokeHelpers.Check(targetFile.Md5 == backend.ShareFileMd5 && targetFile.S3KeyFlag == "node1-abc-xyz", "Pan123 ShareFile metadata mismatch");

        // 9. 单文件转存轮询 + 文件核对 + Base64 DownloadUrl + 2 跳 redirect_url
        var resolved = await client.ResolveDownloadAsync(activeSession, targetFile, CancellationToken.None);
        SmokeHelpers.Check(resolved.Url == cdnUrl, $"Expected resolved Pan123 CDN url {cdnUrl}, got {resolved.Url}");
        SmokeHelpers.Check(resolved.ExpectedMd5 == backend.ShareFileMd5, "Pan123 resolved ExpectedMd5 mismatch");
        SmokeHelpers.Check(resolved.SavedToDrive && !string.IsNullOrEmpty(resolved.CleanupToken), "Pan123 resolved must record temp folder cleanupToken");
        SmokeHelpers.Check(resolved.Headers.TryGetValue("Referer", out var referer) && referer == "https://yun.123pan.cn/", "Pan123 download header missing Referer");
        SmokeHelpers.Check(!resolved.ToString().Contains(cdnUrl, StringComparison.Ordinal), "NetdiskResolvedDownload.ToString must not leak URL");
        SmokeHelpers.Check(backend.RedirectHop1Calls == 1 && backend.RedirectHop2Calls == 1, "Pan123 redirect_url multi-hop not followed");
        SmokeHelpers.Check(backend.VerifiedSignedRequests >= 6, $"Expected verified CRC32 signed Pan123 requests >= 6, got {backend.VerifiedSignedRequests}");

        // 10. 清理边界验证：拒绝删除根或 PCL-MOON，仅删临时目录
        var forgedRootToken = """{"FolderId":"0","Name":"root","RootFolderId":"0"}""";
        var forgedPclMoonToken = $$"""{"FolderId":"{{MockPan123Backend.PclMoonFolderId}}","Name":"PCL-MOON","RootFolderId":"{{MockPan123Backend.PclMoonFolderId}}"}""";
        SmokeHelpers.Check(!await client.DeleteTemporaryFolderAsync(activeSession, forgedRootToken, CancellationToken.None), "Must refuse deleting root");
        SmokeHelpers.Check(!await client.DeleteTemporaryFolderAsync(activeSession, forgedPclMoonToken, CancellationToken.None), "Must refuse deleting PCL-MOON");
        SmokeHelpers.Check(await client.DeleteTemporaryFolderAsync(activeSession, resolved.CleanupToken, CancellationToken.None), "Temp folder trash must succeed");
        SmokeHelpers.Check(backend.TrashedIds.Count == 1 && backend.TrashedIds.TryPeek(out var trashedId) && trashedId >= 9100,
            "Pan123 trash must delete only the single temporary folder");

        Console.WriteLine($"[Pan123 E2E] signedReqs={backend.VerifiedSignedRequests}, signIns={backend.SignInCalls}, hops={backend.RedirectHop1Calls}+{backend.RedirectHop2Calls}, trashed={backend.TrashedIds.Count}");
        return resolved;
    }

    internal sealed class BaiduE2EContext : IDisposable
    {
        internal required BaiduSession Session { get; init; }
        internal required NetdiskResolvedDownload Resolved { get; init; }
        internal required MockBaiduBackend Backend { get; init; }
        internal required BaiduNetdiskClient Client { get; init; }
        internal required HttpClient Http { get; init; }
        internal required HttpMessageHandler Handler { get; init; }

        public void Dispose()
        {
            Http.Dispose();
            Handler.Dispose();
        }
    }

    internal static async Task<BaiduE2EContext> RunBaiduProtocolE2EAsync(string scratch, long fileSize, MemoryProfiler profiler)
    {
        var backend = new MockBaiduBackend { ShareFileSize = fileSize };
        var handler = new MockRouteHttpHandler(backend.HandleAsync);
        var http = new HttpClient(handler);

        var storeDir = Path.Combine(scratch, "store-baidu");
        var store = new BaiduSessionStore(storeDir);
        var deviceId = store.GetOrCreateDeviceId();
        SmokeHelpers.Check(BaiduSession.IsValidDeviceId(deviceId), $"Invalid Baidu DeviceId: {deviceId}");

        // 1. 手动 Cookie 校验（缺 BDUSS / 控制字符拦截）
        try
        {
            BaiduQrLoginClient.ValidateAndNormalizeCookie("STOKEN=abc; PANPSC=123");
            SmokeHelpers.Check(false, "Expected missing BDUSS to throw");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.AuthRequired, $"Expected AuthRequired, got {ex.ErrorKind}"); }

        try
        {
            BaiduQrLoginClient.ValidateAndNormalizeCookie("BDUSS=abc\r\nInjected: 1");
            SmokeHelpers.Check(false, "Expected control chars in Cookie to throw");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.AuthRequired, $"Expected AuthRequired, got {ex.ErrorKind}"); }

        var normalizedManual = BaiduQrLoginClient.ValidateAndNormalizeCookie("Cookie: BDUSS=testbduss; STOKEN=teststoken");
        SmokeHelpers.Check(normalizedManual.Contains("BDUSS=testbduss", StringComparison.Ordinal), "Manual cookie normalization failed");

        // 2. 二维码完整状态机：waiting -> scanned -> confirmed -> ExchangeQrResultAsync -> DPAPI 持久化
        // 使用共享 http 验证 ExchangeQrResultAsync 不会误 Dispose 外部 HttpClient
        var qrClient = new BaiduQrLoginClient(http);
        profiler.TrackWeakRef("baidu-qr-client-e2e", qrClient, 0);
        var qrSession = await qrClient.StartQrAsync(CancellationToken.None);
        SmokeHelpers.Check(BaiduQrLoginClient.IsTrustedQrImageUrl(qrSession.ImageUrl), $"Untrusted QR image URL: {qrSession.ImageUrl}");

        var poll1 = await qrClient.PollQrAsync(qrSession, CancellationToken.None);
        SmokeHelpers.Check(poll1.State == BaiduQrPollState.Waiting, $"Expected Waiting, got {poll1.State}");
        var poll2 = await qrClient.PollQrAsync(qrSession, CancellationToken.None);
        SmokeHelpers.Check(poll2.State == BaiduQrPollState.Scanned, $"Expected Scanned, got {poll2.State}");
        var poll3 = await qrClient.PollQrAsync(qrSession, CancellationToken.None);
        SmokeHelpers.Check(poll3.State == BaiduQrPollState.Confirmed, $"Expected Confirmed, got {poll3.State}");

        var session = await qrClient.ExchangeQrResultAsync(poll3, deviceId, CancellationToken.None, innerHandler: handler);
        SmokeHelpers.Check(session.HasCookie, "Exchanged Baidu session missing BDUSS");
        SmokeHelpers.Check(!session.ToString().Contains(MockBaiduBackend.ValidBduss, StringComparison.Ordinal), "BaiduSession.ToString leaked BDUSS");
        store.Save(session);
        var loadedSession = store.Load();
        SmokeHelpers.Check(loadedSession is not null && loadedSession.HasCookie && loadedSession.DeviceId == deviceId, "Baidu DPAPI roundtrip failed");

        var client = new BaiduNetdiskClient(http, new BaiduNetdiskClientOptions
        {
            ConfirmDelay = TimeSpan.FromMilliseconds(5),
            DelayAsync = (_, _) => Task.CompletedTask
        });

        var account = await client.GetAccountInfoAsync(loadedSession!, CancellationToken.None);
        SmokeHelpers.Check(account.Nickname == "模拟百度用户" && account.UserId == MockBaiduBackend.UserUk, "Baidu account info mismatch");

        // 3. share/verify 提取码验证：缺码 / 错码 / 正确
        var shareLink = new NetdiskShareLink(NetdiskProviderKind.Baidu, $"https://pan.baidu.com/s/1{MockBaiduBackend.ValidShortId}", MockBaiduBackend.ValidShortId);
        try
        {
            await client.ListShareAsync(shareLink, "", loadedSession, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected Baidu PasscodeRequired");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.PasscodeRequired, $"Expected PasscodeRequired, got {ex.ErrorKind}"); }

        try
        {
            await client.ListShareAsync(shareLink.WithPasscode("bad1"), "", loadedSession, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected Baidu InvalidPasscode");
        }
        catch (NetdiskException ex) { SmokeHelpers.Check(ex.ErrorKind == NetdiskErrorKind.InvalidPasscode, $"Expected InvalidPasscode, got {ex.ErrorKind}"); }

        // 4. 本人分享免转存判定
        backend.ShareOwnedBySelf = true;
        var ownListing = await client.ListShareAsync(shareLink.WithPasscode(MockBaiduBackend.ValidPasscode), "", loadedSession, CancellationToken.None);
        var ownFile = ownListing.Entries.Single().ShareFile!;
        var ownResolved = await client.ResolveDownloadAsync(loadedSession!, ownFile, CancellationToken.None);
        SmokeHelpers.Check(!ownResolved.SavedToDrive && string.IsNullOrEmpty(ownResolved.CleanupToken), "Own share must skip transfer");
        SmokeHelpers.Check(backend.TransferCalls == 0, "Own share must not call /share/transfer");
        SmokeHelpers.Check(ownResolved.Profile == "baidu_preview" && ownResolved.Url == backend.PreviewDownloadUrl, "Own share preview resolve failed");

        // 5. 非本人分享：路径越界拦截 + 回滚清理
        backend.ShareOwnedBySelf = false;
        var otherListing = await client.ListShareAsync(shareLink.WithPasscode(MockBaiduBackend.ValidPasscode), "", loadedSession, CancellationToken.None);
        var otherFile = otherListing.Entries.Single().ShareFile!;

        backend.InjectPathTraversalOnTransfer = true;
        var deletesBeforeTraversal = backend.DeleteCalls;
        try
        {
            await client.ResolveDownloadAsync(loadedSession!, otherFile, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected path traversal rejection");
        }
        catch (NetdiskException) { }
        SmokeHelpers.Check(backend.DeleteCalls == deletesBeforeTraversal + 1, "Path traversal failure must rollback temp dir");
        backend.InjectPathTraversalOnTransfer = false;

        // 6. 转存后取链全部失败 -> 自动回滚清理临时目录
        backend.LocateMode = BaiduLocateMode.AllFail;
        var deletesBeforeAllFail = backend.DeleteCalls;
        try
        {
            await client.ResolveDownloadAsync(loadedSession!, otherFile, CancellationToken.None);
            SmokeHelpers.Check(false, "Expected failure when all 3 locate tiers fail");
        }
        catch (NetdiskException) { }
        SmokeHelpers.Check(backend.DeleteCalls == deletesBeforeAllFail + 1, "All-fail resolve after transfer must rollback temp dir");

        // 7. 三层取链逐级回退验证：
        // 7a. 预览失败 -> 普通 locatedownload
        backend.LocateMode = BaiduLocateMode.FallbackToNormalLocate;
        var normalResolved = await client.ResolveDownloadAsync(loadedSession!, otherFile, CancellationToken.None);
        SmokeHelpers.Check(normalResolved.SavedToDrive && normalResolved.Profile == "baidu" && normalResolved.Url == backend.NormalDownloadUrl,
            $"Expected fallback to normal locatedownload, got profile={normalResolved.Profile}, url={normalResolved.Url}");
        SmokeHelpers.Check(await client.DeleteTemporaryFolderAsync(loadedSession!, normalResolved.CleanupToken, CancellationToken.None), "Cleanup after normal fallback failed");

        // 7b. 预览+普通失败 -> filemetas dlink
        backend.LocateMode = BaiduLocateMode.FallbackToFileMetas;
        var metasResolved = await client.ResolveDownloadAsync(loadedSession!, otherFile, CancellationToken.None);
        SmokeHelpers.Check(metasResolved.SavedToDrive && metasResolved.Profile == "baidu" && metasResolved.Url == backend.FileMetasDownloadUrl,
            $"Expected fallback to filemetas dlink, got profile={metasResolved.Profile}, url={metasResolved.Url}");
        SmokeHelpers.Check(await client.DeleteTemporaryFolderAsync(loadedSession!, metasResolved.CleanupToken, CancellationToken.None), "Cleanup after filemetas fallback failed");

        // 7c. 预览成功（getuinfo + report/user + RC4 + locatedownload use=1）+ 复用临时副本刷新直链
        backend.LocateMode = BaiduLocateMode.PreviewSuccess;
        var previewResolved = await client.ResolveDownloadAsync(loadedSession!, otherFile, CancellationToken.None);
        SmokeHelpers.Check(previewResolved.SavedToDrive && previewResolved.Profile == "baidu_preview" && previewResolved.Url == backend.PreviewDownloadUrl,
            $"Expected preview success, got profile={previewResolved.Profile}, url={previewResolved.Url}");
        SmokeHelpers.Check(!previewResolved.ToString().Contains(MockBaiduBackend.ValidBduss, StringComparison.Ordinal), "Baidu NetdiskResolvedDownload.ToString leaked BDUSS");

        var transfersBeforeRefresh = backend.TransferCalls;
        backend.PreviewDownloadUrl = "https://d.pcs.baidu.com/file/preview-pack-refreshed.zip?sig=p2";
        var refreshed = await client.RefreshDownloadAsync(loadedSession!, previewResolved, CancellationToken.None);
        SmokeHelpers.Check(refreshed.ReusedExisting && refreshed.Url == backend.PreviewDownloadUrl, "Baidu refresh must reuse existing copy and return fresh URL");
        SmokeHelpers.Check(backend.TransferCalls == transfersBeforeRefresh, "Baidu refresh must not re-transfer file");

        // 8. 非法清理路径边界拦截（绝不删根或 /PCL-MOON）
        var deletesBeforeForbidden = backend.DeleteCalls;
        SmokeHelpers.Check(!await client.DeleteTemporaryFolderAsync(loadedSession!, "/", CancellationToken.None), "Must refuse deleting /");
        SmokeHelpers.Check(!await client.DeleteTemporaryFolderAsync(loadedSession!, "/PCL-MOON", CancellationToken.None), "Must refuse deleting /PCL-MOON");
        SmokeHelpers.Check(!await client.DeleteTemporaryFolderAsync(loadedSession!, "/PCL-MOON/../other", CancellationToken.None), "Must refuse path traversal delete");
        SmokeHelpers.Check(backend.DeleteCalls == deletesBeforeForbidden, "Forbidden delete paths must never call /api/filemanager");

        Console.WriteLine($"[Baidu E2E] qrPolls={backend.QrPollCount}, previewLocates={backend.PreviewLocateCalls}, normalLocates={backend.NormalLocateCalls}, fileMetas={backend.FileMetasCalls}, deletes={backend.DeleteCalls}");
        return new BaiduE2EContext
        {
            Session = loadedSession!,
            Resolved = refreshed,
            Backend = backend,
            Client = client,
            Http = http,
            Handler = handler
        };
    }
}
