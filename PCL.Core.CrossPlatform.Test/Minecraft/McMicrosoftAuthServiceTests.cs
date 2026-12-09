using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.CrossPlatform;
using PCL.Core.Minecraft.IdentityModel.OAuth;
using PCL.Core.Minecraft.Profile.Authentication;
using PCL.Core.Minecraft.Profile.Models;
using PCL.Core.Utils.Secret;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
[DoNotParallelize]
public class McMicrosoftAuthServiceTests
{
    private sealed class FakeMicrosoftAuthBackend : IMicrosoftAuthBackend
    {
        private int _pollIndex;
        public List<TimeSpan> ObservedDelays { get; } = [];
        public Func<int, AuthorizeResult?>? OnPoll { get; set; }
        public int RefreshCallCount { get; private set; }

        public Task<DeviceCodeData> GetDeviceCodeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DeviceCodeData
            {
                DeviceCode = "dev-code-123",
                UserCode = "ABCD-1234",
                VerificationUri = "https://www.microsoft.com/link",
                ExpiresIn = 300,
                Interval = 5
            });

        public Task<AuthorizeResult?> PollDeviceCodeAsync(DeviceCodeData data, CancellationToken cancellationToken)
        {
            var idx = _pollIndex++;
            if (OnPoll is not null)
                return Task.FromResult(OnPoll(idx));

            return idx switch
            {
                0 => Task.FromResult<AuthorizeResult?>(new AuthorizeResult { Error = "authorization_pending" }),
                1 => Task.FromResult<AuthorizeResult?>(new AuthorizeResult { Error = "slow_down" }),
                _ => Task.FromResult<AuthorizeResult?>(new AuthorizeResult
                {
                    AccessToken = "msa-oauth-access",
                    RefreshToken = "msa-oauth-refresh"
                })
            };
        }

        public Task<AuthenticationResult> CompleteAsync(AuthorizeResult oauth, CancellationToken cancellationToken) =>
            Task.FromResult(new AuthenticationResult
            {
                ProfileType = ProfileType.Microsoft,
                UserName = "StarlightUser",
                Uuid = "12345678-1234-1234-1234-1234567890ab",
                AccessToken = "mc-jwt-token-1",
                RefreshToken = "msa-refresh-token-1",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
                ClientToken = "xuid-999"
            });

        public Task<AuthenticationResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
        {
            RefreshCallCount++;
            return Task.FromResult(new AuthenticationResult
            {
                ProfileType = ProfileType.Microsoft,
                UserName = "StarlightUser",
                Uuid = "12345678-1234-1234-1234-1234567890ab",
                AccessToken = "mc-jwt-token-refreshed",
                RefreshToken = "msa-refresh-token-2",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(4),
                ClientToken = "xuid-999"
            });
        }
    }

    [TestMethod]
    public async Task SignInAndEnsureFresh_ShouldPollDeviceCodePersistEncryptedAndRefreshWhenExpiring()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pcl-msauth-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var keyFile = Path.Combine(tempDir, "UserKey.bin");
        var storeFile = Path.Combine(tempDir, "mac-accounts.json");

        try
        {
            EncryptHelper.OverrideKeyFile(keyFile);
            EncryptHelper.ResetPlatformProtector();
            EncryptHelper.ResetKeyCache();

            var store = new McAccountStore(storeFile);
            var backend = new FakeMicrosoftAuthBackend();
            var service = new McMicrosoftAuthService(
                store,
                backend,
                delayAsync: (ts, ct) =>
                {
                    backend.ObservedDelays.Add(ts);
                    return Task.CompletedTask;
                });

            McDeviceCodePrompt? capturedPrompt = null;
            var statuses = new List<string>();
            var signedIn = await service.SignInWithDeviceCodeAsync(
                prompt =>
                {
                    capturedPrompt = prompt;
                    return Task.CompletedTask;
                },
                statuses.Add);

            Assert.IsNotNull(capturedPrompt);
            Assert.AreEqual("ABCD-1234", capturedPrompt.UserCode);
            Assert.HasCount(3, backend.ObservedDelays);
            Assert.AreEqual(TimeSpan.FromSeconds(5), backend.ObservedDelays[0]);
            Assert.AreEqual(TimeSpan.FromSeconds(10), backend.ObservedDelays[2]);
            Assert.AreEqual("StarlightUser", signedIn.PlayerName);
            Assert.AreEqual("mc-jwt-token-1", signedIn.AccessToken);
            Assert.IsTrue(File.Exists(storeFile));

            // 有效期充足时不应刷新
            var fresh = await service.EnsureFreshAccountAsync(signedIn);
            Assert.AreEqual(0, backend.RefreshCallCount);
            Assert.AreEqual("mc-jwt-token-1", fresh.AccessToken);

            // 临近过期（1 分钟内）应自动刷新并落盘
            var expiring = signedIn with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1) };
            var refreshed = await service.EnsureFreshAccountAsync(expiring);
            Assert.AreEqual(1, backend.RefreshCallCount);
            Assert.AreEqual("mc-jwt-token-refreshed", refreshed.AccessToken);
            Assert.AreEqual("msa-refresh-token-2", refreshed.RefreshToken);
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
    public async Task SignInWithDeviceCode_DeniedExpiredAndCancelled_ShouldThrowExpectedExceptions()
    {
        var store = new McAccountStore(Path.Combine(Path.GetTempPath(), "unused-" + Guid.NewGuid().ToString("N") + ".json"));

        var deniedBackend = new FakeMicrosoftAuthBackend
        {
            OnPoll = _ => new AuthorizeResult { Error = "access_denied" }
        };
        var deniedService = new McMicrosoftAuthService(store, deniedBackend, delayAsync: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            deniedService.SignInWithDeviceCodeAsync(_ => Task.CompletedTask));

        var expiredBackend = new FakeMicrosoftAuthBackend
        {
            OnPoll = _ => new AuthorizeResult { Error = "expired_token" }
        };
        var expiredService = new McMicrosoftAuthService(store, expiredBackend, delayAsync: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            expiredService.SignInWithDeviceCodeAsync(_ => Task.CompletedTask));

        using var cts = new CancellationTokenSource();
        var cancelService = new McMicrosoftAuthService(
            store,
            new FakeMicrosoftAuthBackend(),
            delayAsync: (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cancelService.SignInWithDeviceCodeAsync(_ => Task.CompletedTask, cancellationToken: cts.Token));
    }
}
