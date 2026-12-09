using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Localization;

namespace PCL.Core.CrossPlatform.Test.App;

[TestClass]
public class LocalizationTests
{
    [TestMethod]
    public void LangText_CrossPlatform_ShouldLoadEmbeddedLanguageResourcesAndSwitchLanguages()
    {
        var originalLanguage = LocalizationService.CurrentLanguage.Code;
        var originalCulture = LocalizationService.CurrentFormatCulture.Name;
        try
        {
            LocalizationService.Apply("zh-CN", LocalizationService.FormatCultureFollowLanguage, save: false);
            Assert.AreEqual("zh-CN", LocalizationService.CurrentLanguage.Code);
            Assert.AreEqual("提示", Lang.Text("Common.Dialog.Title"));
            Assert.AreEqual("下载 42 次", Lang.Text("Common.Format.DownloadCount", 42));
            Assert.IsTrue(Lang.IsChineseMainland);
            Assert.AreEqual("20 万", Lang.CompactNumber(200_000));

            LocalizationService.Apply("en-US", LocalizationService.FormatCultureFollowLanguage, save: false);
            Assert.AreEqual("en-US", LocalizationService.CurrentLanguage.Code);
            Assert.AreEqual("Hint", Lang.Text("Common.Dialog.Title"));
            Assert.AreEqual("42 downloads", Lang.Text("Common.Format.DownloadCount", 42));
            Assert.IsFalse(Lang.IsChineseMainland);
            Assert.AreEqual("200k", Lang.CompactNumber(200_000));
        }
        finally
        {
            LocalizationService.Apply(
                originalLanguage,
                string.IsNullOrWhiteSpace(originalCulture) ? LocalizationService.Auto : originalCulture,
                save: false);
        }
    }

    [TestMethod]
    public void LangText_MissingKey_ShouldFollowBuildFallbackConvention()
    {
        const string missingKey = "CrossPlatform.Test.MissingKey";
        var result = Lang.Text(missingKey);
#if DEBUG
        Assert.AreEqual($"!{missingKey}!", result);
#else
        Assert.AreEqual(missingKey, result);
#endif
    }

    [TestMethod]
    public void UnrestrictedTimeZones_ShouldIncludeAsiaShanghaiAndChinaStandardTime()
    {
        var field = typeof(Lang).GetField("_UnrestrictedTimeZones", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "未找到 Lang._UnrestrictedTimeZones 字段");

        var zones = field.GetValue(null) as HashSet<string>;
        Assert.IsNotNull(zones);
        Assert.IsTrue(zones.Contains("China Standard Time"));
        Assert.IsTrue(zones.Contains("Asia/Shanghai"));
        Assert.IsTrue(zones.Contains("asia/shanghai"));
    }
}
