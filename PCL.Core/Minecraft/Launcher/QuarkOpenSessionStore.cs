using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
    public string SessionPath { get; }

    public QuarkOpenSessionStore(string launcherDirectory, string? dataDirectory = null)
    {
        _launcherDirectory = launcherDirectory;
        _dataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCL-MOON");
        SessionPath = Path.Combine(_dataDirectory, "quark-open-session.bin");
    }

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
