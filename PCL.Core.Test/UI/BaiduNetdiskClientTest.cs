using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class BaiduNetdiskClientTest
{
    private sealed class RouteHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [TestMethod]
    public void CookieValidationAndDeviceIdAndRc4WorkCorrectly()
    {
        var normalized = BaiduQrLoginClient.ValidateAndNormalizeCookie("Cookie: BDUSS=abc123; STOKEN=xyz; empty=");
        Assert.IsTrue(normalized.Contains("BDUSS=abc123"));
        Assert.IsTrue(normalized.Contains("STOKEN=xyz"));
        Assert.ThrowsExactly<NetdiskException>(() => BaiduQrLoginClient.ValidateAndNormalizeCookie("STOKEN=only"));
        Assert.ThrowsExactly<NetdiskException>(() => BaiduQrLoginClient.ValidateAndNormalizeCookie("BDUSS=bad\nline"));

        var deviceId = BaiduSession.GenerateDeviceId();
        Assert.IsTrue(BaiduSession.IsValidDeviceId(deviceId));

        var key = Encoding.UTF8.GetBytes("Key");
        var plain = Encoding.UTF8.GetBytes("Plaintext");
        var cipher = BaiduLocalPreviewClient.Rc4Transform(key, plain);
        var decrypted = BaiduLocalPreviewClient.Rc4Transform(key, cipher);
        CollectionAssert.AreEqual(plain, decrypted);

        Assert.IsTrue(BaiduLocalPreviewClient.IsAllowedDownloadUrl("https://d.pcs.baidu.com/file/x"));
        Assert.IsTrue(BaiduLocalPreviewClient.IsAllowedDownloadUrl("https://bj.baidubce.com/x"));
        Assert.IsFalse(BaiduLocalPreviewClient.IsAllowedDownloadUrl("https://evil.example/x"));
        Assert.IsFalse(BaiduLocalPreviewClient.IsAllowedDownloadUrl("https://u:p@d.pcs.baidu.com/x"));
    }

    [TestMethod]
    public void SessionStoreRoundTripsWithDpapiAndRedactsToString()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pcl-moon-baidu-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new BaiduSessionStore(dir);
            var dev = store.GetOrCreateDeviceId();
            var session = new BaiduSession("BDUSS=secret-bduss; STOKEN=secret-stoken", dev, "12345", "小明");
            Assert.IsFalse(session.ToString().Contains("secret-bduss"));
            store.Save(session);

            var loaded = store.Load();
            Assert.IsNotNull(loaded);
            Assert.AreEqual(dev, loaded.DeviceId);
            Assert.AreEqual("小明", loaded.Nickname);
            Assert.IsTrue(loaded.HasCookie);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task QrLoginFlowStartPollAndExchangeWork()
    {
        var handler = new RouteHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/v2/api/getqrcode"))
                return Task.FromResult(JsonResponse("{\"errno\":0,\"imgurl\":\"passport.baidu.com/v2/api/qrcode?sign=s1\",\"sign\":\"s1\"}"));
            if (url.Contains("/channel/unicast"))
                return Task.FromResult(JsonResponse("{\"errno\":0,\"channel_v\":\"{\\\"status\\\":0,\\\"v\\\":\\\"temp-token\\\"}\"}"));
            if (url.Contains("/v3/login/main/qrbdusslogin"))
            {
                var r = JsonResponse("{\"errno\":0}");
                r.Headers.TryAddWithoutValidation("Set-Cookie", "BDUSS=qr-bduss; Path=/");
                return Task.FromResult(r);
            }
            if (url.Contains("/disk/main"))
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
                r.Headers.TryAddWithoutValidation("Set-Cookie", "STOKEN=qr-stoken; Path=/");
                return Task.FromResult(r);
            }
            return Task.FromResult(JsonResponse("{\"errno\":-1}", HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        var qrClient = new BaiduQrLoginClient(http);
        var qr = await qrClient.StartQrAsync(CancellationToken.None);
        Assert.IsTrue(BaiduQrLoginClient.IsTrustedQrImageUrl(qr.ImageUrl));
        Assert.AreEqual("s1", qr.Sign);

        var poll = await qrClient.PollQrAsync(qr, CancellationToken.None);
        Assert.AreEqual(BaiduQrPollState.Confirmed, poll.State);

        var session = await qrClient.ExchangeQrResultAsync(poll, BaiduSession.GenerateDeviceId(), CancellationToken.None, innerHandler: handler);
        Assert.IsTrue(session.HasCookie);
        // 回归验证：传入 innerHandler 走外部 _http 分支后，共享 _http 不得被释放。
        var qr2 = await qrClient.StartQrAsync(CancellationToken.None);
        Assert.AreEqual("s1", qr2.Sign);
        await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
            qrClient.ExchangeQrResultAsync(new BaiduQrPollResult(BaiduQrPollState.Waiting), BaiduSession.GenerateDeviceId(), CancellationToken.None, innerHandler: handler));
    }

    [TestMethod]
    public async Task LocalPreviewFallsBackThroughThreeLayersAndPreservesAuthExpired()
    {
        var secret = "preview-secret";
        var uid = "987654";
        var encodedUinfo = Convert.ToBase64String(BaiduLocalPreviewClient.Rc4Transform(Encoding.UTF8.GetBytes(uid), Encoding.UTF8.GetBytes(secret)));

        // 层 1：预览成功
        using (var http1 = new HttpClient(new RouteHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("method=uinfo")) return Task.FromResult(JsonResponse("{\"errno\":0,\"vip_type\":\"2\"}"));
            if (url.Contains("/v2/sapi/center/getuinfo")) return Task.FromResult(JsonResponse($"{{\"errno\":0,\"uid\":\"{uid}\"}}"));
            if (url.Contains("/api/report/user")) return Task.FromResult(JsonResponse($"{{\"errno\":0,\"uinfo\":\"{encodedUinfo}\"}}"));
            if (url.Contains("method=locatedownload") && url.Contains("use=1"))
                return Task.FromResult(JsonResponse("{\"urls\":[{\"encrypt\":1,\"url\":\"https://bad.pcs.baidu.com/enc\"},{\"encrypt\":0,\"url\":\"https://d.pcs.baidu.com/preview\"}]}"));
            return Task.FromResult(JsonResponse("{\"errno\":-1}"));
        })))
        {
            var preview = new BaiduLocalPreviewClient(http1);
            var res = await preview.ResolveAsync("BDUSS=abc", BaiduSession.GenerateDeviceId(), "/PCL-MOON/tr_1/a.zip", "123");
            Assert.IsTrue(res.IsPreview);
            Assert.AreEqual("baidu_preview", res.Profile);
            Assert.AreEqual("https://d.pcs.baidu.com/preview", res.Url);
        }

        // 层 2 & 层 3：预览失败 -> 普通 locatedownload 失败 -> filemetas dlink
        using (var http3 = new HttpClient(new RouteHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("method=uinfo")) return Task.FromResult(JsonResponse("{\"errno\":0,\"vip_type\":\"0\"}"));
            if (url.Contains("/v2/sapi/center/getuinfo")) return Task.FromResult(JsonResponse("{\"errno\":1}"));
            if (url.Contains("method=locatedownload")) return Task.FromResult(JsonResponse("{\"errno\":31023}"));
            if (url.Contains("/api/filemetas"))
                return Task.FromResult(JsonResponse("{\"errno\":0,\"info\":[{\"fs_id\":\"123\",\"dlink\":\"https://d.pcs.baidu.com/dlink\"}]}"));
            return Task.FromResult(JsonResponse("{\"errno\":-1}"));
        })))
        {
            var preview = new BaiduLocalPreviewClient(http3);
            var res = await preview.ResolveAsync("BDUSS=abc", BaiduSession.GenerateDeviceId(), "/PCL-MOON/tr_1/a.zip", "123");
            Assert.IsFalse(res.IsPreview);
            Assert.AreEqual("baidu", res.Profile);
            Assert.AreEqual("https://d.pcs.baidu.com/dlink", res.Url);
        }

        // 登录失效 -6 必须直接抛出，不可吞掉回退
        using (var httpAuth = new HttpClient(new RouteHandler((_, _) =>
            Task.FromResult(JsonResponse("{\"errno\":-6}")))))
        {
            var preview = new BaiduLocalPreviewClient(httpAuth);
            var ex = await Assert.ThrowsExactlyAsync<NetdiskException>(() =>
                preview.ResolveAsync("BDUSS=abc", BaiduSession.GenerateDeviceId(), "/PCL-MOON/tr_1/a.zip", "123"));
            Assert.AreEqual(NetdiskErrorKind.AuthExpired, ex.ErrorKind);
        }
    }

    [TestMethod]
    public async Task TransferRollbackOnResolveFailureAndDeleteRejectsUnsafePaths()
    {
        var deleted = new List<string>();
        var createdTemp = "";
        var handler = new RouteHandler(async (req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("method=uinfo"))
                return JsonResponse("{\"errno\":0,\"uk\":\"999\",\"vip_type\":0}");
            if (url.Contains("/api/create"))
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (body.Contains("tr_"))
                    createdTemp = Uri.UnescapeDataString(body.Split("path=")[1].Split('&')[0]);
                return JsonResponse("{\"errno\":0}");
            }
            if (url.Contains("/share/transfer"))
                return JsonResponse($"{{\"errno\":0,\"extra\":{{\"list\":[{{\"to_fs_id\":\"888\",\"to\":\"{createdTemp}/pack.zip\"}}]}}}}");
            if (url.Contains("/api/list"))
                return JsonResponse($"{{\"errno\":0,\"list\":[{{\"fs_id\":\"888\",\"isdir\":0,\"size\":10,\"path\":\"{createdTemp}/pack.zip\",\"server_filename\":\"pack.zip\"}}]}}");
            if (url.Contains("/api/filemanager"))
            {
                deleted.Add(await req.Content!.ReadAsStringAsync());
                return JsonResponse("{\"errno\":0}");
            }
            // 所有取链接口返回失败触发回滚
            return JsonResponse("{\"errno\":1}");
        });

        using var http = new HttpClient(handler);
        var client = new BaiduNetdiskClient(http, new BaiduNetdiskClientOptions { ConfirmDelay = TimeSpan.Zero });
        var session = new BaiduSession("BDUSS=abc", BaiduSession.GenerateDeviceId());

        Assert.IsFalse(await client.DeleteTemporaryFolderAsync(session, "/PCL-MOON", CancellationToken.None));
        Assert.IsFalse(await client.DeleteTemporaryFolderAsync(session, "/PCL-MOON/other", CancellationToken.None));
        Assert.IsTrue(BaiduNetdiskClient.IsSafeTempDirectory("/PCL-MOON/tr_" + Guid.NewGuid().ToString("N")));
        Assert.IsTrue(BaiduNetdiskClient.IsSafeTempDirectory("/PCL-MOON/tr_" + Guid.NewGuid().ToString("D")));

        var file = new NetdiskShareFile(
            NetdiskProviderKind.Baidu,
            "https://pan.baidu.com/s/1abc",
            "abc",
            "",
            "777",
            "pack.zip",
            10,
            null,
            "pack.zip",
            shareNumericId: "555",
            uk: "111",
            sekey: "",
            remotePath: "/pack.zip");

        await Assert.ThrowsExactlyAsync<NetdiskException>(() => client.ResolveDownloadAsync(session, file, CancellationToken.None));
        Assert.AreEqual(1, deleted.Count);
        Assert.IsTrue(Uri.UnescapeDataString(deleted[0]).Contains(createdTemp));
    }
}
