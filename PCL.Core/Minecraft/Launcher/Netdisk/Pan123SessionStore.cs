using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace PCL.Core.Minecraft.Launcher;

/// <summary>123 网盘登录会话。ToString 不得包含任何令牌或密码。</summary>
public sealed class Pan123Session
{
    internal string AccessToken { get; }
    public string Username { get; }
    internal string Password { get; }
    public bool RememberPassword { get; }
    public string UserId { get; }
    public string LoginUuid { get; }
    public bool AutoLoginBlocked { get; }

    public Pan123Session(
        string accessToken,
        string username = "",
        string password = "",
        bool rememberPassword = false,
        string userId = "",
        string loginUuid = "",
        bool autoLoginBlocked = false)
    {
        AccessToken = accessToken ?? "";
        Username = username ?? "";
        RememberPassword = rememberPassword && !string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password);
        Password = RememberPassword ? (password ?? "") : "";
        UserId = userId ?? "";
        LoginUuid = string.IsNullOrWhiteSpace(loginUuid) ? Guid.NewGuid().ToString("N") : loginUuid;
        AutoLoginBlocked = autoLoginBlocked;
    }

    public bool HasToken => AccessToken.Length > 0;
    public bool HasPasswordCredentials => RememberPassword && Username.Length > 0 && Password.Length > 0;
    public bool IsReusable => HasToken || (HasPasswordCredentials && !AutoLoginBlocked);

    public Pan123Session WithAccessToken(string token, string? userId = null, bool? autoLoginBlocked = null) =>
        new(
            token,
            Username,
            Password,
            RememberPassword,
            string.IsNullOrEmpty(userId) ? UserId : userId,
            LoginUuid,
            autoLoginBlocked ?? AutoLoginBlocked);

    public Pan123Session WithAutoLoginBlocked(bool blocked) =>
        new(AccessToken, Username, Password, RememberPassword, UserId, LoginUuid, blocked);

    public override string ToString() => "Pan123Session";
}

public static class Pan123SessionFile
{
    private sealed class Stored
    {
        public string AccessToken { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public bool RememberPassword { get; set; }
        public string UserId { get; set; } = "";
        public string LoginUuid { get; set; } = "";
        public bool AutoLoginBlocked { get; set; }
    }

    public static Pan123Session? TryLoad(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            var json = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var stored = JsonSerializer.Deserialize<Stored>(json);
                if (stored is null) return null;
                var session = new Pan123Session(
                    stored.AccessToken,
                    stored.Username,
                    stored.RememberPassword ? stored.Password : "",
                    stored.RememberPassword,
                    stored.UserId,
                    stored.LoginUuid,
                    stored.AutoLoginBlocked);
                return session.HasToken || session.HasPasswordCredentials ? session : null;
            }
            finally { CryptographicOperations.ZeroMemory(json); }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static void Save(string path, Pan123Session session)
    {
        if (session is null || (!session.HasToken && !session.HasPasswordCredentials))
            throw new NetdiskException(NetdiskProviderKind.Pan123, NetdiskErrorKind.AuthRequired, "没有可保存的 123 网盘登录信息。");
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Stored
        {
            AccessToken = session.AccessToken,
            Username = session.Username,
            Password = session.RememberPassword ? session.Password : "",
            RememberPassword = session.RememberPassword,
            UserId = session.UserId,
            LoginUuid = session.LoginUuid,
            AutoLoginBlocked = session.AutoLoginBlocked
        });
        byte[] protectedBytes;
        try { protectedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var directory = Path.GetDirectoryName(path)
                        ?? throw new NetdiskException(NetdiskProviderKind.Pan123, NetdiskErrorKind.Unknown, "无法保存 123 登录会话。");
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

public sealed class Pan123SessionStore
{
    private readonly string _dataDirectory;
    private bool _hasCachedFile;
    private bool _cachedExists;
    private long _cachedWriteTicks;
    private long _cachedLength;
    private Pan123Session? _cachedSession;
    private string? _loginUuid;

    public string SessionPath { get; }
    public string AccountCachePath { get; }
    public string LoginUuidPath { get; }

    public Pan123SessionStore(string? dataDirectory = null)
    {
        _dataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCL-MOON");
        SessionPath = Path.Combine(_dataDirectory, "pan123-session.bin");
        AccountCachePath = Path.Combine(_dataDirectory, "pan123-account.json");
        LoginUuidPath = Path.Combine(_dataDirectory, "pan123-login-uuid.txt");
    }

    public string GetOrCreateLoginUuid()
    {
        if (!string.IsNullOrEmpty(_loginUuid)) return _loginUuid;
        try
        {
            if (File.Exists(LoginUuidPath))
            {
                var existing = File.ReadAllText(LoginUuidPath).Trim();
                if (existing.Length is >= 16 and <= 64 && existing.All(char.IsAsciiLetterOrDigit))
                {
                    _loginUuid = existing;
                    return existing;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var generated = Guid.NewGuid().ToString("N");
        _loginUuid = generated;
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            var temp = LoginUuidPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, generated);
                File.Move(temp, LoginUuidPath, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return generated;
    }

    public Pan123Session? Load()
    {
        var info = new FileInfo(SessionPath);
        var exists = info.Exists;
        var writeTicks = exists ? info.LastWriteTimeUtc.Ticks : 0L;
        var length = exists ? info.Length : 0L;

        if (_hasCachedFile && _cachedExists == exists && _cachedWriteTicks == writeTicks && _cachedLength == length)
            return _cachedSession;

        var saved = exists ? Pan123SessionFile.TryLoad(SessionPath) : null;
        _hasCachedFile = true;
        _cachedExists = exists;
        _cachedWriteTicks = writeTicks;
        _cachedLength = length;
        _cachedSession = saved;
        if (saved is not null && !string.IsNullOrEmpty(saved.LoginUuid))
            _loginUuid = saved.LoginUuid;
        return saved;
    }

    public void Save(Pan123Session session)
    {
        Pan123SessionFile.Save(SessionPath, session);
        var info = new FileInfo(SessionPath);
        _hasCachedFile = true;
        _cachedExists = info.Exists;
        _cachedWriteTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0L;
        _cachedLength = info.Exists ? info.Length : 0L;
        _cachedSession = session;
        if (!string.IsNullOrEmpty(session.LoginUuid))
            _loginUuid = session.LoginUuid;
    }

    public void Clear()
    {
        try { if (File.Exists(SessionPath)) File.Delete(SessionPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ClearCachedAccountInfo();
        _hasCachedFile = true;
        _cachedExists = false;
        _cachedWriteTicks = 0L;
        _cachedLength = 0L;
        _cachedSession = null;
    }

    public NetdiskAccountInfo? LoadCachedAccountInfo()
    {
        try
        {
            if (!File.Exists(AccountCachePath)) return null;
            return JsonSerializer.Deserialize<NetdiskAccountInfo>(File.ReadAllBytes(AccountCachePath));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveCachedAccountInfo(NetdiskAccountInfo info)
    {
        if (info is null) return;
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(info);
            var temp = AccountCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, AccountCachePath, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void ClearCachedAccountInfo()
    {
        try { if (File.Exists(AccountCachePath)) File.Delete(AccountCachePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
