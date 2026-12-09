using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.CrossPlatform;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class McVersionDownloadServiceTests
{
    [TestMethod]
    public void MirrorUrls_OfficialAndBmclApi_ShouldRewriteCorrectly()
    {
        Assert.AreEqual(McVersionDownloadService.OfficialManifestUrl,
            McVersionDownloadService.GetManifestUrl(McDownloadMirror.Official));
        Assert.AreEqual(McVersionDownloadService.BmclApiManifestUrl,
            McVersionDownloadService.GetManifestUrl(McDownloadMirror.BmclApi));

        Assert.AreEqual("https://bmclapi2.bangbang93.com/v1/packages/abc/1.21.4.json",
            McVersionDownloadService.RewriteUrlForMirror("https://piston-meta.mojang.com/v1/packages/abc/1.21.4.json", McDownloadMirror.BmclApi));
        Assert.AreEqual("https://bmclapi2.bangbang93.com/maven/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar",
            McVersionDownloadService.RewriteUrlForMirror("https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar", McDownloadMirror.BmclApi));
        Assert.AreEqual("https://bmclapi2.bangbang93.com/assets/ab/abcdef",
            McVersionDownloadService.RewriteUrlForMirror("https://resources.download.minecraft.net/ab/abcdef", McDownloadMirror.BmclApi));
    }

    [TestMethod]
    public async Task DownloadVersionAsync_WithBmclMirror_ShouldVerifySha1ExtractNativesAndSkipExisting()
    {
        var tempMc = Path.Combine(Path.GetTempPath(), "pcl-dl-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clientBytes = ArchiveTestFixtures.Utf8("client-jar-content");
            var libBytes = ArchiveTestFixtures.Utf8("lwjgl-jar-content");
            var nativeBytes = ArchiveTestFixtures.CreateZipBytes(
                ("META-INF/MANIFEST.MF", ArchiveTestFixtures.Utf8("Manifest-Version: 1.0")),
                ("macos/arm64/org/lwjgl/liblwjgl.dylib", ArchiveTestFixtures.Utf8("dylib-binary")));
            var assetBytes = ArchiveTestFixtures.Utf8("{\"lang\":true}");
            var assetHash = Sha1Hex(assetBytes);

            var assetIndexJson = $$"""
            {
              "objects": {
                "minecraft/lang/zh_cn.json": { "hash": "{{assetHash}}", "size": {{assetBytes.Length}} }
              }
            }
            """;
            var assetIndexBytes = ArchiveTestFixtures.Utf8(assetIndexJson);

            var versionJsonText = $$"""
            {
              "id": "1.21.4",
              "type": "release",
              "mainClass": "net.minecraft.client.main.Main",
              "downloads": {
                "client": {
                  "url": "https://piston-data.mojang.com/v1/objects/client.jar",
                  "sha1": "{{Sha1Hex(clientBytes)}}",
                  "size": {{clientBytes.Length}}
                }
              },
              "assetIndex": {
                "id": "19",
                "url": "https://piston-meta.mojang.com/v1/packages/assets19.json",
                "sha1": "{{Sha1Hex(assetIndexBytes)}}"
              },
              "libraries": [
                {
                  "name": "org.lwjgl:lwjgl:3.3.3",
                  "downloads": {
                    "artifact": {
                      "path": "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar",
                      "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar",
                      "sha1": "{{Sha1Hex(libBytes)}}",
                      "size": {{libBytes.Length}}
                    }
                  }
                },
                {
                  "name": "org.lwjgl:lwjgl:3.3.3:natives-macos-arm64",
                  "extract": { "exclude": [ "META-INF/" ] },
                  "downloads": {
                    "artifact": {
                      "path": "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos-arm64.jar",
                      "url": "https://libraries.minecraft.net/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos-arm64.jar",
                      "sha1": "{{Sha1Hex(nativeBytes)}}",
                      "size": {{nativeBytes.Length}}
                    }
                  },
                  "rules": [ { "action": "allow", "os": { "name": "osx", "arch": "arm64" } } ]
                }
              ]
            }
            """;
            var versionJsonBytes = ArchiveTestFixtures.Utf8(versionJsonText);

            var manifestJson = $$"""
            {
              "versions": [
                {
                  "id": "1.21.4",
                  "type": "release",
                  "url": "https://piston-meta.mojang.com/v1/packages/1.21.4.json",
                  "sha1": "{{Sha1Hex(versionJsonBytes)}}",
                  "time": "2024-12-03T10:00:00+00:00",
                  "releaseTime": "2024-12-03T10:00:00+00:00"
                }
              ]
            }
            """;

            var routes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json"] = ArchiveTestFixtures.Utf8(manifestJson),
                ["https://bmclapi2.bangbang93.com/v1/packages/1.21.4.json"] = versionJsonBytes,
                ["https://bmclapi2.bangbang93.com/v1/objects/client.jar"] = clientBytes,
                ["https://bmclapi2.bangbang93.com/v1/packages/assets19.json"] = assetIndexBytes,
                ["https://bmclapi2.bangbang93.com/maven/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar"] = libBytes,
                ["https://bmclapi2.bangbang93.com/maven/org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-macos-arm64.jar"] = nativeBytes,
                [$"https://bmclapi2.bangbang93.com/assets/{assetHash[..2]}/{assetHash}"] = assetBytes
            };

            var mockHandler = new MockHttpMessageHandler(req =>
            {
                var key = req.RequestUri!.AbsoluteUri;
                return routes.TryGetValue(key, out var payload)
                    ? MockHttpMessageHandler.BytesResponse(payload)
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var httpClient = new HttpClient(mockHandler);
            using var service = new McVersionDownloadService(httpClient);
            var progressEvents = new List<McDownloadProgress>();
            var progress = new SynchronousProgress<McDownloadProgress>(progressEvents.Add);

            var result = await service.DownloadVersionAsync(
                "1.21.4",
                tempMc,
                McPlatformTarget.MacOsArm64(),
                McDownloadMirror.BmclApi,
                progress: progress);

            Assert.AreEqual(6, result.DownloadedFilesCount);
            Assert.AreEqual(0, result.SkippedFilesCount);
            Assert.IsTrue(File.Exists(result.ClientJarPath));
            Assert.IsTrue(File.Exists(Path.Combine(result.NativesDirectory, "macos", "arm64", "org", "lwjgl", "liblwjgl.dylib")));
            Assert.IsFalse(Directory.Exists(Path.Combine(result.NativesDirectory, "META-INF")));
            Assert.IsTrue(mockHandler.RequestedUris.TrueForAll(static u => u.Host == "bmclapi2.bangbang93.com"));
            Assert.IsNotEmpty(progressEvents);

            // 二次下载应校验 SHA-1 并跳过全部已存在文件
            var second = await service.DownloadVersionAsync(
                "1.21.4",
                tempMc,
                McPlatformTarget.MacOsArm64(),
                McDownloadMirror.BmclApi);
            Assert.AreEqual(0, second.DownloadedFilesCount);
            Assert.AreEqual(6, second.SkippedFilesCount);
        }
        finally
        {
            try { Directory.Delete(tempMc, true); } catch { }
        }
    }

    [TestMethod]
    public async Task DownloadFileAndExtractNatives_ShouldRejectSha1MismatchAndZipSlip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-zipslip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var handler = new MockHttpMessageHandler(_ => MockHttpMessageHandler.BytesResponse(ArchiveTestFixtures.Utf8("bad")));
            using var httpClient = new HttpClient(handler);
            using var service = new McVersionDownloadService(httpClient);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.DownloadFileWithSha1Async(
                    "https://example.com/file.jar",
                    Path.Combine(tempDir, "file.jar"),
                    new string('0', 40)));

            var maliciousZipPath = Path.Combine(tempDir, "evil-natives.jar");
            var extractTarget = Path.Combine(tempDir, "extract", "natives");
            var outsideFile = Path.Combine(tempDir, "extract", "evil.dylib");
            File.WriteAllBytes(maliciousZipPath, ArchiveTestFixtures.CreateZipBytes(
                ("../evil.dylib", ArchiveTestFixtures.Utf8("pwned"))));

            Assert.Throws<InvalidDataException>(() =>
                McVersionDownloadService.ExtractNativeArchiveSafely(maliciousZipPath, extractTarget));
            Assert.IsFalse(File.Exists(outsideFile));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static string Sha1Hex(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
