using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PCL.Core.Minecraft.Launcher;

/// <summary>DPAPI session shared across launcher restarts and single-exe payload versions.</summary>
public sealed class QuarkOpenSessionStore
{
    private readonly string _launcherDirectory;
    private readonly string _dataDirectory;
    private bool _migrationChecked;
    private bool _hasCachedFile;
    private bool _cachedExists;
    private long _cachedWriteTicks;
    private long _cachedLength;
    private QuarkOpenSession? _cachedSession;
    private string? _clientDeviceId;
    public string SessionPath { get; }
    public string DeviceIdPath { get; }
    public string AccountCachePath { get; }

    public QuarkOpenSessionStore(string launcherDirectory, string? dataDirectory = null)
    {
        _launcherDirectory = launcherDirectory;
        _dataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCL-MOON");
        SessionPath = Path.Combine(_dataDirectory, "quark-open-session.bin");
        DeviceIdPath = Path.Combine(_dataDirectory, "quark-open-device-id.txt");
        AccountCachePath = Path.Combine(_dataDirectory, "quark-open-account.json");
    }

    public string ClientDeviceId => GetOrCreateClientDeviceId();

    public string GetOrCreateClientDeviceId()
    {
        if (!string.IsNullOrEmpty(_clientDeviceId)) return _clientDeviceId;
        try
        {
            if (File.Exists(DeviceIdPath))
            {
                var existing = File.ReadAllText(DeviceIdPath).Trim();
                if (IsValidClientDeviceId(existing))
                {
                    _clientDeviceId = existing;
                    return existing;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var generated = "pcl-moon-" + Guid.NewGuid().ToString("N");
        _clientDeviceId = generated;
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

    private static bool IsValidClientDeviceId(string value) =>
        value.Length is >= 8 and <= 128 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    public QuarkOpenSession? Load()
    {
        var info = new FileInfo(SessionPath);
        var exists = info.Exists;
        var writeTicks = exists ? info.LastWriteTimeUtc.Ticks : 0L;
        var length = exists ? info.Length : 0L;

        if (_hasCachedFile && _cachedExists == exists && _cachedWriteTicks == writeTicks && _cachedLength == length)
        {
            if (_cachedSession is not null)
                return _cachedSession.IsReusable ? _cachedSession : null;
            if (!exists && _migrationChecked)
                return null;
        }

        QuarkOpenSession? saved = null;
        if (exists)
            saved = QuarkOpenSessionFile.TryLoad(SessionPath);

        _hasCachedFile = true;
        _cachedExists = exists;
        _cachedWriteTicks = writeTicks;
        _cachedLength = length;
        _cachedSession = saved;

        // Never replace an existing session with an older token from an extraction cache.
        if (saved is not null) return saved.IsReusable ? saved : null;
        if (_migrationChecked) return null;
        _migrationChecked = true;
        foreach (var path in LegacyPaths().Where(File.Exists)
                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var legacy = QuarkOpenSessionFile.TryLoad(path);
            if (legacy?.IsReusable != true) continue;
            Save(legacy);
            return legacy;
        }
        return null;
    }

    public void Save(QuarkOpenSession session)
    {
        QuarkOpenSessionFile.Save(SessionPath, session);
        _migrationChecked = true;
        var info = new FileInfo(SessionPath);
        _hasCachedFile = true;
        _cachedExists = info.Exists;
        _cachedWriteTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0L;
        _cachedLength = info.Exists ? info.Length : 0L;
        _cachedSession = session;
    }

    public void Clear()
    {
        try { if (File.Exists(SessionPath)) File.Delete(SessionPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ClearCachedAccountInfo();
        _migrationChecked = true;
        _hasCachedFile = true;
        _cachedExists = false;
        _cachedWriteTicks = 0L;
        _cachedLength = 0L;
        _cachedSession = null;
    }

    public QuarkAccountInfo? LoadCachedAccountInfo()
    {
        try
        {
            if (!File.Exists(AccountCachePath)) return null;
            var json = File.ReadAllBytes(AccountCachePath);
            return JsonSerializer.Deserialize<QuarkAccountInfo>(json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveCachedAccountInfo(QuarkAccountInfo info)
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

    private IEnumerable<string> LegacyPaths()
    {
        var paths = new List<string> { Path.Combine(_launcherDirectory, "PCL", "quark-open-session.bin") };
        var single = Path.Combine(_dataDirectory, "single");
        try
        {
            if (Directory.Exists(single))
                foreach (var directory in Directory.EnumerateDirectories(single))
                {
                    var name = Path.GetFileName(directory);
                    if (name.Length == 64 && name.All(Uri.IsHexDigit))
                        paths.Add(Path.Combine(directory, "PCL", "quark-open-session.bin"));
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return paths;
    }
}
