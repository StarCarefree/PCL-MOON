using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.IO.Net;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace PCL.Core.Test.IO;

[TestClass]
public class DownloadSourcePolicyTest
{
    [TestMethod]
    [DataRow(0, false, false)]
    [DataRow(0, true, false)]
    [DataRow(1, false, false)]
    [DataRow(1, true, true)]
    [DataRow(2, false, true)]
    [DataRow(2, true, true)]
    public void PreferOfficial_RespectsModeAndSpeedState(int mode, bool officialFast, bool expected)
    {
        Assert.AreEqual(expected, DownloadSourcePolicy.PreferOfficial(mode, officialFast));
    }

    [TestMethod]
    public void OrderSources_DeduplicatesAndPreservesOrder()
    {
        var official = new[] { "https://official.example/a", "", "https://shared.example/x" };
        var mirror = new[] { "https://mirror.example/a", "https://shared.example/x", " " };

        CollectionAssert.AreEqual(
            new[] { "https://official.example/a", "https://shared.example/x", "https://mirror.example/a" },
            DownloadSourcePolicy.OrderSources(official, mirror, preferOfficial: true).ToArray());

        CollectionAssert.AreEqual(
            new[] { "https://mirror.example/a", "https://shared.example/x", "https://official.example/a" },
            DownloadSourcePolicy.OrderSources(official, mirror, preferOfficial: false).ToArray());
    }

    [TestMethod]
    public void BuildCommunityApiAttempts_ReturnsExpectedSequencesAndHandlesMissingMirror()
    {
        const string official = "https://api.modrinth.com/v2/project/sodium";
        const string mirror = "https://mod.mcimirror.top/modrinth/v2/project/sodium";

        CollectionAssert.AreEqual(
            new[] { (mirror, 5), (mirror, 10), (official, 15) },
            DownloadSourcePolicy.BuildCommunityApiAttempts(official, mirror, 0).ToArray());

        CollectionAssert.AreEqual(
            new[] { (official, 8), (mirror, 5), (official, 15), (mirror, 10) },
            DownloadSourcePolicy.BuildCommunityApiAttempts(official, mirror, 1).ToArray());

        CollectionAssert.AreEqual(
            new[] { (official, 5), (official, 15), (mirror, 10) },
            DownloadSourcePolicy.BuildCommunityApiAttempts(official, mirror, 2).ToArray());

        CollectionAssert.AreEqual(
            new[] { (mirror, 15) },
            DownloadSourcePolicy.BuildCommunityApiAttempts(mirror, mirror, 1).ToArray());

        CollectionAssert.AreEqual(
            new[] { (official, 15) },
            DownloadSourcePolicy.BuildCommunityApiAttempts(official, null, 1).ToArray());
    }

    [TestMethod]
    public void OrderCommunityDownloadUrls_ReordersOfficialAndCachedMirrorUrls()
    {
        const string mrOfficial = "https://cdn.modrinth.com/data/AANobbMI/versions/1/sodium.jar";
        const string mrMirror = "https://mod.mcimirror.top/data/AANobbMI/versions/1/sodium.jar";
        const string cfEdge = "https://edge.forgecdn.net/files/6767/951/jei.jar";
        const string cfOfficial = "https://mediafilez.forgecdn.net/files/6767/951/jei.jar";
        const string cfMirror = "https://mod.mcimirror.top/files/6767/951/jei.jar";
        const string customOfficial = "https://example.com/custom.jar";

        // 原始官方链接（含 edge 重定向规范化为 mediafilez 直出）在 0/1/2 下的排序
        CollectionAssert.AreEqual(new[] { mrMirror, mrOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([mrOfficial], 0).ToArray());
        CollectionAssert.AreEqual(new[] { mrOfficial, mrMirror },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([mrOfficial], 1).ToArray());
        CollectionAssert.AreEqual(new[] { mrOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([mrOfficial], 2).ToArray());

        CollectionAssert.AreEqual(new[] { cfMirror, cfOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([cfEdge], 0).ToArray());
        CollectionAssert.AreEqual(new[] { cfOfficial, cfMirror },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([cfEdge], 1).ToArray());
        CollectionAssert.AreEqual(new[] { cfOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([cfEdge], 2).ToArray());

        // 旧缓存中已保存镜像在前的混合列表，切换设置后实时重排
        CollectionAssert.AreEqual(new[] { mrOfficial, cfOfficial, customOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([mrMirror, cfMirror, customOfficial], 2).ToArray());
        CollectionAssert.AreEqual(new[] { mrOfficial, cfOfficial, customOfficial, mrMirror, cfMirror },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([mrMirror, cfMirror, customOfficial], 1).ToArray());
        CollectionAssert.AreEqual(new[] { mrMirror, cfMirror, mrOfficial, cfOfficial, customOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([mrOfficial, cfMirror, customOfficial], 0).ToArray());

        // 仅有未知路径镜像时在模式 2 下保留原非空列表而不返回空
        const string unknownMirror = "https://mod.mcimirror.top/other/path.jar";
        CollectionAssert.AreEqual(new[] { unknownMirror },
            DownloadSourcePolicy.OrderCommunityDownloadUrls([unknownMirror], 2).ToArray());
    }

    [TestMethod]
    public void ShouldRetryCurrentSourceBeforeFallback_DistinguishesTransientAndFatalErrors()
    {
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(new TimeoutException("timeout")));
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(new TaskCanceledException("canceled")));
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)));
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("not found", null, HttpStatusCode.NotFound)));
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("origin timeout", null, (HttpStatusCode)522)));
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("edge timeout", null, (HttpStatusCode)524)));
        Assert.IsFalse(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("gateway timeout", null, HttpStatusCode.GatewayTimeout)));

        Assert.IsTrue(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("too many requests", null, HttpStatusCode.TooManyRequests)));
        Assert.IsTrue(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("request timeout", null, HttpStatusCode.RequestTimeout)));
        Assert.IsTrue(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway)));
        Assert.IsTrue(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new IOException("connection reset")));
        Assert.IsTrue(DownloadSourcePolicy.ShouldRetryCurrentSourceBeforeFallback(
            new HttpRequestException("tls error")));
    }

    [TestMethod]
    public void RetryBackoffAndHostLimit_ProtectsMirrorAndCdn()
    {
        var err522 = new HttpRequestException("522", null, (HttpStatusCode)522);
        var err429 = new HttpRequestException("429", null, HttpStatusCode.TooManyRequests);
        var err502 = new HttpRequestException("502", null, HttpStatusCode.BadGateway);
        var err404 = new HttpRequestException("404", null, HttpStatusCode.NotFound);

        Assert.IsTrue(DownloadSourcePolicy.IsTransientGatewayOrRateLimitError(err522));
        Assert.IsTrue(DownloadSourcePolicy.IsTransientGatewayOrRateLimitError(err429));
        Assert.IsTrue(DownloadSourcePolicy.IsTransientGatewayOrRateLimitError(err502));
        Assert.IsFalse(DownloadSourcePolicy.IsTransientGatewayOrRateLimitError(err404));

        Assert.AreEqual(5, DownloadSourcePolicy.GetMaxDownloadRetries(err522));
        Assert.AreEqual(3, DownloadSourcePolicy.GetMaxDownloadRetries(new IOException("reset")));

        Assert.AreEqual(1100, DownloadSourcePolicy.GetRetryDelayMilliseconds(err522, 0, 100));
        Assert.AreEqual(2100, DownloadSourcePolicy.GetRetryDelayMilliseconds(err522, 1, 100));
        Assert.AreEqual(8100, DownloadSourcePolicy.GetRetryDelayMilliseconds(err522, 4, 100));
        Assert.AreEqual(400, DownloadSourcePolicy.GetRetryDelayMilliseconds(new IOException("reset"), 0, 100));

        Assert.AreEqual(8, DownloadSourcePolicy.GetHostConnectionLimit("mod.mcimirror.top", 64));
        Assert.AreEqual(4, DownloadSourcePolicy.GetHostConnectionLimit("mod.mcimirror.top", 4));
        Assert.AreEqual(16, DownloadSourcePolicy.GetHostConnectionLimit("mediafilez.forgecdn.net", 64));
        Assert.AreEqual(16, DownloadSourcePolicy.GetHostConnectionLimit("edge.forgecdn.net", 64));
        Assert.AreEqual(64, DownloadSourcePolicy.GetHostConnectionLimit("cdn.modrinth.com", 64));
    }
}
