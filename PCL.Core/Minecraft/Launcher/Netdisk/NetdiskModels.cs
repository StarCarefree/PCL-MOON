using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace PCL.Core.Minecraft.Launcher;

public enum NetdiskProviderKind
{
    None = 0,
    Quark,
    Pan123,
    Baidu
}

public enum NetdiskErrorKind
{
    Unknown = 0,
    AuthRequired,
    AuthExpired,
    PasscodeRequired,
    InvalidPasscode,
    ShareExpired,
    RateLimited,
    QuotaOrSizeLimited,
    CaptchaRequired,
    NetworkError
}

public sealed class NetdiskShareLink
{
    public NetdiskProviderKind Kind { get; }
    public string CanonicalUrl { get; }
    public string ShareId { get; }
    public string Passcode { get; }

    public NetdiskShareLink(NetdiskProviderKind kind, string canonicalUrl, string shareId, string? passcode = null)
    {
        Kind = kind;
        CanonicalUrl = canonicalUrl ?? "";
        ShareId = shareId ?? "";
        Passcode = passcode ?? "";
    }

    public NetdiskShareLink WithPasscode(string? passcode)
    {
        var clean = (passcode ?? "").Trim();
        var canonical = Kind switch
        {
            NetdiskProviderKind.Quark => string.IsNullOrEmpty(clean)
                ? $"https://pan.quark.cn/s/{ShareId}"
                : $"https://pan.quark.cn/s/{ShareId}?pwd={clean}",
            NetdiskProviderKind.Pan123 => string.IsNullOrEmpty(clean)
                ? $"https://www.123pan.com/s/{ShareId}"
                : $"https://www.123pan.com/s/{ShareId}?pwd={clean}",
            NetdiskProviderKind.Baidu => string.IsNullOrEmpty(clean)
                ? $"https://pan.baidu.com/s/1{ShareId}"
                : $"https://pan.baidu.com/s/1{ShareId}?pwd={clean}",
            _ => CanonicalUrl
        };
        return new NetdiskShareLink(Kind, canonical, ShareId, clean);
    }

    public override string ToString() => $"{Kind}:{ShareId}";
}

public sealed class NetdiskShareFile
{
    public NetdiskProviderKind Kind { get; }
    public string ShareUrl { get; }
    public string ShareId { get; }
    public string Passcode { get; }
    public string FileId { get; }
    public string FileName { get; }
    public long Size { get; }
    public string? Md5 { get; }
    public string Path { get; }

    // Quark 扩展字段
    public string Stoken { get; }
    public string ShareFidToken { get; }

    // Pan123 扩展字段
    public string S3KeyFlag { get; }
    public string Etag { get; }
    public string StorageNode { get; }

    // Baidu 扩展字段
    public string ShareNumericId { get; }
    public string Uk { get; }
    public string Sekey { get; }
    public string RemotePath { get; }

    public NetdiskShareFile(
        NetdiskProviderKind kind,
        string shareUrl,
        string shareId,
        string? passcode,
        string fileId,
        string fileName,
        long size,
        string? md5 = null,
        string path = "",
        string stoken = "",
        string shareFidToken = "",
        string s3KeyFlag = "",
        string etag = "",
        string storageNode = "",
        string shareNumericId = "",
        string uk = "",
        string sekey = "",
        string remotePath = "")
    {
        Kind = kind;
        ShareUrl = shareUrl ?? "";
        ShareId = shareId ?? "";
        Passcode = passcode ?? "";
        FileId = fileId ?? "";
        FileName = fileName ?? "";
        Size = size > 0 ? size : 0;
        Md5 = string.IsNullOrWhiteSpace(md5) ? null : md5.Trim().ToLowerInvariant();
        Path = path ?? "";
        Stoken = stoken ?? "";
        ShareFidToken = shareFidToken ?? "";
        S3KeyFlag = s3KeyFlag ?? "";
        Etag = etag ?? "";
        StorageNode = storageNode ?? "";
        ShareNumericId = shareNumericId ?? "";
        Uk = uk ?? "";
        Sekey = sekey ?? "";
        RemotePath = remotePath ?? "";
    }

    public override string ToString() => FileName;
}

public sealed class NetdiskShareEntry
{
    public string Name { get; }
    public string Path { get; }
    public bool Directory { get; }
    public long Size { get; }
    public NetdiskShareFile? ShareFile { get; }

    public NetdiskShareEntry(string name, string path, bool directory, long size, NetdiskShareFile? shareFile = null)
    {
        Name = name ?? "";
        Path = path ?? "";
        Directory = directory;
        Size = size > 0 ? size : 0;
        ShareFile = shareFile;
    }

    public override string ToString() => Name;
}

public sealed class NetdiskShareListing
{
    public const int MaxEntries = 200;

    public NetdiskProviderKind Kind { get; }
    public string Path { get; }
    public bool Truncated { get; }
    public IReadOnlyList<NetdiskShareEntry> Entries { get; }

    public NetdiskShareListing(NetdiskProviderKind kind, string path, bool truncated, IReadOnlyList<NetdiskShareEntry> entries)
    {
        Kind = kind;
        Path = path ?? "";
        Truncated = truncated;
        Entries = entries ?? [];
    }

    public override string ToString() => Path;
}

// 非 record：ToString() 严禁输出签名直链 URL、Cookie 或 Token。
public sealed class NetdiskResolvedDownload
{
    public NetdiskProviderKind Kind { get; }
    public string Url { get; }
    public string FileName { get; }
    public long ExpectedSize { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public string? ExpectedMd5 { get; }
    public bool SavedToDrive { get; }
    public bool ReusedExisting { get; }
    public string CleanupToken { get; }
    public string RefreshToken { get; }
    public string Profile { get; }

    public NetdiskResolvedDownload(
        NetdiskProviderKind kind,
        string url,
        string fileName,
        long expectedSize,
        IReadOnlyDictionary<string, string> headers,
        string? expectedMd5 = null,
        bool savedToDrive = false,
        bool reusedExisting = false,
        string cleanupToken = "",
        string refreshToken = "",
        string profile = "")
    {
        Kind = kind;
        Url = url ?? "";
        FileName = fileName ?? "";
        ExpectedSize = expectedSize > 0 ? expectedSize : 0;
        Headers = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase));
        ExpectedMd5 = string.IsNullOrWhiteSpace(expectedMd5) ? null : expectedMd5.Trim().ToLowerInvariant();
        SavedToDrive = savedToDrive;
        ReusedExisting = reusedExisting;
        CleanupToken = cleanupToken ?? "";
        RefreshToken = refreshToken ?? "";
        Profile = string.IsNullOrWhiteSpace(profile)
            ? kind switch
            {
                NetdiskProviderKind.Quark => "quark",
                NetdiskProviderKind.Pan123 => "pan123",
                NetdiskProviderKind.Baidu => "baidu",
                _ => ""
            }
            : profile;
    }

    public override string ToString() => FileName;
}

public sealed class NetdiskAccountInfo
{
    public NetdiskProviderKind Kind { get; set; }
    public string UserId { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string VipLabel { get; set; } = "普通用户";
    public bool IsVip { get; set; }
    public long UsedBytes { get; set; }
    public long CapacityBytes { get; set; }
    public string VipUrl { get; set; } = "";

    public long RemainingBytes => CapacityBytes > UsedBytes ? CapacityBytes - UsedBytes : 0L;

    public override string ToString() => $"{Kind}:{Nickname}";
}

public sealed class NetdiskException : InvalidOperationException
{
    public NetdiskProviderKind Kind { get; }
    public NetdiskErrorKind ErrorKind { get; }
    public int ErrorCode { get; }
    public bool SavedToDrive { get; }
    public string? MemberHint { get; }
    public string? VipUrl { get; }

    public NetdiskException(
        NetdiskProviderKind kind,
        NetdiskErrorKind errorKind,
        string message,
        int errorCode = 0,
        bool savedToDrive = false,
        string? memberHint = null,
        string? vipUrl = null,
        Exception? innerException = null) : base(message, innerException)
    {
        Kind = kind;
        ErrorKind = errorKind;
        ErrorCode = errorCode;
        SavedToDrive = savedToDrive;
        MemberHint = memberHint;
        VipUrl = vipUrl;
    }
}
