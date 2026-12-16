using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.UI;

namespace PCL.Core.Test.UI;

[TestClass]
public sealed class CustomAdCatalogTest
{
    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "pcl-custom-ad-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WritePngStub(string path, int byteLength = 64)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[byteLength];
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        File.WriteAllBytes(path, bytes);
    }

    [TestMethod]
    public void InstanceAdOverridesLauncherAdAndFallsBackWhenDisabled()
    {
        var root = NewTempDir();
        try
        {
            var instanceDir = Path.Combine(root, "instance");
            var launcherDir = Path.Combine(root, "launcher");

            CustomAdCatalog.SaveConfig(launcherDir, new CustomAdConfig
            {
                Enabled = true,
                Rotate = true,
                IncludeDefault = true,
                IntervalSeconds = 8,
                Items = [new CustomAdItem { Brand = "LauncherBrand", Title = "LauncherTitle", Url = "https://launcher.example/" }]
            });
            CustomAdCatalog.SaveConfig(instanceDir, new CustomAdConfig
            {
                Enabled = true,
                Rotate = false,
                IncludeDefault = false,
                IntervalSeconds = 2,
                Items = [new CustomAdItem { Brand = "PackBrand", Title = "PackTitle", Url = "https://pack.example/" }]
            });

            var resolved = CustomAdCatalog.Resolve(instanceDir, launcherDir);
            Assert.IsNotNull(resolved);
            Assert.AreEqual("instance", resolved.Source);
            Assert.IsFalse(resolved.Rotate);
            Assert.AreEqual(3, resolved.IntervalSeconds);
            Assert.AreEqual("PackBrand", resolved.Items[0].Brand);

            CustomAdCatalog.SaveConfig(instanceDir, new CustomAdConfig
            {
                Enabled = false,
                Items = [new CustomAdItem { Brand = "PackBrand", Title = "PackTitle" }]
            });

            var fallback = CustomAdCatalog.Resolve(instanceDir, launcherDir);
            Assert.IsNotNull(fallback);
            Assert.AreEqual("launcher", fallback.Source);
            Assert.AreEqual("LauncherBrand", fallback.Items[0].Brand);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void MixedCardsAndImagesAreResolvedAndBadAssetsRejected()
    {
        var root = NewTempDir();
        try
        {
            var instanceDir = Path.Combine(root, "instance");
            var adDir = CustomAdCatalog.GetAdDirectory(instanceDir);
            var darkSrc = Path.Combine(root, "dark.png");
            var lightSrc = Path.Combine(root, "light.webp");
            var outsidePng = Path.Combine(root, "outside.png");
            WritePngStub(darkSrc);
            WritePngStub(lightSrc);
            WritePngStub(outsidePng);

            var darkRel = CustomAdCatalog.ImportAsset(instanceDir, darkSrc);
            var lightRel = CustomAdCatalog.ImportAsset(instanceDir, lightSrc);

            CustomAdCatalog.SaveConfig(instanceDir, new CustomAdConfig
            {
                Enabled = true,
                Rotate = true,
                IncludeDefault = true,
                IntervalSeconds = 999,
                Items =
                [
                    new CustomAdItem
                    {
                        Mode = "card",
                        Brand = "ServerA",
                        Title = "Join SMP",
                        Url = "javascript:alert(1)",
                        Icon = "../outside.png"
                    },
                    new CustomAdItem
                    {
                        Mode = "image",
                        Image = darkRel,
                        ImageLight = lightRel,
                        Alt = "Banner",
                        Fit = "contain",
                        Url = "https://example.org/pack"
                    },
                    new CustomAdItem
                    {
                        Mode = "image",
                        Image = "../outside.png"
                    }
                ]
            });

            Assert.IsFalse(CustomAdCatalog.TryResolveSafeAssetPath(adDir, "../outside.png", out _));
            Assert.IsFalse(CustomAdCatalog.TryResolveSafeAssetPath(adDir, "C:/outside.png", out _));
            Assert.IsFalse(CustomAdCatalog.TryResolveSafeAssetPath(adDir, "bad.svg", out _));

            var resolved = CustomAdCatalog.Resolve(instanceDir, null);
            Assert.IsNotNull(resolved);
            Assert.AreEqual(60, resolved.IntervalSeconds);
            Assert.AreEqual(2, resolved.Items.Count);
            Assert.AreEqual("", resolved.Items[0].Url);
            Assert.AreEqual("", resolved.Items[0].Icon);
            Assert.AreEqual("image", resolved.Items[1].Mode);
            Assert.StartsWith("data:image/png;base64,", resolved.Items[1].Image);
            Assert.StartsWith("data:image/webp;base64,", resolved.Items[1].ImageLight);
            Assert.AreEqual("contain", resolved.Items[1].Fit);
            Assert.AreEqual("https://example.org/pack", resolved.Items[1].Url);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void OversizedImageIsRejectedAndUnusedAssetsArePruned()
    {
        var root = NewTempDir();
        try
        {
            var instanceDir = Path.Combine(root, "instance");
            var bigSrc = Path.Combine(root, "too-big.png");
            var validSrc = Path.Combine(root, "valid.png");
            WritePngStub(bigSrc, CustomAdCatalog.MaxImageBytes + 1);
            WritePngStub(validSrc, 128);

            Assert.ThrowsExactly<InvalidDataException>(() => CustomAdCatalog.ImportAsset(instanceDir, bigSrc));

            var rel = CustomAdCatalog.ImportAsset(instanceDir, validSrc);
            var importedFull = Path.Combine(CustomAdCatalog.GetAdDirectory(instanceDir), rel);
            Assert.IsTrue(File.Exists(importedFull));

            CustomAdCatalog.SaveConfig(instanceDir, new CustomAdConfig
            {
                Enabled = true,
                Items = [new CustomAdItem { Mode = "image", Image = rel }]
            });
            Assert.IsTrue(File.Exists(importedFull));

            CustomAdCatalog.SaveConfig(instanceDir, new CustomAdConfig
            {
                Enabled = true,
                Items = [new CustomAdItem { Mode = "card", Brand = "NoImage" }]
            });
            Assert.IsFalse(File.Exists(importedFull));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void CorruptedConfigFallsBackCleanly()
    {
        var root = NewTempDir();
        try
        {
            var instanceDir = Path.Combine(root, "instance");
            Directory.CreateDirectory(CustomAdCatalog.GetAdDirectory(instanceDir));
            File.WriteAllText(CustomAdCatalog.GetConfigPath(instanceDir), "{not-valid-json");

            Assert.IsNull(CustomAdCatalog.Resolve(instanceDir, null));
            var loaded = CustomAdCatalog.LoadConfig(instanceDir);
            Assert.AreEqual(0, loaded.Items.Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
