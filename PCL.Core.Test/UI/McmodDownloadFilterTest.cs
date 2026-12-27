using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class McmodDownloadFilterTest
{
    [TestMethod]
    [DataRow("https://www.curseforge.com/minecraft/modpacks/rlcraft", McmodDownloadLinkKind.CurseForge)]
    [DataRow("http://curseforge.com/minecraft/modpacks/rlcraft/files", McmodDownloadLinkKind.CurseForge)]
    [DataRow("https://modrinth.com/modpack/fabulously-optimized", McmodDownloadLinkKind.Modrinth)]
    [DataRow("http://www.modrinth.com/project/1KVo5zza", McmodDownloadLinkKind.Modrinth)]
    [DataRow("https://pan.quark.cn/s/ff96d10800cd", McmodDownloadLinkKind.Quark)]
    [DataRow("http://pan.quark.cn/s/ff96d10800cd?pwd=Ab12#/list/share", McmodDownloadLinkKind.Quark)]
    [DataRow("https://www.123pan.com/s/AbCd-EfGh.html", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://123pan.cn/s/AbCd-EfGh", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://www.123684.com/s/AbCd-EfGh", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://www.123865.com/s/AbCd-EfGh", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://www.123912.com/s/AbCd-EfGh", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://123685.com/s/AbCd-EfGh", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://123952.com/s/AbCd-EfGh", McmodDownloadLinkKind.Pan123)]
    [DataRow("https://pan.baidu.com/s/1abcDEF_234?pwd=8888", McmodDownloadLinkKind.Baidu)]
    [DataRow("https://yun.baidu.com/s/1abcDEF_234", McmodDownloadLinkKind.Baidu)]
    [DataRow("https://pan.baidu.com/share/init?surl=abcDEF234", McmodDownloadLinkKind.Baidu)]
    public void ClassifyAcceptsSupportedDownloadLinks(string url, McmodDownloadLinkKind expected)
        => Assert.AreEqual(expected, McmodDownloadFilter.Classify(url));

    [TestMethod]
    [DataRow("https://www.xyebbs.com/res-id/example/downloads")]
    [DataRow("https://www.bilibili.com/video/BV12sB2BKEWf")]
    [DataRow("https://afdian.com/a/author")]
    [DataRow("https://www.minebbs.com/resources/123/")]
    [DataRow("https://klpbbs.com/thread-123-1-1.html")]
    [DataRow("https://github.com/owner/repo/releases")]
    [DataRow("https://discord.gg/invite")]
    [DataRow("https://qm.qq.com/q/123456")]
    [DataRow("https://wwi.lanzoup.com/abc123")]
    [DataRow("https://www.aliyundrive.com/s/abc123")]
    [DataRow("https://pan.quark.cn.evil.com/s/ff96d10800cd")]
    [DataRow("https://123pan.com.evil.com/s/AbCd-EfGh")]
    [DataRow("https://pan.baidu.com.evil.com/s/1abcDEF")]
    [DataRow("https://pan.quark.cn/list#/list/all")]
    [DataRow("https://www.curseforge.com/minecraft/mc-mods/jei")]
    [DataRow("https://modrinth.com/mod/sodium")]
    [DataRow("javascript:alert(1)")]
    [DataRow("https://user:pass@pan.quark.cn/s/ff96d10800cd")]
    public void ClassifyRejectsThirdPartyAndUnsafeLinks(string url)
        => Assert.AreEqual(McmodDownloadLinkKind.None, McmodDownloadFilter.Classify(url));

    [TestMethod]
    public void NormalizeQuarkShareUrlStripsHashAndExtraParams()
    {
        Assert.IsTrue(McmodDownloadFilter.TryNormalizeQuarkShareUrl(
            "http://pan.quark.cn/s/ff96d10800cd?pwd=Ab12&entry=share#/list/share",
            out var canonical));
        Assert.AreEqual("https://pan.quark.cn/s/ff96d10800cd?pwd=Ab12", canonical);
        Assert.IsTrue(QuarkClientLaunch.IsShareUrl(canonical));

        Assert.IsTrue(McmodDownloadFilter.TryNormalizeQuarkShareUrl(
            "https://pan.quark.cn/s/ff96d10800cd?foo=bar",
            out var noPwd));
        Assert.AreEqual("https://pan.quark.cn/s/ff96d10800cd", noPwd);

        Assert.IsTrue(McmodDownloadFilter.TryNormalizePan123ShareUrl(
            "http://www.123684.com/s/AbCd-EfGh.html?pwd=qwe1&x=1",
            out var p123));
        Assert.AreEqual("https://www.123pan.com/s/AbCd-EfGh?pwd=qwe1", p123);

        Assert.IsTrue(McmodDownloadFilter.TryNormalizeBaiduShareUrl(
            "http://yun.baidu.com/share/init?surl=abcDEF&pwd=8888",
            out var baidu));
        Assert.AreEqual("https://pan.baidu.com/s/1abcDEF?pwd=8888", baidu);

        Assert.IsTrue(McmodDownloadFilter.TryNormalizeNetdiskShareUrl(
            "https://www.123pan.cn/s/Demo-1?pwd=ab12",
            out var kind,
            out var unified));
        Assert.AreEqual(McmodDownloadLinkKind.Pan123, kind);
        Assert.AreEqual("https://www.123pan.com/s/Demo-1?pwd=ab12", unified);
    }

    [TestMethod]
    public void QualifiedLinksFilterThirdPartyOrderByPriorityAndFormatBadge()
    {
        var pack = new McmodPack
        {
            WikiId = 1,
            Name = "混合包",
            CurseForgeUrl = "https://www.curseforge.com/minecraft/modpacks/demo",
            Links =
            [
                new McmodLink("B站", "https://www.bilibili.com/video/BV1xx411c7mD"),
                new McmodLink("百度", "http://pan.baidu.com/s/1abcDEF?pwd=1234"),
                new McmodLink("XyeBBS", "https://www.xyebbs.com/res-id/demo"),
                new McmodLink("夸克", "http://pan.quark.cn/s/ff96d10800cd?pwd=Ab12#/list/share"),
                new McmodLink("123盘", "https://www.123684.com/s/AbCd-EfGh"),
                new McmodLink("Modrinth", "https://modrinth.com/modpack/demo"),
                new McmodLink("重复夸克", "https://pan.quark.cn/s/ff96d10800cd?pwd=Ab12")
            ]
        };

        var links = McmodDownloadFilter.GetQualifiedLinks(pack);
        CollectionAssert.AreEqual(
            new[]
            {
                McmodDownloadLinkKind.CurseForge,
                McmodDownloadLinkKind.Modrinth,
                McmodDownloadLinkKind.Quark,
                McmodDownloadLinkKind.Pan123,
                McmodDownloadLinkKind.Baidu
            },
            links.Select(l => l.Kind).ToArray());
        Assert.AreEqual("https://pan.quark.cn/s/ff96d10800cd?pwd=Ab12", links[2].Url);
        Assert.AreEqual("MC 百科 · CurseForge / Modrinth / 夸克 / 123 / 百度", McmodDownloadFilter.FormatSourceBadge(links));

        var thirdPartyOnly = new McmodPack
        {
            WikiId = 2,
            Name = "纯引流包",
            Links = [new McmodLink("爱发电", "https://afdian.com/a/demo"), new McmodLink("QQ", "https://qm.qq.com/q/123")]
        };
        Assert.IsFalse(McmodDownloadFilter.HasQualifiedDownloadLink(thirdPartyOnly));
    }

    [TestMethod]
    public void MatchesFiltersAndExtractsWikiId()
    {
        var pack = new McmodPack
        {
            WikiId = 1426,
            MinecraftVersions = ["1.20.1", "1.21.1"],
            Loaders = ["Forge", "NeoForge"],
            Categories = ["科技", "冒险"]
        };

        Assert.IsTrue(McmodDownloadFilter.MatchesFilters(pack, "1.20.1", "Forge", 1));
        Assert.IsFalse(McmodDownloadFilter.MatchesFilters(pack, "1.19.2", "", 0));
        Assert.IsFalse(McmodDownloadFilter.MatchesFilters(pack, "", "Fabric", 0));
        Assert.IsFalse(McmodDownloadFilter.MatchesFilters(pack, "", "", 2));

        Assert.IsTrue(McmodDownloadFilter.TryExtractModpackWikiId("https://www.mcmod.cn/modpack/1426.html", out var id1));
        Assert.AreEqual(1426, id1);
        Assert.IsTrue(McmodDownloadFilter.TryExtractModpackWikiId("http://mcmod.cn/modpack/715.html?ref=1", out var id2));
        Assert.AreEqual(715, id2);
        Assert.IsFalse(McmodDownloadFilter.TryExtractModpackWikiId("https://www.mcmod.cn/class/1426.html", out _));
        Assert.IsFalse(McmodDownloadFilter.TryExtractModpackWikiId("https://www.mcmod.cn.evil/modpack/1426.html", out _));
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [TestMethod]
    public async Task TryGetCachedDetailReturnsCachedEntryAfterFetch()
    {
        const string html = """
            <div class="class-title"><h3>示例包</h3></div>
            <div class="class-info-left"></div>
            """;
        using var http = new HttpClient(new StubHandler(html));
        var catalog = new McmodCatalog(http);
        Assert.IsFalse(catalog.TryGetCachedDetail(888, out _));
        await catalog.GetDetailAsync(888);
        Assert.IsTrue(catalog.TryGetCachedDetail(888, out var cached));
        Assert.AreEqual("示例包", cached.Name);
        Assert.IsFalse(catalog.TryGetCachedDetail(888, out _, "datapack"));
    }

    [TestMethod]
    public void QualifiedLinksMergePasscodeFromDescriptionForPan123AndBaidu()
    {
        var pack = new McmodPack
        {
            WikiId = 9,
            Name = "带提取码包",
            Links =
            [
                new McmodLink("123云盘", "https://www.123684.com/s/AbCd-EfGh", "123云盘: 由作者提供的备用下载地址，提取码：i57d"),
                new McmodLink("百度网盘", "https://pan.baidu.com/s/1abcDEF_234", "百度网盘: 提取码：9xYz备用")
            ]
        };

        var links = McmodDownloadFilter.GetQualifiedLinks(pack);
        Assert.AreEqual(2, links.Count);
        Assert.AreEqual("https://www.123pan.com/s/AbCd-EfGh?pwd=i57d", links[0].Url);
        Assert.AreEqual("123云盘: 由作者提供的备用下载地址，提取码：i57d", links[0].Description);
        Assert.AreEqual("https://pan.baidu.com/s/1abcDEF_234?pwd=9xYz", links[1].Url);
    }
}
