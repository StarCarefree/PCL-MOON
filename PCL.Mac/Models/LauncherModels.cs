using System;
using System.Collections.Generic;

namespace PCL.Mac.Models;

public enum NavPage
{
    Launch,
    Instances,
    Discover,
    Download,
    Logs,
    Settings
}

public enum AccountKind
{
    Offline,
    Microsoft
}

public enum DownloadMirrorKind
{
    Official,
    BmclApi
}

public enum GameLogLevel
{
    Info,
    Warn,
    Error,
    Stdout,
    Stderr
}

public sealed record AccountItem(
    string Id,
    string PlayerName,
    string Uuid,
    AccountKind Kind,
    string AccessToken = "0",
    DateTimeOffset? ExpiresAt = null)
{
    public string KindLabel => Kind == AccountKind.Microsoft ? "MSA" : "Offline";
}

public sealed record InstanceSummary(
    string Id,
    string DisplayName,
    string MinecraftVersion,
    string LoaderName,
    string MainClass,
    int RequiredJavaMajor,
    string VersionDirectory,
    string GameDirectory,
    string EffectiveArch,
    bool RequiresRosetta,
    int ClasspathLibraryCount,
    int NativeLibraryCount,
    string? NativeSummary = null);

public sealed record JavaRuntimeItem(
    string ExecutablePath,
    string VersionString,
    int MajorVersion,
    string BrandName,
    string ArchBadge,
    bool IsEnabled = true);

public sealed record McVersionItem(
    string Id,
    string Type,
    string ReleaseTime,
    string Url);

public sealed record JdkPackageItem(
    string Name,
    string Vendor,
    string Version,
    string Arch,
    string ArchiveType,
    string DownloadUrl,
    string Sha256,
    long SizeBytes)
{
    public string SizeMbText => SizeBytes > 0 ? $"{SizeBytes / (1024d * 1024d):F1} MB" : "-";
}

public sealed record GameLogLine(
    DateTimeOffset Timestamp,
    GameLogLevel Level,
    string Message)
{
    public string FormattedTime => Timestamp.ToString("HH:mm:ss");
    public string LevelTag => Level switch
    {
        GameLogLevel.Warn => "WARN",
        GameLogLevel.Error => "ERROR",
        GameLogLevel.Stderr => "STDERR",
        GameLogLevel.Stdout => "STDOUT",
        _ => "INFO"
    };
}

public sealed record DiscoverResourceItem(
    string Id,
    string Title,
    string Author,
    string Summary,
    string SourceName,
    string Category,
    string DownloadsText,
    string McVersionsText,
    string? ProjectUrl = null);

public sealed record McDeviceCodePromptInfo(
    string UserCode,
    string VerificationUri,
    string Message,
    int ExpiresInSeconds);

public sealed record LauncherPreferencesState(
    string MinecraftDirectory,
    int? SelectedMemoryMb,
    bool AutoMemory,
    DownloadMirrorKind DownloadMirror,
    string LanguageCode,
    string? SelectedInstanceId,
    string? SelectedAccountId,
    IReadOnlyList<string>? ManualJavaPaths = null);
