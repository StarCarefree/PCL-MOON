using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Utils.Secret;

namespace PCL.Core.CrossPlatform.Test.Secret;

[TestClass]
[DoNotParallelize]
public class EncryptHelperTests
{
    private sealed class XorTestSecretProtector : IPlatformSecretProtector
    {
        private const byte Mask = 0x5A;
        public int ProtectCalls { get; private set; }
        public int UnprotectCalls { get; private set; }

        public byte[] Protect(byte[] plaintext)
        {
            ProtectCalls++;
            var output = new byte[plaintext.Length];
            for (var i = 0; i < plaintext.Length; i++) output[i] = (byte)(plaintext[i] ^ Mask);
            return output;
        }

        public byte[] Unprotect(byte[] protectedData)
        {
            UnprotectCalls++;
            var output = new byte[protectedData.Length];
            for (var i = 0; i < protectedData.Length; i++) output[i] = (byte)(protectedData[i] ^ Mask);
            return output;
        }
    }

    [TestMethod]
    public void SecretEncryptAndDecrypt_DefaultCrossPlatformProtector_ShouldRoundTripAndPersistKey()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-encrypt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var keyFile = Path.Combine(tempDir, "UserKey.bin");

        try
        {
            EncryptHelper.OverrideKeyFile(keyFile);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();

            Assert.AreEqual(string.Empty, EncryptHelper.SecretEncrypt(null));
            Assert.AreEqual(string.Empty, EncryptHelper.SecretEncrypt(string.Empty));
            Assert.AreEqual(string.Empty, EncryptHelper.SecretDecrypt(null));
            Assert.AreEqual(string.Empty, EncryptHelper.SecretDecrypt(string.Empty));

            const string payload = "pcl-moon-token-中文测试-!@#$%^&*()_+-=123456";
            var cipher = EncryptHelper.SecretEncrypt(payload);
            Assert.AreNotEqual(payload, cipher);
            Assert.AreEqual(payload, EncryptHelper.SecretDecrypt(cipher));
            Assert.IsTrue(File.Exists(keyFile));

            // 清空内存缓存后再次从磁盘恢复同一把密钥并解密
            EncryptHelper.ResetKeyCache();
            Assert.AreEqual(payload, EncryptHelper.SecretDecrypt(cipher));

            var keyContainer = EncryptHelper.EncryptionData.FromBytes(File.ReadAllBytes(keyFile));
            Assert.AreEqual(3u, keyContainer.Version);

            if (!OperatingSystem.IsWindows())
            {
                Assert.AreEqual(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(keyFile));
            }
        }
        finally
        {
            EncryptHelper.OverrideKeyFile(null);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [TestMethod]
    public void SecretEncryptAndDecrypt_CustomPlatformProtector_ShouldUseInjectedProtector()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-custom-protector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var keyFile = Path.Combine(tempDir, "UserKey.bin");

        try
        {
            var customProtector = new XorTestSecretProtector();
            EncryptHelper.OverrideKeyFile(keyFile);
            EncryptHelper.PlatformProtector = customProtector;
            EncryptHelper.ResetKeyCache();

            var cipher = EncryptHelper.SecretEncrypt("custom-keychain-secret");
            Assert.IsGreaterThan(0, customProtector.ProtectCalls);
            Assert.IsGreaterThan(0, customProtector.UnprotectCalls);

            EncryptHelper.ResetKeyCache();
            Assert.AreEqual("custom-keychain-secret", EncryptHelper.SecretDecrypt(cipher));
        }
        finally
        {
            EncryptHelper.OverrideKeyFile(null);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [TestMethod]
    public void PlatformProtector_TamperedKeyBlob_ShouldFailUnprotect()
    {
        EncryptHelper.ResetPlatformProtector();
        var protector = EncryptHelper.PlatformProtector;
        var plaintext = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        var protectedBlob = protector.Protect(plaintext);

        var roundTrip = protector.Unprotect(protectedBlob);
        CollectionAssert.AreEqual(plaintext, roundTrip);

        protectedBlob[^1] ^= 0xFF;
        Assert.Throws<AuthenticationTagMismatchException>(() => protector.Unprotect(protectedBlob));
    }

    [TestMethod]
    public void LoadKey_WindowsDpapiVersionOnNonWindowsBuild_ShouldNotQuarantineOrOverwrite()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-win-dpapi-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var keyFile = Path.Combine(tempDir, "UserKey.bin");
        var originalBytes = EncryptHelper.EncryptionData.ToBytes(new EncryptHelper.EncryptionData
        {
            Version = 2,
            Data = [1, 2, 3, 4, 5, 6, 7, 8]
        });
        File.WriteAllBytes(keyFile, originalBytes);

        try
        {
            EncryptHelper.OverrideKeyFile(keyFile);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();

            Assert.Throws<InvalidOperationException>(() => _ = EncryptHelper.EncryptionKey);
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(keyFile));
            Assert.IsEmpty(Directory.GetFiles(tempDir, "UserKey.bin.broken-*"));
        }
        finally
        {
            EncryptHelper.OverrideKeyFile(null);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
