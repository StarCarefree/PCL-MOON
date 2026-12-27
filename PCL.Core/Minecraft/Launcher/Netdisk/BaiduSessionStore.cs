using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.Launcher;

/// <summary>百度网盘登录会话。ToString 不得输出 Cookie 或 BDUSS。</summary>
public sealed class BaiduSession
{
    internal string Cookie { get; }
    public string DeviceId { get; }
    public string UserId { get; }
    public string Nickname { get; }

    public BaiduSession(string cookie, string deviceId, string userId = "", string nickname = "")
    {
        Cookie = cookie ?? "";
        DeviceId = IsValidDeviceId(deviceId) ? deviceId : GenerateDeviceId();
        UserId = userId ?? "";
        Nickname = nickname ?? "";
    }

    public bool HasCookie => Cookie.Length > 0 && BaiduQrLoginClient.TryExtractBduss(Cookie, out _);

    public static string GenerateDeviceId() => Guid.NewGuid().ToString("N").ToUpperInvariant() + "|0";

    public static bool IsValidDeviceId(string? value) =>
        !string.IsNullOrEmpty(value) && Regex.IsMatch(value, @"^[A-Fa-f0-9]{32}\|0$", RegexOptions.CultureInvariant);

    public override string ToString() => "BaiduSession";
}

public static class BaiduSessionFile
{
    private sealed class Stored
    {
        public string Cookie { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string UserId { get; set; } = "";
        public string Nickname { get; set; } = "";
    }

    public static BaiduSession? TryLoad(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            var json = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var stored = JsonSerializer.Deserialize<Stored>(json);
                if (stored is null || string.IsNullOrWhiteSpace(stored.Cookie)) return null;
                var session = new BaiduSession(stored.Cookie, stored.DeviceId, stored.UserId, stored.Nickname);
                return session.HasCookie ? session : null;
            }
            finally { CryptographicOperations.ZeroMemory(json); }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static void Save(string path, BaiduSession session)
    {
        if (session is null || !session.HasCookie)
            throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.AuthRequired, "没有可保存的百度网盘登录信息。");
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Stored
        {
            Cookie = session.Cookie,
            DeviceId = session.DeviceId,
            UserId = session.UserId,
            Nickname = session.Nickname
        });
        byte[] protectedBytes;
        try { protectedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var directory = Path.GetDirectoryName(path)
                        ?? throw new NetdiskException(NetdiskProviderKind.Baidu, NetdiskErrorKind.Unknown, "无法保存百度登录会话。");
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

public sealed class BaiduSessionStore
{
    private readonly string _dataDirectory;
    private bool _hasCachedFile;
    private bool _cachedExists;
    private long _cachedWriteTicks;
    private long _cachedLength;
    private BaiduSession? _cachedSession;
    private string? _deviceId;

    public string SessionPath { get; }
    public string DeviceIdPath { get; }
    public string AccountCachePath { get; }

    public BaiduSessionStore(string? dataDirectory = null)
    {
        _dataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCL-MOON");
        SessionPath = Path.Combine(_dataDirectory, "baidu-session.bin");
        DeviceIdPath = Path.Combine(_dataDirectory, "baidu-device-id.txt");
        AccountCachePath = Path.Combine(_dataDirectory, "baidu-account.json");
    }

    public string GetOrCreateDeviceId()
    {
        if (!string.IsNullOrEmpty(_deviceId)) return _deviceId;
        try
        {
            if (File.Exists(DeviceIdPath))
            {
                var existing = File.ReadAllText(DeviceIdPath).Trim();
                if (BaiduSession.IsValidDeviceId(existing))
                {
                    _deviceId = existing;
                    return existing;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var generated = BaiduSession.GenerateDeviceId();
        _deviceId = generated;
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            var temp = DeviceIdPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, generated);
                File.Move(temp, DeviceIdPath, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return generated;
    }

    public BaiduSession? Load()
    {
        var info = new FileInfo(SessionPath);
        var exists = info.Exists;
        var writeTicks = exists ? info.LastWriteTimeUtc.Ticks : 0L;
        var length = exists ? info.Length : 0L;

        if (_hasCachedFile && _cachedExists == exists && _cachedWriteTicks == writeTicks && _cachedLength == length)
            return _cachedSession;

        var saved = exists ? BaiduSessionFile.TryLoad(SessionPath) : null;
        _hasCachedFile = true;
        _cachedExists = exists;
        _cachedWriteTicks = writeTicks;
        _cachedLength = length;
        _cachedSession = saved;
        if (saved is not null && BaiduSession.IsValidDeviceId(saved.DeviceId))
            _deviceId = saved.DeviceId;
        return saved;
    }

    public void Save(BaiduSession session)
    {
        BaiduSessionFile.Save(SessionPath, session);
        var info = new FileInfo(SessionPath);
        _hasCachedFile = true;
        _cachedExists = info.Exists;
        _cachedWriteTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0L;
        _cachedLength = info.Exists ? info.Length : 0L;
        _cachedSession = session;
        if (BaiduSession.IsValidDeviceId(session.DeviceId))
            _deviceId = session.DeviceId;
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
