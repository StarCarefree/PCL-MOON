using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Launcher;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class NetdiskLinkParserTest
{
    [TestMethod]
    public void ParsesQuarkPan123AndBaiduLinks()
    {
        Assert.IsTrue(NetdiskLinkParser.TryParse("http://pan.quark.cn/s/ff96d10800cd?pwd=Ab12#/list/share", out var quark));
        Assert.AreEqual(NetdiskProviderKind.Quark, quark.Kind);
        Assert.AreEqual("ff96d10800cd", quark.ShareId);
        Assert.AreEqual("Ab12", quark.Passcode);
        Assert.AreEqual("https://pan.quark.cn/s/ff96d10800cd?pwd=Ab12", quark.CanonicalUrl);
        Assert.IsFalse(quark.ToString().Contains("Ab12"));

        Assert.IsTrue(NetdiskLinkParser.TryParse("https://www.123684.com/s/AbCd-EfGh.html?pwd=1234", out var p123));
        Assert.AreEqual(NetdiskProviderKind.Pan123, p123.Kind);
        Assert.AreEqual("AbCd-EfGh", p123.ShareId);
        Assert.AreEqual("1234", p123.Passcode);
        Assert.AreEqual("https://www.123pan.com/s/AbCd-EfGh?pwd=1234", p123.CanonicalUrl);
        Assert.IsFalse(p123.ToString().Contains("1234"));

        Assert.IsTrue(NetdiskLinkParser.TryParse("https://pan.baidu.com/s/1abcDEF_234?pwd=8888", out var baidu));
        Assert.AreEqual(NetdiskProviderKind.Baidu, baidu.Kind);
        Assert.AreEqual("abcDEF_234", baidu.ShareId);
        Assert.AreEqual("8888", baidu.Passcode);
        Assert.AreEqual("https://pan.baidu.com/s/1abcDEF_234?pwd=8888", baidu.CanonicalUrl);
        Assert.IsFalse(baidu.ToString().Contains("8888"));
    }

    [TestMethod]
    public void ParsesBaiduInitSurlAndExtractedPasscodeFromText()
    {
        Assert.IsTrue(NetdiskLinkParser.TryParse(
            "通过网盘分享的文件：整合包.zip\n链接: https://yun.baidu.com/share/init?surl=XyZ987 提取码: ab12",
            out var baidu));
        Assert.AreEqual(NetdiskProviderKind.Baidu, baidu.Kind);
        Assert.AreEqual("XyZ987", baidu.ShareId);
        Assert.AreEqual("ab12", baidu.Passcode);

        Assert.IsTrue(NetdiskLinkParser.TryParse(
            "我用123云盘分享了一个文件\n123pan.cn/s/Demo-Key.html\n提取码：9a8B",
            out var p123));
        Assert.AreEqual(NetdiskProviderKind.Pan123, p123.Kind);
        Assert.AreEqual("Demo-Key", p123.ShareId);
        Assert.AreEqual("9a8B", p123.Passcode);
    }

    [TestMethod]
    public void RejectsUnsafeOrUnrelatedUrls()
    {
        Assert.IsFalse(NetdiskLinkParser.TryParse("https://user:pass@www.123pan.com/s/AbCd-EfGh", out _));
        Assert.IsFalse(NetdiskLinkParser.TryParse("https://123pan.com.evil.com/s/AbCd-EfGh", out _));
        Assert.IsFalse(NetdiskLinkParser.TryParse("https://pan.baidu.com.evil.com/s/1abcDEF", out _));
        Assert.IsFalse(NetdiskLinkParser.TryParse("https://example.com/file.zip", out _));
        Assert.IsFalse(NetdiskLinkParser.TryParse("javascript:alert(1)", out _));
    }

    [TestMethod]
    public void WithPasscodeUpdatesCanonicalUrlAndValidatesNames()
    {
        Assert.IsTrue(NetdiskLinkParser.TryParsePan123("https://www.123pan.com/s/AbCd-EfGh", out var link));
        var updated = link.WithPasscode("qwe1");
        Assert.AreEqual("qwe1", updated.Passcode);
        Assert.AreEqual("https://www.123pan.com/s/AbCd-EfGh?pwd=qwe1", updated.CanonicalUrl);

        Assert.IsTrue(NetdiskLinkParser.IsSafeEntryName("整合包 v1.0.zip"));
        Assert.IsFalse(NetdiskLinkParser.IsSafeEntryName(".."));
        Assert.IsFalse(NetdiskLinkParser.IsSafeEntryName("a/b"));
        CollectionAssert.AreEqual(new[] { "dir", "sub" }, NetdiskLinkParser.ValidateDirectory("/dir/sub/"));
    }

    [TestMethod]
    public void ExtractPasscodeHandlesTooltipAndTrailingChinese()
    {
        Assert.AreEqual("i57d", NetdiskLinkParser.ExtractPasscode("123云盘: 由作者提供的备用下载地址，提取码：i57d"));
        Assert.AreEqual("i57d", NetdiskLinkParser.ExtractPasscode("提取码：i57d备用下载"));
        Assert.AreEqual("9a8B", NetdiskLinkParser.ExtractPasscode("密码:9a8B（备用）"));
    }
}
