using System;
using System.Collections.Generic;
using System.Formats.Tar;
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
public class McJdkInstallServiceTests
{
    [TestMethod]
    public async Task FetchAndInstallTarGzAndZip_ShouldVerifySha256AndLocateContentsHome()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-jdk-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeJava = MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64);
            var tarGzBytes = ArchiveTestFixtures.CreateTarGzBytes([
                ("zulu-21.jdk/Contents/Home/bin/java", fakeJava, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                ("zulu-21.jdk/Contents/Home/release", ArchiveTestFixtures.Utf8("JAVA_VERSION=\"21.0.5\"\n"), UnixFileMode.UserRead | UnixFileMode.UserWrite)
            ]);
            var tarSha = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));

            var zipBytes = ArchiveTestFixtures.CreateZipBytes(
                ("jdk-17.0.13+11/Contents/Home/bin/java", fakeJava),
                ("jdk-17.0.13+11/Contents/Home/release", ArchiveTestFixtures.Utf8("JAVA_VERSION=\"17.0.13\"\n")));
            var zipSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

            const string tarUrl = "https://cdn.azul.com/zulu/bin/zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.tar.gz";
            const string zipUrl = "https://github.com/adoptium/temurin17-binaries/releases/download/jdk-17/OpenJDK17U.zip";

            var zuluListJson = $$"""
            [
              {
                "package_uuid": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                "name": "zulu21.38.21-ca-jdk21.0.5-macosx_aarch64.tar.gz",
                "os": "macos", "arch": "arm", "hw_bitness": 64,
                "archive_type": "tar.gz", "javafx_bundled": false, "crac_supported": false,
                "java_version": [21, 0, 5],
                "download_url": "{{tarUrl}}",
                "sha256_hash": "{{tarSha}}",
                "size": {{tarGzBytes.Length}}
              }
            ]
            """;

            var handler = new MockHttpMessageHandler(req =>
            {
                var uri = req.RequestUri!.AbsoluteUri;
                if (uri.StartsWith("https://api.azul.com/", StringComparison.Ordinal))
                    return MockHttpMessageHandler.JsonResponse(zuluListJson);
                if (uri == tarUrl)
                    return MockHttpMessageHandler.BytesResponse(tarGzBytes);
                if (uri == zipUrl)
                    return MockHttpMessageHandler.BytesResponse(zipBytes);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var httpClient = new HttpClient(handler);
            using var service = new McJdkInstallService(httpClient);

            var packages = await service.FetchAvailablePackagesAsync(21, McArchType.Arm64, MacOsJdkVendor.AzulZulu);
            Assert.HasCount(1, packages);

            var installBase = Path.Combine(tempDir, "jdks");
            var progressReports = new List<McJdkInstallProgress>();
            var tarResult = await service.InstallAsync(packages[0], installBase, new SynchronousProgress<McJdkInstallProgress>(progressReports.Add));

            Assert.IsTrue(tarResult.IsBundleLayout);
            Assert.IsTrue(File.Exists(tarResult.JavaBinaryPath));
            Assert.IsTrue(tarResult.JavaBinaryPath.EndsWith(Path.Combine("Contents", "Home", "bin", "java"), StringComparison.Ordinal));
            Assert.IsNotEmpty(progressReports);

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(tarResult.JavaBinaryPath);
                Assert.IsTrue((mode & UnixFileMode.UserExecute) != 0);
            }

            var zipCandidate = new MacOsJdkDownloadCandidate(
                MacOsJdkVendor.EclipseAdoptium,
                "OpenJDK17U.zip",
                new Version(17, 0, 13),
                McArchType.Arm64,
                "zip",
                zipUrl,
                zipSha,
                zipBytes.Length);
            var zipResult = await service.InstallAsync(zipCandidate, installBase);
            Assert.IsTrue(zipResult.IsBundleLayout);
            Assert.IsTrue(File.Exists(zipResult.JavaBinaryPath));

            var badCandidate = zipCandidate with { Sha256 = new string('f', 64) };
            await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync(badCandidate, installBase));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [TestMethod]
    public void ExtractSafely_ShouldBlockZipSlipTarSlipAndEscapingSymlink()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-jdk-slip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dest = Path.Combine(tempDir, "dest", "jdk");
            var outside = Path.Combine(tempDir, "dest", "escaped.txt");

            var zipSlip = Path.Combine(tempDir, "slip.zip");
            File.WriteAllBytes(zipSlip, ArchiveTestFixtures.CreateZipBytes(("../escaped.txt", ArchiveTestFixtures.Utf8("bad"))));
            Assert.Throws<InvalidDataException>(() => McJdkInstallService.ExtractZipSafely(zipSlip, dest));
            Assert.IsFalse(File.Exists(outside));

            var tarSlip = Path.Combine(tempDir, "slip.tar.gz");
            File.WriteAllBytes(tarSlip, ArchiveTestFixtures.CreateTarGzBytes([
                ("../escaped.txt", ArchiveTestFixtures.Utf8("bad"), UnixFileMode.UserRead | UnixFileMode.UserWrite)
            ]));
            Assert.Throws<InvalidDataException>(() => McJdkInstallService.ExtractTarGzSafely(tarSlip, dest));
            Assert.IsFalse(File.Exists(outside));

            var symSlip = Path.Combine(tempDir, "symslip.tar.gz");
            File.WriteAllBytes(symSlip, ArchiveTestFixtures.CreateTarGzWithSymlink("bin/evil", "../../../etc/passwd"));
            Assert.Throws<InvalidDataException>(() => McJdkInstallService.ExtractTarGzSafely(symSlip, dest));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
