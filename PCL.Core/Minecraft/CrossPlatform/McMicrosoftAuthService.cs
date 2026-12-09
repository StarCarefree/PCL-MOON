using PCL.Core.App;
using PCL.Core.Minecraft.IdentityModel;
using PCL.Core.Minecraft.IdentityModel.OAuth;
using PCL.Core.Minecraft.Profile.Authentication;
using PCL.Core.Minecraft.Profile.Models;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public sealed record McDeviceCodePrompt(
    string UserCode,
    string VerificationUri,
    string? VerificationUriComplete,
    int ExpiresInSeconds,
    int IntervalSeconds,
    string Message);

public interface IMicrosoftAuthBackend
{
    Task<DeviceCodeData> GetDeviceCodeAsync(CancellationToken cancellationToken);
    Task<AuthorizeResult?> PollDeviceCodeAsync(DeviceCodeData data, CancellationToken cancellationToken);
    Task<AuthenticationResult> CompleteAsync(AuthorizeResult oauth, CancellationToken cancellationToken);
    Task<AuthenticationResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken);
}

internal sealed class MicrosoftProviderAuthBackend : IMicrosoftAuthBackend
{
    private readonly MicrosoftProvider _provider;

    public MicrosoftProviderAuthBackend(string? clientId)
    {
        var resolved = string.IsNullOrWhiteSpace(clientId) ? Secrets.MSOAuthClientId : clientId.Trim();
        if (string.IsNullOrWhiteSpace(resolved))
            throw new InvalidOperationException("当前构建未配置微软登录 Client ID（构建时需设置 PCL_MS_CLIENT_ID），请在配置或构造参数中提供有效的 Client ID。");

        _provider = new MicrosoftProvider(resolved);
    }

    public Task<DeviceCodeData> GetDeviceCodeAsync(CancellationToken cancellationToken) =>
        _provider.GetDeviceCodeAsync(cancellationToken);

    public Task<AuthorizeResult?> PollDeviceCodeAsync(DeviceCodeData data, CancellationToken cancellationToken) =>
        _provider.PollDeviceCodeAsync(data, cancellationToken);

    public Task<AuthenticationResult> CompleteAsync(AuthorizeResult oauth, CancellationToken cancellationToken) =>
        _provider.CompleteAsync(oauth, cancellationToken);

    public Task<AuthenticationResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken) =>
        _provider.RefreshAsync(new McProfile { RefreshToken = refreshToken }, cancellationToken);
}

public sealed class McMicrosoftAuthService
{
    private static readonly TimeSpan _DefaultRefreshWindow = TimeSpan.FromMinutes(5);

    private readonly McAccountStore _accountStore;
    private readonly IMicrosoftAuthBackend? _customBackend;
    private readonly string? _clientId;
    private readonly TimeSpan _refreshWindow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public McMicrosoftAuthService(
        McAccountStore accountStore,
        IMicrosoftAuthBackend? backend = null,
        string? clientId = null,
        TimeSpan? refreshWindow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        ArgumentNullException.ThrowIfNull(accountStore);
        _accountStore = accountStore;
        _customBackend = backend;
        _clientId = clientId;
        _refreshWindow = refreshWindow ?? _DefaultRefreshWindow;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public bool IsClientIdConfigured =>
        _customBackend is not null ||
        !string.IsNullOrWhiteSpace(_clientId) ||
        !string.IsNullOrWhiteSpace(Secrets.MSOAuthClientId);

    public async Task<McLauncherAccount> SignInWithDeviceCodeAsync(
        Func<McDeviceCodePrompt, Task> onDeviceCodeReady,
        Action<string>? onStatusChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onDeviceCodeReady);

        var backend = ResolveBackend();
        onStatusChanged?.Invoke("正在向微软请求设备授权码...");
        var deviceCode = await backend.GetDeviceCodeAsync(cancellationToken).ConfigureAwait(false);
        deviceCode.Validate();

        var expiresIn = Math.Max(deviceCode.ExpiresIn ?? 900, 1);
        var interval = Math.Max(deviceCode.Interval ?? 5, 1);
        var uri = deviceCode.VerificationUri ?? "https://login.microsoftonline.com/consumers/oauth2/deviceauth";
        var userCode = deviceCode.UserCode ?? string.Empty;
        var prompt = new McDeviceCodePrompt(
            UserCode: userCode,
            VerificationUri: uri,
            VerificationUriComplete: deviceCode.VerificationUriComplete,
            ExpiresInSeconds: expiresIn,
            IntervalSeconds: interval,
            Message: $"请在浏览器中打开 {uri} 并输入代码 {userCode} 完成登录。");

        await onDeviceCodeReady(prompt).ConfigureAwait(false);
        onStatusChanged?.Invoke("等待在浏览器中完成授权...");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
        AuthorizeResult? oauthResult = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("微软设备码登录已超时，请重新获取设备码。");

            await _delayAsync(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var poll = await backend.PollDeviceCodeAsync(deviceCode, cancellationToken).ConfigureAwait(false);
            if (poll is null)
                continue;

            if (!poll.IsError)
            {
                if (!string.IsNullOrWhiteSpace(poll.AccessToken))
                {
                    oauthResult = poll;
                    break;
                }
                continue;
            }

            switch (poll.Error)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval += 5;
                    continue;
                case "expired_token":
                    throw new TimeoutException("微软设备码已过期，请重新登录。");
                case "access_denied":
                    throw new OperationCanceledException("用户已拒绝或取消微软授权。", cancellationToken);
                default:
                    throw new IdentityModelAuthenticationException(poll.Error, poll.ErrorDescription);
            }
        }

        onStatusChanged?.Invoke("正在换取 Xbox 与 Minecraft 访问令牌...");
        var auth = await backend.CompleteAsync(oauthResult, cancellationToken).ConfigureAwait(false);
        var saved = _accountStore.UpsertMicrosoftAccount(
            playerName: auth.UserName,
            uuid: auth.Uuid,
            accessToken: auth.AccessToken,
            refreshToken: auth.RefreshToken,
            expiresAt: auth.ExpiresAt,
            microsoftUserId: auth.ClientToken,
            select: true);
        await _accountStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        onStatusChanged?.Invoke($"登录成功：{saved.PlayerName}");
        return saved;
    }

    public async Task<McLauncherAccount> EnsureFreshAccountAsync(
        McLauncherAccount account,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (account.Type != McAccountType.Microsoft)
            return account;

        var needsRefresh = string.IsNullOrWhiteSpace(account.AccessToken) ||
                           !account.ExpiresAt.HasValue ||
                           account.ExpiresAt.Value <= DateTimeOffset.UtcNow + _refreshWindow;
        if (!needsRefresh)
            return account;

        if (string.IsNullOrWhiteSpace(account.RefreshToken))
            throw new InvalidOperationException("微软账号缺少 RefreshToken，请重新登录。");

        var backend = ResolveBackend();
        var refreshed = await backend.RefreshAsync(account.RefreshToken, cancellationToken).ConfigureAwait(false);
        var keepSelected = string.Equals(_accountStore.SelectedAccountId, account.Id, StringComparison.Ordinal);

        var updated = _accountStore.UpsertMicrosoftAccount(
            playerName: refreshed.UserName,
            uuid: refreshed.Uuid,
            accessToken: refreshed.AccessToken,
            refreshToken: string.IsNullOrWhiteSpace(refreshed.RefreshToken) ? account.RefreshToken : refreshed.RefreshToken,
            expiresAt: refreshed.ExpiresAt,
            microsoftUserId: string.IsNullOrWhiteSpace(refreshed.ClientToken) ? account.MicrosoftUserId : refreshed.ClientToken,
            select: keepSelected);
        await _accountStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private IMicrosoftAuthBackend ResolveBackend() =>
        _customBackend ?? new MicrosoftProviderAuthBackend(_clientId);
}
