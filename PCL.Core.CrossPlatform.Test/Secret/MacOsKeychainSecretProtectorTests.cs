using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.UI.WebHost;
using PCL.Core.Utils.Secret;

namespace PCL.Core.CrossPlatform.Test.Secret;

[TestClass]
public class MacOsKeychainSecretProtectorTests
{
    private sealed class InMemoryKeychainBackend : IMacKeychainBackend
    {
        private readonly Dictionary<(string Service, string Account), byte[]> _items = new();
        public bool FailReads { get; set; }
        public bool FailWrites { get; set; }

        public bool TryReadGenericPassword(string service, string account, out byte[]? secret)
        {
            if (FailReads || !_items.TryGetValue((service, account), out var value))
            {
                secret = null;
                return false;
            }
            secret = value.AsSpan().ToArray();
            return true;
        }

        public bool WriteGenericPassword(string service, string account, byte[] secret)
        {
            if (FailWrites) return false;
            _items[(service, account)] = secret.AsSpan().ToArray();
            return true;
        }

        public bool DeleteGenericPassword(string service, string account) =>
            _items.Remove((service, account));
    }

    private sealed class XorFallbackProtector : IPlatformSecretProtector
    {
        public byte[] Protect(byte[] plaintext)
        {
            var output = new byte[plaintext.Length];
            for (var i = 0; i < plaintext.Length; i++) output[i] = (byte)(plaintext[i] ^ 0x3C);
            return output;
        }

        public byte[] Unprotect(byte[] protectedData)
        {
            var output = new byte[protectedData.Length];
            for (var i = 0; i < protectedData.Length; i++) output[i] = (byte)(protectedData[i] ^ 0x3C);
            return output;
        }
    }

    [TestMethod]
    public void KeychainProtector_ShouldCreatePersistReuseMasterKeyAndDetectTampering()
    {
        var backend = new InMemoryKeychainBackend();
        var protector = new MacOsKeychainSecretProtector(backend);
        var plaintext = Encoding.UTF8.GetBytes("mac-keychain-roundtrip-secret-32b!");

        var cipher = protector.Protect(plaintext);
        CollectionAssert.AreNotEqual(plaintext, cipher);
        CollectionAssert.AreEqual(plaintext, protector.Unprotect(cipher));

        // 清除内存缓存后再次解密应从 Keychain 后端读取同一主密钥
        protector.ResetCache();
        CollectionAssert.AreEqual(plaintext, protector.Unprotect(cipher));

        Assert.IsTrue(backend.TryReadGenericPassword(
            MacOsKeychainSecretProtector.DefaultServiceName,
            MacOsKeychainSecretProtector.DefaultAccountName,
            out var storedKey));
        Assert.IsNotNull(storedKey);
        Assert.HasCount(32, storedKey);

        var tampered = cipher.AsSpan().ToArray();
        tampered[^1] ^= 0xFF;
        Assert.Throws<AuthenticationTagMismatchException>(() => protector.Unprotect(tampered));
    }

    [TestMethod]
    public void FallbackSecretProtector_ShouldFallbackGracefullyWhenKeychainUnavailable()
    {
        var failingBackend = new InMemoryKeychainBackend { FailReads = true, FailWrites = true };
        var keychain = new MacOsKeychainSecretProtector(failingBackend);
        var fallback = new XorFallbackProtector();
        var combined = new FallbackSecretProtector(keychain, fallback);

        var data = Encoding.UTF8.GetBytes("fallback-payload");
        var protectedViaFallback = combined.Protect(data);
        Assert.IsTrue(combined.IsUsingFallback);
        CollectionAssert.AreEqual(data, combined.Unprotect(protectedViaFallback));

        // 当主 Keychain 恢复可用后，新数据优先使用主保护器，同时仍可解旧回退密文
        var workingBackend = new InMemoryKeychainBackend();
        var workingCombined = new FallbackSecretProtector(new MacOsKeychainSecretProtector(workingBackend), fallback);
        var protectedViaPrimary = workingCombined.Protect(data);
        Assert.IsFalse(workingCombined.IsUsingFallback);
        CollectionAssert.AreEqual(data, workingCombined.Unprotect(protectedViaPrimary));
        CollectionAssert.AreEqual(data, workingCombined.Unprotect(protectedViaFallback));
        Assert.IsFalse(string.IsNullOrWhiteSpace(EncryptHelper.PlatformProtectorDescription));
    }

    [TestMethod]
    public void WebHostCapability_EvaluateCrossPlatform_ShouldReportMacWkWebViewWithoutBreakingEvaluate()
    {
        var legacyMac = WebHostCapability.Evaluate(WebHostOs.MacOS, null);
        Assert.AreEqual("None", legacyMac.EmbeddedEngine);

        var crossMac = WebHostCapability.EvaluateCrossPlatform(WebHostOs.MacOS, null, macWkWebViewAvailable: true);
        Assert.AreEqual("AvaloniaWkWebView", crossMac.EmbeddedEngine);
        Assert.IsTrue(crossMac.PageLayerPortable);

        var fallbackMac = WebHostCapability.EvaluateCrossPlatform(WebHostOs.MacOS, null, macWkWebViewAvailable: false);
        Assert.AreEqual("AvaloniaFallback", fallbackMac.EmbeddedEngine);
    }
}
