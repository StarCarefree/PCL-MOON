using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class QuarkOpenClientTest
{
    private const string Share = "https://pan.quark.cn/s/e3f623dd58d6";
    private const string Access = "owned-access-token";
    private const string Refresh = "owned-refresh-token";
    private const string Stoken = "secret-share-token";
    private const string Signed = "https://cdn.example/owned?sig=secret-download-query";

    private const string SinglePath = "/open/v1/file/get_download_url";
    private const string BatchPath = "/open/v1/file/multi_get_download_url";
    private const long LargeSize = 235_008_058;

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Paths.Add(request.RequestUri!.AbsolutePath);
            return respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private static QuarkOpenSession Session() => new(Access, Refresh, "device-1", 0, 0);

    private static void Redacted(Exception exception)
    {
        var text = exception.ToString();
        Assert.IsFalse(text.Contains(Access, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(Refresh, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(Stoken, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("secret-download-query", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("secret-page", StringComparison.Ordinal));
    }

    private static Dictionary<string, object?> FileItem(string fid = "owned-fid", long size = LargeSize, string name = "pack.mrpack") => new()
    {
        ["fid"] = fid,
        ["file_name"] = name,
        ["size"] = size,
        ["download_url"] = Signed
    };

    private static Handler StandardHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> download,
        string fid = "owned-fid", bool owner = false) => new(async (request, ct) =>
    {
        if (request.RequestUri!.Host == "drive-pc.quark.cn")
            return request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
                ? Json(new { code = 0, data = new { stoken = Stoken } })
                : Json(new { data = new { list = new[] { new { file_name = "pack.mrpack", fid = owner ? fid : "share-fid", dir = false, size = LargeSize, share_fid_token = "file-token" } } } });
        switch (request.RequestUri.AbsolutePath)
        {
            case "/open/v1/dir":
                return Json(new { status = 0, data = new { fid = "folder-fid" } });
            case "/open/v1/file/list":
            case "/open/v1/share/save_as_dir":
                return Json(new { status = 0, data = new { last_page = true, file_list = Array.Empty<object>(), pdir_fid = "" } });
            case "/open/v1/share/saveas":
                if (owner)
                {
                    var response = Json(new { status = -1, errno = 41017 });
                    response.StatusCode = HttpStatusCode.BadRequest;
                    return response;
                }
                return Json(new { status = 0, data = new { status = 2, fid } });
            default:
                return await download(request, ct);
        }
    });

    private static async Task AssertBatchRequest(HttpRequestMessage request, CancellationToken ct, string fid, string access = Access)
    {
        Assert.AreEqual(BatchPath, request.RequestUri!.AbsolutePath);
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
        Assert.AreEqual(access, request.Headers.Authorization?.Parameter);
        Assert.IsFalse(request.Headers.Contains("Cookie"));
        var tm = request.Headers.GetValues("x-pan-tm").Single();
        Assert.AreEqual(QuarkOpenClient.Sign("POST", BatchPath, tm), request.Headers.GetValues("x-pan-token").Single());
        Assert.AreEqual(QuarkOpenClient.ClientId, request.Headers.GetValues("x-pan-client-id").Single());
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Assert.AreEqual(1, body.RootElement.EnumerateObject().Count());
        var fids = body.RootElement.GetProperty("fids");
        Assert.AreEqual(1, fids.GetArrayLength());
        Assert.AreEqual(fid, fids[0].GetString());
    }

    [TestMethod]
    public void SupportsCloudDeleteIsTrue()
    {
        Assert.IsTrue(QuarkOpenClient.SupportsCloudDelete);
    }

    [TestMethod]
    public async Task DeleteOwnedFileAsyncUsesDeleteEndpointAndTreats21001AsSuccess()
    {
        var callCount = 0;
        using var handler = new Handler(async (request, ct) =>
        {
            callCount++;
            Assert.AreEqual("/open/v1/file/delete", request.RequestUri!.AbsolutePath);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var list = body.RootElement.GetProperty("fid_list");
            Assert.AreEqual(1, list.GetArrayLength());
            Assert.AreEqual("owned-fid", list[0].GetString());
            if (callCount == 1)
                return Json(new { status = 0, errno = 0, data = new { task_id = "del-1" } });
            var missing = Json(new { status = -1, errno = 21001, error_info = "文件找不到" });
            missing.StatusCode = HttpStatusCode.NotFound;
            return missing;
        });
        using var http = new HttpClient(handler);
        var client = new QuarkOpenClient(http);
        Assert.IsTrue(await client.DeleteOwnedFileAsync(Session(), "owned-fid", CancellationToken.None));
        Assert.IsTrue(await client.DeleteOwnedFileAsync(Session(), "owned-fid", CancellationToken.None));
        Assert.AreEqual(2, callCount);
    }

    [TestMethod]
    public async Task DeleteOwnedFileAsyncThrowsWithErrorCodeOnUnexpectedBusinessError()
    {
        using var handler = new Handler((_, _) =>
            Task.FromResult(Json(new { status = 200, errno = 14019, message = "access restricted" })));
        using var http = new HttpClient(handler);
        var client = new QuarkOpenClient(http);
        var ex = await Assert.ThrowsExactlyAsync<QuarkOpenException>(
            () => client.DeleteOwnedFileAsync(Session(), "owned-fid", CancellationToken.None));
        Assert.AreEqual(14019, ex.ErrorCode);
    }

    [TestMethod]
    [DataRow("owned-fid", "owned-fid", false)]
    [DataRow("~request|tag", "~response|tag", false)]
    [DataRow("~request|tag", "raw-fid", false)]
    [DataRow("raw-fid", "~response|tag", false)]
    [DataRow("~share|tag", "~owner-response|tag", true)]
    public async Task DownloadPrefersMultiGetDownloadUrlAndAlignsCookieFormat(string fid, string returnedFid, bool owner)
    {
        using var handler = StandardHandler(async (request, ct) =>
        {
            await AssertBatchRequest(request, ct, fid);
            return Json(new { status = 0, data = new[] { FileItem(returnedFid) } });
        }, fid, owner);
        using var http = new HttpClient(handler);
        var owned = await new QuarkOpenClient(http).ResolveOwnedAsync(Session(), Share, "pack.mrpack", CancellationToken.None);
        Assert.AreEqual(Signed, owned.Download.Url);
        Assert.AreEqual(LargeSize, owned.ExpectedSize);
        Assert.AreEqual(fid, owned.OwnedFid);
        Assert.IsFalse(owned.ReusedExisting);
        Assert.AreEqual(!owner, owned.SavedToDrive);
        Assert.AreEqual("x_pan_client_id=third_party_agent;x_pan_access_token=" + Access, owned.Download.Headers["Cookie"]);
        Assert.IsFalse(owned.Download.Headers.ContainsKey("Authorization"));
        Assert.AreEqual(1, handler.Paths.Count(path => path == BatchPath));
        Assert.IsFalse(handler.Paths.Contains(SinglePath));
    }

    [TestMethod]
    public async Task BatchDownloadFallsBackToSingleWhenUnsupported()
    {
        using var handler = StandardHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == BatchPath)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(Json(new { status = 0, data = FileItem("owned-fid") }));
        });
        using var http = new HttpClient(handler);
        var owned = await new QuarkOpenClient(http).ResolveOwnedAsync(Session(), Share, "pack.mrpack", CancellationToken.None);
        Assert.AreEqual(Signed, owned.Download.Url);
        Assert.AreEqual(1, handler.Paths.Count(path => path == BatchPath));
        Assert.AreEqual(1, handler.Paths.Count(path => path == SinglePath));
    }

    [TestMethod]
    public async Task ResolveOwnedWithShareFileSkipsLocateRequest()
    {
        var shareFile = new QuarkShareFile("e3f623dd58d6", Stoken, "share-fid", "file-token", "pack.mrpack", LargeSize);
        using var handler = StandardHandler((request, _) =>
        {
            Assert.AreNotEqual("drive-pc.quark.cn", request.RequestUri!.Host);
            return Task.FromResult(Json(new { status = 0, data = new[] { FileItem("owned-fid") } }));
        });
        using var http = new HttpClient(handler);
        var owned = await new QuarkOpenClient(http).ResolveOwnedAsync(Session(), shareFile, CancellationToken.None);
        Assert.AreEqual(Signed, owned.Download.Url);
        Assert.AreEqual("owned-fid", owned.OwnedFid);
        Assert.IsTrue(owned.SavedToDrive);
    }

    [TestMethod]
    public async Task ReusesExistingFileWithoutCallingSaveAs()
    {
        var shareFile = new QuarkShareFile("e3f623dd58d6", Stoken, "share-fid", "file-token", "pack.mrpack", LargeSize);
        using var handler = new Handler((request, _) =>
        {
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/open/v1/dir" => Json(new { status = 0, data = new { fid = "folder-fid" } }),
                "/open/v1/file/list" => Json(new
                {
                    status = 0,
                    data = new
                    {
                        last_page = true,
                        file_list = new[] { new { fid = "existing-fid", filename = "pack.mrpack", size = LargeSize, parent_fid = "folder-fid", file_type = 1 } }
                    }
                }),
                BatchPath => Json(new { status = 0, data = new[] { FileItem("existing-fid") } }),
                "/open/v1/share/saveas" => throw new AssertFailedException("Must not save again when matching file exists."),
                _ => throw new AssertFailedException(request.RequestUri.AbsolutePath)
            });
        });
        using var http = new HttpClient(handler);
        var owned = await new QuarkOpenClient(http).ResolveOwnedAsync(Session(), shareFile, CancellationToken.None);
        Assert.IsFalse(owned.SavedToDrive);
        Assert.IsTrue(owned.ReusedExisting);
        Assert.AreEqual("existing-fid", owned.OwnedFid);
        Assert.AreEqual(0, handler.Paths.Count(path => path == "/open/v1/share/saveas"));
    }

    [TestMethod]
    public async Task MultipleSameNameFilesPickLatestInsteadOfThrowing()
    {
        var listCalls = 0;
        var shareFile = new QuarkShareFile("e3f623dd58d6", Stoken, "share-fid", "file-token", "pack.mrpack", 100);
        using var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/open/v1/dir")
                return Task.FromResult(Json(new { status = 0, data = new { fid = "folder-fid" } }));
            if (request.RequestUri.AbsolutePath == "/open/v1/share/save_as_dir")
                return Task.FromResult(Json(new { status = 0, data = new { pdir_fid = "" } }));
            if (request.RequestUri.AbsolutePath == "/open/v1/share/saveas")
                return Task.FromResult(Json(new { status = 0, data = new { status = 2, task_id = "task-1" } }));
            if (request.RequestUri.AbsolutePath == "/open/v1/file/list")
            {
                listCalls++;
                if (listCalls == 1)
                    return Task.FromResult(Json(new { status = 0, data = new { last_page = true, file_list = Array.Empty<object>() } }));
                return Task.FromResult(Json(new
                {
                    status = 0,
                    data = new
                    {
                        last_page = true,
                        file_list = new[]
                        {
                            new { fid = "latest-fid", filename = "pack.mrpack", size = 100, parent_fid = "folder-fid", file_type = 1 },
                            new { fid = "older-fid", filename = "pack.mrpack", size = 100, parent_fid = "folder-fid", file_type = 1 }
                        }
                    }
                }));
            }
            if (request.RequestUri.AbsolutePath == BatchPath)
                return Task.FromResult(Json(new { status = 0, data = new[] { FileItem("latest-fid", 100) } }));
            throw new AssertFailedException(request.RequestUri.AbsolutePath);
        });
        using var http = new HttpClient(handler);
        var owned = await new QuarkOpenClient(http).ResolveOwnedAsync(Session(), shareFile, CancellationToken.None);
        Assert.AreEqual("latest-fid", owned.OwnedFid);
        Assert.IsTrue(owned.SavedToDrive);
    }

    [TestMethod]
    public void AutoRenamedMatchAcceptsQuarkNumericSuffix()
    {
        Assert.IsTrue(QuarkOpenClient.IsAutoRenamedMatch("pack.mrpack", "pack.mrpack"));
        Assert.IsTrue(QuarkOpenClient.IsAutoRenamedMatch("pack(1).mrpack", "pack.mrpack"));
        Assert.IsTrue(QuarkOpenClient.IsAutoRenamedMatch("pack (2).mrpack", "pack.mrpack"));
        Assert.IsFalse(QuarkOpenClient.IsAutoRenamedMatch("other(1).mrpack", "pack.mrpack"));
        Assert.IsFalse(QuarkOpenClient.IsAutoRenamedMatch("pack(1).zip", "pack.mrpack"));
    }

    [TestMethod]
    public async Task LargeFileOver512MiBIsNotBlockedClientSide()
    {
        const long hugeSize = 1_500_000_000L;
        var shareFile = new QuarkShareFile("e3f623dd58d6", Stoken, "share-fid", "file-token", "huge.mrpack", hugeSize);
        using var handler = new Handler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/open/v1/dir" => Json(new { status = 0, data = new { fid = "folder-fid" } }),
            "/open/v1/file/list" or "/open/v1/share/save_as_dir" => Json(new { status = 0, data = new { last_page = true, file_list = Array.Empty<object>(), pdir_fid = "" } }),
            "/open/v1/share/saveas" => Json(new { status = 0, data = new { status = 2, fid = "huge-owned" } }),
            BatchPath => Json(new { status = 0, data = new[] { FileItem("huge-owned", hugeSize, "huge.mrpack") } }),
            _ => throw new AssertFailedException(request.RequestUri.AbsolutePath)
        }));
        using var http = new HttpClient(handler);
        var owned = await new QuarkOpenClient(http).ResolveOwnedAsync(Session(), shareFile, CancellationToken.None);
        Assert.AreEqual(hugeSize, owned.ExpectedSize);
        Assert.AreEqual("huge-owned", owned.OwnedFid);
    }

    [TestMethod]
    public async Task ErrorCodesExtractMemberHintAndSafeVipUrl()
    {
        using var handler = new Handler((_, _) =>
        {
            var response = Json(new
            {
                status = -1,
                errno = 32004,
                member_hint = "升级超级会员可转存更大文件",
                metadata = new { skill_vip_url = "https://pan.quark.cn/vip/upgrade" },
                error_info = Access + " " + Signed
            });
            response.StatusCode = HttpStatusCode.BadRequest;
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsExactlyAsync<QuarkOpenException>(() => new QuarkOpenClient(http).BeginAuthorizeAsync(CancellationToken.None));
        Assert.AreEqual(32004, ex.ErrorCode);
        StringAssert.Contains(ex.Message, "单文件大小");
        Assert.AreEqual("升级超级会员可转存更大文件", ex.MemberHint);
        Assert.AreEqual("https://pan.quark.cn/vip/upgrade", ex.VipUrl);
        Redacted(ex);
    }

    [TestMethod]
    public async Task ListShareAsyncUsesOpenPlatformAndRetainsShareFileWithoutLeakingJson()
    {
        using var handler = new Handler((request, _) =>
        {
            Assert.AreEqual("open-api-drive.quark.cn", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath == "/open/v1/share/detail")
                return Task.FromResult(Json(new { status = 0, data = new { token_info = new { stoken = Stoken } } }));
            if (request.RequestUri.AbsolutePath == "/open/v1/share/page_detail")
                return Task.FromResult(Json(new
                {
                    status = 0,
                    data = new
                    {
                        list = new object[]
                        {
                            new { file_name = "1.20.1", fid = "dir-fid", dir = true },
                            new { file_name = "pack.mrpack", fid = "f-1", dir = false, size = 456, share_fid_token = "file-token" }
                        }
                    }
                }));
            throw new AssertFailedException(request.RequestUri.AbsolutePath);
        });
        using var http = new HttpClient(handler);
        var listing = await new QuarkOpenClient(http).ListShareAsync(Session(), Share, "", CancellationToken.None);
        Assert.AreEqual(2, listing.Entries.Count);
        Assert.IsNotNull(listing.Entries[1].ShareFile);
        Assert.AreEqual("f-1", listing.Entries[1].ShareFile!.Fid);
        var json = JsonSerializer.Serialize(listing);
        Assert.IsFalse(json.Contains(Stoken, StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("file-token", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task BeginAuthorizeKeepsServerUrlAndPollPrioritizesAuthCode()
    {
        const string serverUrl = "https://pan.quark.cn/open/v1/oauth/agent?device_id=srv-dev&page_code=secret-page#/agent-oauth";
        var polledStatus = "pending";
        var polledCode = "";
        using var handler = new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/agent/v1/get_authorize_page_url")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.AreEqual("false", body.RootElement.GetProperty("is_cloud_agent").GetString());
                Assert.AreEqual("false", body.RootElement.GetProperty("is_unsure_agent").GetString());
                return Json(new { status = 0, data = new { authorize_page_url = serverUrl, page_code = "secret-page", device_id = "srv-dev" } });
            }
            if (request.RequestUri.AbsolutePath == "/agent/v1/oauth/get_aac_by_pagecode")
                return Json(new { status = 0, data = new { status = polledStatus, agent_auth_code = polledCode } });
            if (request.RequestUri.AbsolutePath == "/agent/v1/oauth/agent_auth_code")
            {
                var q = request.RequestUri.Query;
                StringAssert.Contains(q, "client_device_id=pcl-moon-stable");
                StringAssert.Contains(q, "device_name=PCL-MOON");
                StringAssert.Contains(q, "agent_id=mooncl");
                StringAssert.Contains(q, "work_dir=PCL-MOON");
                return Json(new { status = 0, data = new { access_token = Access, refresh_token = Refresh, device_id = "srv-dev" } });
            }
            throw new AssertFailedException(request.RequestUri.AbsolutePath);
        });
        using var http = new HttpClient(handler);
        var client = new QuarkOpenClient(http);
        var start = await client.BeginAuthorizeAsync("pcl-moon-stable", CancellationToken.None);
        Assert.AreEqual(serverUrl, start.PageUrl);

        Assert.IsNull(await client.PollAsync(start, CancellationToken.None));
        polledStatus = "confirmed";
        polledCode = "auth-code";
        var session = await client.PollAsync(start, CancellationToken.None);
        Assert.IsTrue(session?.Matches(Access, Refresh) == true);
    }

    [TestMethod]
    public async Task GetAccountInfoAndRevokeWork()
    {
        using var handler = new Handler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/open/v1/user/info" => Json(new { status = 0, data = new { user_id = "u1", nickname = "星遥", avatar_url = "https://pan.quark.cn/a.png", skill_vip_url = "https://pan.quark.cn/vip" } }),
            "/open/v1/user/get_vip_info" => Json(new { status = 0, data = new { vip_type = "SUPER_VIP", expires_in = 123456, used = 1000, capacity = 5000 } }),
            "/api/v3/oauth_access_token/revoke_auth" => Json(new { status = 0, data = new { reqId = "r1" } }),
            _ => throw new AssertFailedException(request.RequestUri.AbsolutePath)
        }));
        using var http = new HttpClient(handler);
        var client = new QuarkOpenClient(http);
        var info = await client.GetAccountInfoAsync(Session(), CancellationToken.None);
        Assert.AreEqual("星遥", info.Nickname);
        Assert.AreEqual("超级会员", info.DisplayVipType);
        Assert.AreEqual(4000L, info.RemainingBytes);
        Assert.IsTrue(info.IsVip);
        await client.RevokeAsync(Session(), CancellationToken.None);
        Assert.IsTrue(handler.Paths.Contains("/api/v3/oauth_access_token/revoke_auth"));
    }

    [TestMethod]
    public void IsDownloadUrlExpiringSoonParsesAuthKeyAndExpires()
    {
        var soon = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
        var later = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        Assert.IsTrue(QuarkOpenClient.IsDownloadUrlExpiringSoon($"https://cdn.example/f?auth_key={soon}-0-0-abc"));
        Assert.IsFalse(QuarkOpenClient.IsDownloadUrlExpiringSoon($"https://cdn.example/f?auth_key={later}-0-0-abc"));
        Assert.IsTrue(QuarkOpenClient.IsDownloadUrlExpiringSoon($"https://cdn.example/f?Expires={soon}"));
        Assert.IsFalse(QuarkOpenClient.IsDownloadUrlExpiringSoon($"https://cdn.example/f?Expires={later}"));
        Assert.IsFalse(QuarkOpenClient.IsDownloadUrlExpiringSoon("https://cdn.example/f"));
        Assert.IsTrue(QuarkOpenClient.IsDownloadUrlExpiringSoon(""));
    }

    [TestMethod]
    public async Task RefreshDownloadAsyncCallsBatchDownloadEndpoint()
    {
        using var handler = StandardHandler(async (request, ct) =>
        {
            await AssertBatchRequest(request, ct, "owned-fid");
            return Json(new { status = 0, data = new[] { FileItem("owned-fid") } });
        });
        using var http = new HttpClient(handler);
        var refreshed = await new QuarkOpenClient(http).RefreshDownloadAsync(Session(), "owned-fid", "pack.mrpack", LargeSize, CancellationToken.None);
        Assert.AreEqual(Signed, refreshed.Download.Url);
        Assert.AreEqual("owned-fid", refreshed.OwnedFid);
        Assert.IsFalse(refreshed.SavedToDrive);
        Assert.IsTrue(refreshed.ReusedExisting);
    }

    [TestMethod]
    public async Task BatchRefreshRetriesWithRotatedBearerAndCookieAndPersistsImmediately()
    {
        var attempts = 0;
        QuarkOpenSession? persisted = null;
        using var handler = StandardHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/agent/v1/oauth/access_token/rotate")
            {
                Assert.IsNull(request.Headers.Authorization);
                Assert.IsFalse(request.RequestUri.Query.Contains("access_token=", StringComparison.Ordinal));
                return Json(new { status = 0, data = new { access_token = "rotated-access", refresh_token = "rotated-refresh", device_id = "device-2" } });
            }
            attempts++;
            await AssertBatchRequest(request, ct, "owned-fid", attempts == 1 ? Access : "rotated-access");
            if (attempts == 1)
            {
                var expired = Json(new { status = -1, errno = 11001 });
                expired.StatusCode = HttpStatusCode.BadRequest;
                return expired;
            }
            Assert.IsTrue(persisted?.Matches("rotated-access", "rotated-refresh") == true);
            return Json(new { status = 0, data = new[] { FileItem() } });
        });
        using var http = new HttpClient(handler);
        var client = new QuarkOpenClient(http);
        client.SessionRefreshed += session => persisted = session;
        var owned = await client.ResolveOwnedAsync(Session(), Share, "pack.mrpack", CancellationToken.None);
        Assert.AreEqual(2, attempts);
        Assert.AreSame(persisted, owned.Session);
        Assert.AreEqual("x_pan_client_id=third_party_agent;x_pan_access_token=rotated-access", owned.Download.Headers["Cookie"]);
    }

    [TestMethod]
    public async Task BatchCancellationRemainsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = StandardHandler(async (request, ct) =>
        {
            Assert.AreEqual(BatchPath, request.RequestUri!.AbsolutePath);
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return Json(new { });
        });
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new QuarkOpenClient(http).ResolveOwnedAsync(Session(), Share, "pack.mrpack", cancellation.Token));
        Assert.AreEqual(cancellation.Token, ex.CancellationToken);
        Redacted(ex);
    }

    [TestMethod]
    public async Task DownloadLimitReportsServerSizeAndActualSaveState()
    {
        using var handler = StandardHandler((request, _) =>
        {
            var limit = Json(new { status = -1, errno = 23018, error_info = "download file size limit[52428800]" });
            limit.StatusCode = HttpStatusCode.BadRequest;
            return Task.FromResult(limit);
        }, owner: false);
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsExactlyAsync<QuarkOpenException>(() => new QuarkOpenClient(http).ResolveOwnedAsync(Session(), Share, "pack.mrpack", CancellationToken.None));
        Assert.AreEqual(23018, ex.ErrorCode);
        Assert.IsTrue(ex.SavedToDrive);
        StringAssert.Contains(ex.Message, "50 MiB");
        Redacted(ex);
    }

    [TestMethod]
    public void SignUsesMethodPathTimeAndDocumentedKey()
    {
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "POST&/open/v1/file/multi_get_download_url&1700000000000&cf134812e2de4032bd1cb7c3727e84b3"))).ToLowerInvariant();
        Assert.AreEqual(expected, QuarkOpenClient.Sign("POST", "/open/v1/file/multi_get_download_url", "1700000000000"));
    }

    [TestMethod]
    public void SessionFileDoesNotStorePlainToken()
    {
        var root = Directory.Exists(@"I:\tmp-pcl") ? @"I:\tmp-pcl" : Path.GetTempPath();
        var dir = Path.Combine(root, "pcl-moon-quark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "session.bin");
        try
        {
            QuarkOpenSessionFile.Save(path, Session());
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            Assert.IsFalse(text.Contains(Access, StringComparison.Ordinal));
            Assert.IsFalse(text.Contains(Refresh, StringComparison.Ordinal));
            var loaded = QuarkOpenSessionFile.TryLoad(path);
            Assert.IsNotNull(loaded);
            Assert.IsTrue(loaded.Matches(Access, Refresh));
            Assert.AreEqual("QuarkOpenSession", loaded.ToString());
        }
        finally { Directory.Delete(dir, true); }
    }
}
