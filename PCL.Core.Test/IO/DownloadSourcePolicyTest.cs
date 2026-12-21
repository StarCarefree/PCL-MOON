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
        Assert.AreEqual(16, DownloadSourcePolicy.GetHostConnectionLimit("bmclapi2.bangbang93.com", 64));
        Assert.AreEqual(16, DownloadSourcePolicy.GetHostConnectionLimit("mediafilez.forgecdn.net", 64));
        Assert.AreEqual(16, DownloadSourcePolicy.GetHostConnectionLimit("edge.forgecdn.net", 64));
        Assert.AreEqual(64, DownloadSourcePolicy.GetHostConnectionLimit("cdn.modrinth.com", 64));

        Assert.IsTrue(DownloadSourcePolicy.IsKnownMirrorHost("bmclapi2.bangbang93.com"));
        Assert.IsTrue(DownloadSourcePolicy.IsKnownMirrorHost("mod.mcimirror.top"));
        Assert.IsTrue(DownloadSourcePolicy.IsKnownMirrorHost("alist.8mi.tech"));
        Assert.IsFalse(DownloadSourcePolicy.IsKnownMirrorHost("resources.download.minecraft.net"));
        Assert.IsFalse(DownloadSourcePolicy.IsKnownMirrorHost("primary.example"));
    }

    [TestMethod]
    [DataRow("12345", "mod.jar", "https://mediafilez.forgecdn.net/files/12/345/mod.jar")]
    [DataRow("987654", "mod.jar", "https://mediafilez.forgecdn.net/files/987/654/mod.jar")]
    [DataRow("6767951", "jei.jar", "https://mediafilez.forgecdn.net/files/6767/951/jei.jar")]
    [DataRow("6767051", "jei.jar", "https://mediafilez.forgecdn.net/files/6767/51/jei.jar")]
    [DataRow("6767000", "jei.jar", "https://mediafilez.forgecdn.net/files/6767/0/jei.jar")]
    [DataRow("10009973", "TaCZ-Dual-Wield-MC1.20.1-Optimization-Forge-NeoForge.jar",
        "https://mediafilez.forgecdn.net/files/10009/973/TaCZ-Dual-Wield-MC1.20.1-Optimization-Forge-NeoForge.jar")]
    [DataRow("10000005", "fabric-api-0.66.3+1.19.3 [v1].jar",
        "https://mediafilez.forgecdn.net/files/10000/5/fabric-api-0.66.3%2B1.19.3%20%5Bv1%5D.jar")]
    [DataRow("123456789", "a+b c.jar", "https://mediafilez.forgecdn.net/files/123456/789/a%2Bb%20c.jar")]
    public void TryBuildCurseForgeCdnUrl_HandlesVariableIdLengthsAndEscaping(string id, string fileName, string expected)
    {
        Assert.IsTrue(DownloadSourcePolicy.TryBuildCurseForgeCdnUrl(id, fileName, out var url));
        Assert.AreEqual(expected, url);
    }

    [TestMethod]
    [DataRow(null, "mod.jar")]
    [DataRow("", "mod.jar")]
    [DataRow("abc", "mod.jar")]
    [DataRow("0", "mod.jar")]
    [DataRow("-1", "mod.jar")]
    [DataRow("10009973", "")]
    [DataRow("10009973", "dir/mod.jar")]
    [DataRow("10009973", "dir\\mod.jar")]
    public void TryBuildCurseForgeCdnUrl_RejectsInvalidInputs(string? id, string? fileName)
    {
        Assert.IsFalse(DownloadSourcePolicy.TryBuildCurseForgeCdnUrl(id, fileName, out var url));
        Assert.AreEqual(string.Empty, url);
    }

    [TestMethod]
    public void NormalizeAndBuildCurseForgeDownloadUrls_PreservesPlusAndAppendsCanonicalFallback()
    {
        // 非 ForgeCDN 域名保持原样
        Assert.AreEqual("https://cdn.modrinth.com/data/x/mod+1.0.jar",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl("https://cdn.modrinth.com/data/x/mod+1.0.jar"));
        Assert.AreEqual("https://media.example.com/a+b.zip",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl("https://media.example.com/a+b.zip"));

        // 空 downloadUrl + 8 位 fileId
        CollectionAssert.AreEqual(
            new[] { "https://mediafilez.forgecdn.net/files/10009/973/TaCZ-Dual-Wield-MC1.20.1-Optimization-Forge-NeoForge.jar" },
            DownloadSourcePolicy.BuildCurseForgeDownloadUrls("", "10009973",
                "TaCZ-Dual-Wield-MC1.20.1-Optimization-Forge-NeoForge.jar").ToArray());

        // edge + 小写 %2b 规范化为 mediafilez + 大写 %2B 并与 canonical 去重
        CollectionAssert.AreEqual(
            new[] { "https://mediafilez.forgecdn.net/files/4090/886/fabric-api-0.66.3%2B1.19.3.jar" },
            DownloadSourcePolicy.BuildCurseForgeDownloadUrls(
                "https://edge.forgecdn.net/files/4090/886/fabric-api-0.66.3%2b1.19.3.jar",
                "4090886",
                "fabric-api-0.66.3+1.19.3.jar").ToArray());

        // 原始 '+' 和空格编码为 %2B 和 %20，绝不能把 '+' 错转为 %20
        Assert.AreEqual(
            "https://mediafilez.forgecdn.net/files/4090/886/fabric-api-0.66.3%2B1.19.3%20beta.jar",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl(
                "https://media.forgecdn.net/files/4090/886/fabric-api-0.66.3+1.19.3 beta.jar"));

        // 非规范 URL 后追加 ForgeCDN 直连兜底
        CollectionAssert.AreEqual(
            new[]
            {
                "https://example.com/custom.jar",
                "https://mediafilez.forgecdn.net/files/10009/973/custom.jar"
            },
            DownloadSourcePolicy.BuildCurseForgeDownloadUrls(
                "https://example.com/custom.jar",
                "10009973",
                "custom.jar").ToArray());
    }

    [TestMethod]
    public void RepairCurseForgeDownloadUrls_DropsLegacyBrokenPathsAndIntegratesWithSourceOrdering()
    {
        const string fname = "TaCZ-Dual-Wield-MC1.20.1-Optimization-Forge-NeoForge.jar";
        const string rightOfficial = $"https://mediafilez.forgecdn.net/files/10009/973/{fname}";
        const string rightMirror = $"https://mod.mcimirror.top/files/10009/973/{fname}";

        var repaired8 = DownloadSourcePolicy.RepairCurseForgeDownloadUrls(
            [
                $"https://mediafilez.forgecdn.net/files/1000/9973/{fname}",
                $"https://mod.mcimirror.top/files/1000/9973/{fname}"
            ],
            "10009973",
            fname);
        CollectionAssert.AreEqual(new[] { rightOfficial }, repaired8.ToArray());

        CollectionAssert.AreEqual(new[] { rightMirror, rightOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls(repaired8, 0).ToArray());
        CollectionAssert.AreEqual(new[] { rightOfficial, rightMirror },
            DownloadSourcePolicy.OrderCommunityDownloadUrls(repaired8, 1).ToArray());
        CollectionAssert.AreEqual(new[] { rightOfficial },
            DownloadSourcePolicy.OrderCommunityDownloadUrls(repaired8, 2).ToArray());

        // 6 位旧缓存错误路径（9876/54）修复为 987/654
        var repaired6 = DownloadSourcePolicy.RepairCurseForgeDownloadUrls(
            ["https://mediafilez.forgecdn.net/files/9876/54/old.jar"],
            "987654",
            "old.jar");
        CollectionAssert.AreEqual(new[] { "https://mediafilez.forgecdn.net/files/987/654/old.jar" }, repaired6.ToArray());

        // 合法 7 位缓存路径保持且不重复
        var valid7 = DownloadSourcePolicy.RepairCurseForgeDownloadUrls(
            ["https://edge.forgecdn.net/files/6767/951/jei.jar"],
            "6767951",
            "jei.jar");
        CollectionAssert.AreEqual(new[] { "https://mediafilez.forgecdn.net/files/6767/951/jei.jar" }, valid7.ToArray());

        // 空缓存列表（null）可按 fileId + fileName 自动补齐直连地址
        var recoveredNull = DownloadSourcePolicy.RepairCurseForgeDownloadUrls(null, "10009973", fname);
        CollectionAssert.AreEqual(new[] { rightOfficial }, recoveredNull.ToArray());

        // 带前导零 ID 与 <=4 位 ID 不误判为旧错误路径
        var leadingZero = DownloadSourcePolicy.RepairCurseForgeDownloadUrls(
            ["https://mediafilez.forgecdn.net/files/0/5/tiny.jar"],
            "00005",
            "tiny.jar");
        CollectionAssert.AreEqual(new[] { "https://mediafilez.forgecdn.net/files/0/5/tiny.jar" }, leadingZero.ToArray());
    }

    [TestMethod]
    public void NormalizeCurseForgeDownloadUrl_HandlesSpecialCharsAuthoritiesAndThirdPartyUrls()
    {
        // 非 ForgeCDN URL（含伪装子域、query 参数内含 edge/overwolf 字样）必须原样返回
        const string spoofHost = "https://edge.forgecdn.net.example.com/a+b.jar";
        const string queryRef = "https://example.com/dl?u=https://edge.forgecdn.net/x&o=a-service.overwolf.wtf";
        Assert.AreEqual(spoofHost, DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl(spoofHost));
        Assert.AreEqual(queryRef, DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl(queryRef));

        // 带 userinfo、端口与无路径 URL
        Assert.AreEqual("https://user@mediafilez.forgecdn.net:443/files/12/345/a.jar",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl("https://user@edge.forgecdn.net:443/files/12/345/a.jar"));
        Assert.AreEqual("https://user+1@mediafilez.forgecdn.net",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl("https://user+1@mediafilez.forgecdn.net"));

        // 文件名含 '#' 和 '?' 时不被提前截断
        Assert.AreEqual("https://mediafilez.forgecdn.net/files/10009/973/Mod%20%231%3Fv2.jar",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl(
                "https://edge.forgecdn.net/files/10009/973/Mod #1?v2.jar", "Mod #1?v2.jar"));

        // 半编码 URL（空格已 %20，+ 与 [] 未编码）规范化并与 canonical 去重
        CollectionAssert.AreEqual(
            new[] { "https://mediafilez.forgecdn.net/files/10009/973/mod%2B1.0%20%5Bv1%5D.jar" },
            DownloadSourcePolicy.BuildCurseForgeDownloadUrls(
                "https://edge.forgecdn.net/files/10009/973/mod+1.0%20[v1].jar",
                "10009973",
                "mod+1.0 [v1].jar").ToArray());

        // 无 fileName fallback 保留合法 %20 并编码孤立 % 与 []
        Assert.AreEqual("https://mediafilez.forgecdn.net/files/10009/973/100%25Pure%20%5B1%5D.jar",
            DownloadSourcePolicy.NormalizeCurseForgeDownloadUrl(
                "https://edge.forgecdn.net/files/10009/973/100%Pure%20[1].jar"));

        // %25a 与 %25A 的字母是普通字符而非十六进制转义，必须不等价
        var distinctCase = DownloadSourcePolicy.BuildCurseForgeDownloadUrls(
            "https://mediafilez.forgecdn.net/files/10009/973/a%25a.jar",
            "10009973",
            "a%A.jar");
        Assert.AreEqual(2, distinctCase.Count);
    }
}
