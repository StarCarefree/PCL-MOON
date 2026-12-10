using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Configuration;
using PCL.Core.Minecraft.Profile;
using PCL.Core.Minecraft.Profile.Models;
using PCL.Core.Utils.Secret;

namespace PCL.Core.Test.Minecraft;

[TestClass]
[DoNotParallelize]
public sealed class ProfileServicePersistenceTest
{
    private sealed class FakeConfigProvider(Dictionary<string, string>? values = null) : IConfigProvider
    {
        private readonly Dictionary<string, string> _values = values ?? new(StringComparer.Ordinal);

        public bool GetValue<T>(string key, [NotNullWhen(true)] out T? value, object? argument = null)
        {
            if (_values.TryGetValue(key, out var raw) && raw is T typed)
            {
                value = typed;
                return true;
            }
            value = default;
            return false;
        }

        public void SetValue<T>(string key, T value, object? argument = null)
        {
            if (value is string s) _values[key] = s;
        }

        public void Delete(string key, object? argument = null) => _values.Remove(key);
        public bool Exists(string key, object? argument = null) => _values.ContainsKey(key);
    }

    private string _tempDir = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PCLCE_ProfilePersist_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        EncryptHelper.OverrideKeyFile(Path.Combine(_tempDir, "UserKey.bin"));
        EncryptHelper.ResetKeyCache();
        ProfileService.ResetForTesting(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        ProfileService.ResetForTesting();
        EncryptHelper.ResetKeyCache();
        EncryptHelper.OverrideKeyFile(null);
        try { Directory.Delete(_tempDir, true); } catch { /* ignore */ }
    }

    [TestMethod]
    public void UnreadableProfile_BlocksAutoSave_UntilUserAddsNewProfile_ThenBacksUpAndPersists()
    {
        const string corruptedCiphertext = "RU5DI_corrupted_ciphertext";
        var persisted = new List<string>();
        ProfileService.ResetForTesting(_tempDir, serialized =>
        {
            persisted.Add(serialized);
            return true;
        });

        var encryptedProvider = new FakeConfigProvider();
        var sharedProvider = new FakeConfigProvider(new Dictionary<string, string>
        {
            ["Profile"] = corruptedCiphertext
        });

        ProfileService.Load(encryptedProvider, sharedProvider);

        Assert.IsTrue(ProfileService.HasUnreadableStorage);
        Assert.AreEqual(0, ProfileService.Profiles.Count);

        ProfileService.Save();
        ProfileService.Select(null);
        Assert.AreEqual(0, persisted.Count, "未添加新档案前不得将空列表写盘覆盖原凭据");

        ProfileService.Add(new McProfile
        {
            UserName = "Player",
            ProfileType = ProfileType.Microsoft,
            Uuid = "0123456789abcdef0123456789abcdef"
        });

        Assert.IsFalse(ProfileService.HasUnreadableStorage);
        Assert.AreEqual(1, persisted.Count);
        StringAssert.Contains(persisted[0], "Player");

        var backups = Directory.GetFiles(_tempDir, "profile-unreadable-*.bak");
        Assert.AreEqual(1, backups.Length);
        Assert.AreEqual(corruptedCiphertext, File.ReadAllText(backups[0]));
    }

    [TestMethod]
    public void UnreadableProfile_WhenEncryptionStillUnavailable_DoesNotResumePersistence()
    {
        const string corruptedCiphertext = "RU5DI_corrupted_ciphertext";
        var persisted = new List<string>();
        ProfileService.ResetForTesting(_tempDir, serialized =>
        {
            persisted.Add(serialized);
            return true;
        });

        var encryptedProvider = new FakeConfigProvider();
        var sharedProvider = new FakeConfigProvider(new Dictionary<string, string>
        {
            ["Profile"] = corruptedCiphertext
        });

        ProfileService.Load(encryptedProvider, sharedProvider);
        Assert.IsTrue(ProfileService.HasUnreadableStorage);

        File.WriteAllBytes(EncryptHelper.KeyFilePath, new byte[16]);
        using (new FileStream(EncryptHelper.KeyFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ProfileService.Add(new McProfile
            {
                UserName = "Player",
                ProfileType = ProfileType.Microsoft,
                Uuid = "0123456789abcdef0123456789abcdef"
            });
        }

        Assert.IsTrue(ProfileService.HasUnreadableStorage);
        Assert.AreEqual(0, persisted.Count);
        Assert.AreEqual(0, Directory.GetFiles(_tempDir, "profile-unreadable-*.bak").Length);
    }
}
