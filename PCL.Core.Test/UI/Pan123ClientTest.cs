using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class Pan123ClientTest
{
    private sealed class RouteHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK, string? retryAfter = null)
    {
        var resp = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (retryAfter is not null) resp.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return resp;
    }

    private static string FakeJwt(long expUnixSeconds)
    {
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"exp\":{expUnixSeconds}}}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{header}.{payload}.sig";
    }

    [TestMethod]
    public void MakeSignAndCrc32MatchDartReference()
    {
        Assert.AreEqual("cbf43926", Pan123Client.Crc32Hex("123456789"));
        var (authKey, authValue) = Pan123Client.MakeSign("/b/api/user/info", epochSeconds: 1700000000, nonce: 42);
        // 1700000000 + 57600 = 1700057600 -> 2023-11-15 14:13 UTC
        const string table = "adefghlmyijnopkqrstubcvwsz";
        var mapped = string.Concat("202311151413".Select(c => table[c - '0']));
        var expectedKey = Pan123Client.Crc32Hex(mapped);
        var expectedValue = $"1700000000-42-{Pan123Client.Crc32Hex($"1700000000|42|/b/api/user/info|web|3|{expectedKey}")}";
        Assert.AreEqual(expectedKey, authKey);
        Assert.AreEqual(expectedValue, authValue);
    }

    [TestMethod]
    public void DecodeDownloadUrlHandlesBase64Params()
    {
        const string target = "https://dl.123pan.cn/file.zip?sig=abc";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(target));
        var wrapped = "https://yun.123pan.cn/download-v2/?params=" + Uri.EscapeDataString(b64);
        Assert.AreEqual(target, Pan123Client.DecodeDownloadUrl(wrapped));
        Assert.IsNull(Pan123Client.DecodeDownloadUrl("https://yun.123pan.cn/download-v2/?params=" +
            Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes("https://u:p@bad.example/a")))));
    }

    [TestMethod]
    public void SessionStoreRoundTripsWithDpapiAndRedactsToString()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pcl-moon-pan123-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Pan123SessionStore(dir);
            var session = new Pan123Session("secret-jwt", "user@example.com", "secret-pass", rememberPassword: true, "1001", "1111111111111111");
            Assert.IsFalse(session.ToString().Contains("secret-jwt"));
            Assert.IsFalse(session.ToString().Contains("secret-pass"));
            store.Save(session);

            var loaded = store.Load();
            Assert.IsNotNull(loaded);
            Assert.AreEqual("secret-jwt", loaded.AccessToken);
            Assert.AreEqual("secret-pass", loaded.Password);
            Assert.IsTrue(loaded.RememberPassword);
            Assert.AreEqual("1001", loaded.UserId);

            var noPwd = new Pan123Session("jwt-only", "user@example.com", "ignored", rememberPassword: false, "1002", "2222222222222222");
            store.Save(noPwd);
            var loadedNoPwd = store.Load();
            Assert.IsNotNull(loadedNoPwd);
            Assert.AreEqual("", loadedNoPwd.Password);
            Assert.IsFalse(loadedNoPwd.RememberPassword);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task LoginDetectsCaptchaAndAutoRenewsExpiredJwtWithDeduplication()
    {
        var signInCalls = 0;
        var currentNow = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var freshJwt = FakeJwt(1_700_003_600);
        var handler = new RouteHandler(async (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/user/sign_in")
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (body.Contains("captcha-user"))
                    return JsonResponse("{\"code\":400,\"message\":\"请完成滑块验证码\"}");
                Interlocked.Increment(ref signInCalls);
                await Task.Delay(30);
                return JsonResponse($"{{\"code\":200,\"data\":{{\"token\":\"{freshJwt}\"}}}}");
            }
            if (path == "/b/api/user/info")
            {
                var auth = req.Headers.GetValues("authorization").First();
                if (auth == "Bearer " + freshJwt)
                    return JsonResponse("{\"code\":0,\"data\":{\"UID\":\"99\",\"Nickname\":\"测试\",\"SpaceUsed\":10,\"SpacePermanent\":1000,\"SpaceTemp\":0,\"Vip\":true}}");
                return JsonResponse("{\"code\":20101,\"message\":\"expired\"}");
            }
            return JsonResponse("{\"code\":-1}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new Pan123Client(http, new Pan123ClientOptions { Now = () => currentNow });

        var ex = await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
            client.LoginWithPasswordAsync("captcha-user", "pw", true, "uuid1", CancellationToken.None));
        Assert.AreEqual(NetdiskErrorKind.CaptchaRequired, ex.ErrorKind);

        var refreshed = new List<Pan123Session>();
        client.SessionRefreshed += s => refreshed.Add(s);

        var expiring = new Pan123Session(FakeJwt(1_700_000_030), "u", "p", rememberPassword: true, "99", "sameuuid");
        await Task.WhenAll(
            client.GetAccountInfoAsync(expiring, CancellationToken.None),
            client.GetAccountInfoAsync(expiring, CancellationToken.None));

        Assert.AreEqual(1, signInCalls);
        Assert.AreEqual(1, refreshed.Count);
        Assert.AreEqual(freshJwt, refreshed[0].AccessToken);
    }

    [TestMethod]
    public async Task AutoRenewalFailureTripsAutoLoginBlockedCircuitBreaker()
    {
        var signInCalls = 0;
        var handler = new RouteHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/user/sign_in")
            {
                signInCalls++;
                return Task.FromResult(JsonResponse("{\"code\":400,\"message\":\"密码错误\"}"));
            }
            return Task.FromResult(JsonResponse("{\"code\":20101,\"message\":\"expired\"}"));
        });

        using var http = new HttpClient(handler);
        var client = new Pan123Client(http);
        Pan123Session? latest = null;
        client.SessionRefreshed += s => latest = s;

        var session = new Pan123Session("old-token", "u", "bad-pass", rememberPassword: true, "1", "uuid-block");
        var ex = await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
            client.GetAccountInfoAsync(session, CancellationToken.None));
        Assert.AreEqual(NetdiskErrorKind.AuthExpired, ex.ErrorKind);
        Assert.IsNotNull(latest);
        Assert.IsTrue(latest.AutoLoginBlocked);
        Assert.AreEqual(1, signInCalls);

        // 熔断后不再请求 sign_in
        await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
            client.GetAccountInfoAsync(latest, CancellationToken.None));
        Assert.AreEqual(1, signInCalls);
    }

    [TestMethod]
    public async Task ShareListRetriesOnRateLimitAndDetectsPasscodeAndExpiry()
    {
        var shareAttempts = 0;
        var delays = new List<TimeSpan>();
        var handler = new RouteHandler((req, _) =>
        {
            var q = req.RequestUri!.Query;
            if (q.Contains("shareKey=rate"))
            {
                shareAttempts++;
                if (shareAttempts == 1)
                    return Task.FromResult(JsonResponse("{\"code\":100011,\"message\":\"too fast\"}"));
                return Task.FromResult(JsonResponse("{\"code\":0,\"data\":{\"Expired\":false,\"Next\":\"-1\",\"InfoList\":[{\"FileId\":\"11\",\"FileName\":\"pack.zip\",\"Type\":0,\"Size\":1024,\"Etag\":\"d41d8cd98f00b204e9800998ecf8427e\",\"S3KeyFlag\":\"node1-123\",\"StorageNode\":\"m1\"}]}}"));
            }
            if (q.Contains("shareKey=nopwd"))
                return Task.FromResult(JsonResponse("{\"code\":5103,\"message\":\"请输入提取码\"}"));
            if (q.Contains("shareKey=expired"))
                return Task.FromResult(JsonResponse("{\"code\":0,\"data\":{\"Expired\":true,\"InfoList\":[]}}"));
            return Task.FromResult(JsonResponse("{\"code\":0,\"data\":{}}"));
        });

        using var http = new HttpClient(handler);
        var client = new Pan123Client(http, new Pan123ClientOptions
        {
            ListDelay = TimeSpan.FromMilliseconds(600),
            ListWait = (d, _) => { delays.Add(d); return Task.CompletedTask; }
        });

        var listing = await client.ListShareAsync(new NetdiskShareLink(NetdiskProviderKind.Pan123, "https://www.123pan.com/s/rate", "rate"), "", null, CancellationToken.None);
        Assert.AreEqual(2, shareAttempts);
        Assert.AreEqual(1, listing.Entries.Count);
        Assert.AreEqual("d41d8cd98f00b204e9800998ecf8427e", listing.Entries[0].ShareFile!.Md5);
        Assert.IsTrue(delays.Count >= 1);

        var pwdEx = await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
            client.ListShareAsync(new NetdiskShareLink(NetdiskProviderKind.Pan123, "https://www.123pan.com/s/nopwd", "nopwd"), "", null, CancellationToken.None));
        Assert.AreEqual(NetdiskErrorKind.PasscodeRequired, pwdEx.ErrorKind);

        var expEx = await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
            client.ListShareAsync(new NetdiskShareLink(NetdiskProviderKind.Pan123, "https://www.123pan.com/s/expired", "expired"), "", null, CancellationToken.None));
        Assert.AreEqual(NetdiskErrorKind.ShareExpired, expEx.ErrorKind);
    }

    [TestMethod]
    public async Task TransferResolveFollowsRedirectsAndCleansOnlyTempSubfolder()
    {
        var trashed = new List<string>();
        string? createdTempName = null;
        var handler = new RouteHandler(async (req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/b/api/file/list/new") && url.Contains("parentFileId=0"))
                return JsonResponse("{\"code\":0,\"data\":{\"InfoList\":[{\"FileId\":\"500\",\"FileName\":\"PCL-MOON\",\"Type\":1}]}}");
            if (url.Contains("/b/api/file/upload_request"))
            {
                var body = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                createdTempName = doc.RootElement.GetProperty("fileName").GetString();
                return JsonResponse("{\"code\":0,\"data\":{\"Info\":{\"FileId\":\"600\"}}}");
            }
            if (url.Contains("node1.mshare.123pan.cn/b/api/restful/goapi/v1/file/copy/save/get?"))
                return JsonResponse("{\"code\":0,\"data\":{\"finished\":true,\"status\":2}}");
            if (url.Contains("node1.mshare.123pan.cn/b/api/restful/goapi/v1/file/copy/save"))
                return JsonResponse("{\"code\":0,\"data\":{\"taskID\":\"t1\"}}");
            if (url.Contains("/b/api/file/list/new") && url.Contains("parentFileId=600"))
                return JsonResponse("{\"code\":0,\"data\":{\"InfoList\":[{\"FileId\":\"700\",\"FileName\":\"pack.zip\",\"Type\":0,\"Size\":42,\"Etag\":\"0123456789abcdef0123456789abcdef\",\"S3KeyFlag\":\"node1-abc\"}]}}");
            if (url.Contains("/api/file/download_info"))
            {
                var target = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://hop.example/step1"));
                var wrapped = "https://yun.123pan.cn/download-v2/?params=" + Uri.EscapeDataString(target);
                return JsonResponse($"{{\"code\":0,\"data\":{{\"DownloadUrl\":\"{wrapped}\"}}}}");
            }
            if (url == "https://hop.example/step1")
                return JsonResponse("{\"data\":{\"redirect_url\":\"https://cdn.123pan.cn/final/pack.zip\"}}");
            if (url == "https://cdn.123pan.cn/final/pack.zip")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x50, 0x4b]) };
            if (url.Contains("/b/api/file/trash"))
            {
                trashed.Add(await req.Content!.ReadAsStringAsync());
                return JsonResponse("{\"code\":0,\"data\":{}}");
            }
            return JsonResponse("{\"code\":-1}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new Pan123Client(http, new Pan123ClientOptions { TaskDelay = TimeSpan.Zero });
        var session = new Pan123Session(FakeJwt(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600), "u", "p", true, "1", "u1");
        var file = new NetdiskShareFile(
            NetdiskProviderKind.Pan123,
            "https://www.123pan.com/s/k1",
            "k1",
            "",
            "11",
            "pack.zip",
            42,
            "0123456789abcdef0123456789abcdef",
            "pack.zip",
            s3KeyFlag: "node1-abc",
            etag: "0123456789abcdef0123456789abcdef");

        var resolved = await client.ResolveDownloadAsync(session, file, CancellationToken.None);
        Assert.AreEqual("https://cdn.123pan.cn/final/pack.zip", resolved.Url);
        Assert.AreEqual("pan123", resolved.Profile);
        Assert.AreEqual("pack.zip", resolved.ToString());
        Assert.IsFalse(resolved.ToString().Contains("cdn.123pan.cn"));
        Assert.AreEqual("0123456789abcdef0123456789abcdef", resolved.ExpectedMd5);
        Assert.IsTrue(createdTempName!.StartsWith("tmp_"));

        // 拒绝删非 tmp_ 目录
        Assert.IsFalse(await client.DeleteTemporaryFolderAsync(session, "{\"FolderId\":\"500\",\"Name\":\"PCL-MOON\",\"RootFolderId\":\"500\"}", CancellationToken.None));
        Assert.IsTrue(await client.DeleteTemporaryFolderAsync(session, resolved.CleanupToken, CancellationToken.None));
        Assert.AreEqual(1, trashed.Count);
        Assert.IsTrue(trashed[0].Contains(createdTempName));
    }
}
