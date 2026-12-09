using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Core.Utils.Secret;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
[DoNotParallelize]
public class McAccountStoreTests
{
    [TestMethod]
    public async Task OfflineAndMicrosoftAccounts_ShouldCrudAndPersistEncryptedTokens()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-account-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var keyFile = Path.Combine(tempDir, "UserKey.bin");
        var storeFile = Path.Combine(tempDir, "mac-accounts.json");

        try
        {
            EncryptHelper.OverrideKeyFile(keyFile);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();

            var store = new McAccountStore(storeFile);
            var steve = store.AddOfflineAccount("Steve");
            var alex = store.AddOfflineAccount("Alex", select: false);
            Assert.AreEqual(McAccountStore.ComputeOfflineUuid("Steve"), steve.Uuid);
            Assert.AreEqual(steve.Id, store.SelectedAccountId);
            Assert.HasCount(2, store.Accounts);

            // 同名离线账号去重并切换选中
            var steveAgain = store.AddOfflineAccount("steve", select: true);
            Assert.AreEqual(steve.Id, steveAgain.Id);
            Assert.HasCount(2, store.Accounts);

            var renamed = store.RenameOfflineAccount(alex.Id, "AlexRenamed");
            Assert.IsNotNull(renamed);
            Assert.AreEqual("AlexRenamed", renamed.PlayerName);
            Assert.AreEqual(McAccountStore.ComputeOfflineUuid("AlexRenamed"), renamed.Uuid);

            const string secretAccess = "eyJ.secret.access.token.12345";
            const string secretRefresh = "M.R3_BAY.secret.refresh.67890";
            var msa = store.UpsertMicrosoftAccount(
                "MsPlayer",
                "12345678-1234-1234-1234-1234567890ab",
                secretAccess,
                secretRefresh,
                DateTimeOffset.UtcNow.AddHours(1),
                microsoftUserId: "xuid-001",
                select: true);

            await store.SaveAsync();
            var rawJson = await File.ReadAllTextAsync(storeFile);
            Assert.IsFalse(rawJson.Contains(secretAccess, StringComparison.Ordinal));
            Assert.IsFalse(rawJson.Contains(secretRefresh, StringComparison.Ordinal));

            // 重置缓存后由新实例读取，确认可解密还原令牌
            EncryptHelper.ResetKeyCache();
            var reloaded = new McAccountStore(storeFile);
            await reloaded.LoadAsync();
            Assert.HasCount(3, reloaded.Accounts);
            Assert.AreEqual(msa.Id, reloaded.SelectedAccountId);
            Assert.AreEqual(secretAccess, reloaded.SelectedAccount?.AccessToken);
            Assert.AreEqual(secretRefresh, reloaded.SelectedAccount?.RefreshToken);
            Assert.AreEqual("123456781234123412341234567890ab", reloaded.SelectedAccount?.Uuid);

            Assert.IsTrue(reloaded.SelectAccount(steve.Id));
            Assert.AreEqual(steve.Id, reloaded.SelectedAccountId);

            Assert.IsTrue(reloaded.RemoveAccount(steve.Id));
            Assert.HasCount(2, reloaded.Accounts);
            Assert.IsNotNull(reloaded.SelectedAccountId);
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
