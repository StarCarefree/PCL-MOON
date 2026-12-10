using System;
using System.IO;
using PCL.Core.Utils.OS;
using Special = System.Environment.SpecialFolder;

namespace PCL.Core.App;

/// <summary>
/// Application global paths.<br/>
/// <b>NOTE</b>: The behaviors of all path strings depends on <see cref="Path"/> API provided by
/// .NET standard library. You should use <see cref="Path"/> and other APIs relative to it to process
/// any path string from this service, rather than concat paths manually.
/// </summary>
public static class Paths
{
    /// <summary>
    /// The default directory used for relative path combining.
    /// </summary>
    public static string DefaultDirectory => Basics.ExecutableDirectory;

    private static string _data;
    private static string _sharedData;
    private static string _sharedLocalData;
    private static string _temp;
    
    /// <summary>
    /// Per-instance data directory.
    /// </summary>
    public static string Data { get => _data; set => _data = value; }

    /// <summary>
    /// Shared synchronized data directory.
    /// </summary>
    public static string SharedData { get => _sharedData; set => _sharedData = value; }
    
    /// <summary>
    /// Shared synchronized data directory of old versions.<br/>
    /// Keep the value just for migration, DO NOT USE IT.
    /// </summary>
    public static string OldSharedData { get; set; }

    /// <summary>
    /// Shared local data directory, used to put some large files that can be released or downloaded back anytime.
    /// </summary>
    public static string SharedLocalData { get => _sharedLocalData; set => _sharedLocalData = value; }
    
    /// <summary>
    /// Temporary files directory (can be deleted anytime, except when the program is running).
    /// </summary>
    public static string Temp { get => _temp; set => _temp = value; }

    /// <summary>
    /// Get path string relative to a special folder.
    /// </summary>
    /// <param name="folder">the special folder</param>
    /// <param name="relative">the relative path</param>
    /// <returns>the path string relative to the special folder</returns>
    public static string GetSpecialPath(Special folder, string relative)
    {
        var folderPath = Environment.GetFolderPath(folder);
        return Path.Combine(folderPath, relative);
    }

    internal readonly record struct PlatformPaths(
        string Data,
        string SharedData,
        string SharedLocalData,
        string Temp,
        string OldSharedData);

    internal static PlatformPaths ResolveDefaultPaths(
        string osName,
        string homeDir,
        string executableDir,
        string tempDir,
        string appDataDir,
        string localAppDataDir,
        bool isDebug,
        string? xdgDataHome = null,
        string? xdgCacheHome = null,
        bool useWindowsNativeStorage = true)
    {
        if (string.Equals(osName, "windows", StringComparison.OrdinalIgnoreCase))
        {
            if (!useWindowsNativeStorage)
            {
                // 非 WINDOWS 目标构建在 Windows 上运行时不具备 CNG DPAPI，必须与正式版 PCLCE 隔离，防止覆盖 UserKey.bin 与共享配置。
                var cpName = isDebug ? "PCL-MOON_CrossPlatform_Debug" : "PCL-MOON_CrossPlatform";
                var cpOldName = isDebug ? ".PCL-MOON_CrossPlatform_Debug" : ".PCL-MOON_CrossPlatform";
                return new PlatformPaths(
                    Path.Combine(appDataDir, cpName),
                    Path.Combine(appDataDir, cpName),
                    Path.Combine(localAppDataDir, cpName),
                    Path.Combine(tempDir, cpName),
                    Path.Combine(appDataDir, cpOldName));
            }
            var winName = isDebug ? "PCLCE_Debug" : "PCLCE";
            var winOldName = isDebug ? ".PCLCEDebug" : ".PCLCE";
            return new PlatformPaths(
                Path.Combine(executableDir, "PCL"),
                Path.Combine(appDataDir, winName),
                Path.Combine(localAppDataDir, winName),
                Path.Combine(tempDir, winName),
                Path.Combine(appDataDir, winOldName));
        }

        var moonName = isDebug ? "PCL-MOON_Debug" : "PCL-MOON";
        var moonOldName = isDebug ? ".PCL-MOONDebug" : ".PCL-MOON";

        if (string.Equals(osName, "osx", StringComparison.OrdinalIgnoreCase))
        {
            // macOS 应用程序包内只读且受签名保护，绝不向 ExecutableDirectory/PCL 写入数据
            var appSupport = Path.Combine(homeDir, "Library", "Application Support");
            var caches = Path.Combine(homeDir, "Library", "Caches");
            return new PlatformPaths(
                Path.Combine(appSupport, moonName),
                Path.Combine(appSupport, moonName),
                Path.Combine(caches, "PCL-MOON"),
                Path.Combine(tempDir, moonName),
                Path.Combine(appSupport, moonOldName));
        }

        var dataRoot = string.IsNullOrWhiteSpace(xdgDataHome)
            ? Path.Combine(homeDir, ".local", "share")
            : xdgDataHome;
        var cacheRoot = string.IsNullOrWhiteSpace(xdgCacheHome)
            ? Path.Combine(homeDir, ".cache")
            : xdgCacheHome;
        return new PlatformPaths(
            Path.Combine(dataRoot, moonName),
            Path.Combine(dataRoot, moonName),
            Path.Combine(cacheRoot, moonName),
            Path.Combine(tempDir, moonName),
            Path.Combine(dataRoot, moonOldName));
    }

    static Paths()
    {
#if DEBUG
        const bool isDebug = true;
#else
        const bool isDebug = false;
#endif
        var homeDir = Environment.GetFolderPath(Special.UserProfile);
        if (string.IsNullOrWhiteSpace(homeDir))
            homeDir = Environment.GetEnvironmentVariable("HOME") ?? Path.GetTempPath();
        var osName = OperatingSystem.IsWindows()
            ? "windows"
            : OperatingSystem.IsMacOS()
                ? "osx"
                : "linux";

#if WINDOWS
        const bool useWindowsNativeStorage = true;
#else
        const bool useWindowsNativeStorage = false;
#endif
        var resolved = ResolveDefaultPaths(
            osName,
            homeDir,
            DefaultDirectory,
            Path.GetTempPath(),
            Environment.GetFolderPath(Special.ApplicationData),
            Environment.GetFolderPath(Special.LocalApplicationData),
            isDebug,
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
            useWindowsNativeStorage: useWindowsNativeStorage);

        _data = resolved.Data;
        _sharedData = resolved.SharedData;
        _sharedLocalData = resolved.SharedLocalData;
        _temp = resolved.Temp;
        OldSharedData = resolved.OldSharedData;
#if DEBUG
        // read environment variables
        EnvironmentInterop.ReadVariable("PCL_PATH", ref _data);
        EnvironmentInterop.ReadVariable("PCL_PATH_SHARED", ref _sharedData);
        EnvironmentInterop.ReadVariable("PCL_PATH_LOCAL", ref _sharedLocalData);
        EnvironmentInterop.ReadVariable("PCL_PATH_TEMP", ref _temp);
#endif
        // create directories
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(_sharedData);
        Directory.CreateDirectory(_sharedLocalData);
        Directory.CreateDirectory(_temp);
    }
}
