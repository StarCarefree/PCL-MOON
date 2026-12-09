using PCL.Core.Minecraft.Java;
using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public sealed record McJdkInstallProgress(
    string Stage,
    long BytesReceived,
    long TotalBytes)
{
    public double Ratio => TotalBytes <= 0 ? 0d : Math.Clamp((double)BytesReceived / TotalBytes, 0d, 1d);
}

public sealed record McJdkInstallResult(
    string InstallDirectory,
    string JdkHomeDirectory,
    string JavaBinaryPath,
    bool IsBundleLayout,
    MacOsJdkDownloadCandidate Candidate);

public sealed class McJdkInstallService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public McJdkInstallService(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public async Task<IReadOnlyList<MacOsJdkDownloadCandidate>> FetchAvailablePackagesAsync(
        int majorVersion,
        McArchType arch = McArchType.Arm64,
        MacOsJdkVendor? vendor = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<MacOsJdkDownloadCandidate>();
        var request = new JavaDownloadRequest(majorVersion, Is64Bit: true);

        if (vendor is null or MacOsJdkVendor.AzulZulu)
        {
            var zuluUrl = MacOsJdkDownloadPlanner.BuildZuluListUrl(request, arch);
            var zuluText = await _httpClient.GetStringAsync(zuluUrl, cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(zuluText) is JsonArray zuluArray)
                results.AddRange(MacOsJdkDownloadPlanner.SelectZuluCandidates(zuluArray, request, arch));
        }

        if (vendor is null or MacOsJdkVendor.EclipseAdoptium)
        {
            var adoptiumUrl = MacOsJdkDownloadPlanner.BuildAdoptiumReleasesUrl(request, arch);
            var adoptiumText = await _httpClient.GetStringAsync(adoptiumUrl, cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(adoptiumText) is JsonArray adoptiumArray)
                results.AddRange(MacOsJdkDownloadPlanner.SelectAdoptiumCandidates(adoptiumArray, request, arch));
        }

        return MacOsJdkDownloadPlanner.FilterAndRankCandidates(results);
    }

    public async Task<McJdkInstallResult> InstallAsync(
        MacOsJdkDownloadCandidate candidate,
        string installBaseDirectory,
        IProgress<McJdkInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(installBaseDirectory);

        Directory.CreateDirectory(installBaseDirectory);
        var stagingRoot = Path.Combine(installBaseDirectory, ".tmp-jdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);

        try
        {
            var isTarGz = candidate.ArchiveType is "tar.gz" or "tgz" ||
                          candidate.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                          candidate.Name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
            var archivePath = Path.Combine(stagingRoot, isTarGz ? "jdk.tar.gz" : "jdk.zip");

            progress?.Report(new McJdkInstallProgress("Downloading", 0, Math.Max(candidate.Size, 0)));
            await DownloadWithProgressAsync(candidate.DownloadUrl, archivePath, candidate.Size, progress, cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(candidate.Sha256) && !VerifySha256(archivePath, candidate.Sha256))
                throw new InvalidDataException($"JDK SHA-256 checksum mismatch for {candidate.Name}.");

            progress?.Report(new McJdkInstallProgress("Extracting", 0, 1));
            var extractDir = Path.Combine(stagingRoot, "extracted");
            if (isTarGz)
                ExtractTarGzSafely(archivePath, extractDir, cancellationToken);
            else
                ExtractZipSafely(archivePath, extractDir, cancellationToken);

            var layout = MacOsJdkDownloadPlanner.FindExtractedJdkLayout(extractDir)
                         ?? throw new InvalidDataException($"Unable to locate Java binary in extracted JDK {candidate.Name}.");

            var folderName = BuildInstallFolderName(candidate);
            var targetDir = Path.Combine(installBaseDirectory, folderName);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);

            var topEntries = Directory.GetDirectories(extractDir);
            var sourceRoot = topEntries.Length == 1 && Directory.GetFiles(extractDir).Length == 0
                ? topEntries[0]
                : extractDir;

            Directory.Move(sourceRoot, targetDir);

            var finalLayout = MacOsJdkDownloadPlanner.FindExtractedJdkLayout(targetDir)
                              ?? throw new InvalidDataException("Relocated JDK layout is invalid.");

            progress?.Report(new McJdkInstallProgress("Completed", 1, 1));
            return new McJdkInstallResult(
                targetDir,
                finalLayout.JdkHomeDirectory,
                finalLayout.JavaBinaryPath,
                finalLayout.IsBundleLayout,
                candidate);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingRoot))
                    Directory.Delete(stagingRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    public static bool VerifySha256(string filePath, string expectedSha256)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedSha256))
            return false;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash).Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static void ExtractZipSafely(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        Directory.CreateDirectory(destinationDirectory);
        var destRoot = Path.GetFullPath(destinationDirectory);
        var destPrefix = destRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var targetPath = ResolveSafePath(destRoot, destPrefix, entry.FullName, comparison);
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using (var source = entry.Open())
            using (var dest = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(dest);
            }

            if (!OperatingSystem.IsWindows())
                ApplyPosixZipMode(targetPath, entry.FullName, entry.ExternalAttributes);
        }
    }

    public static void ExtractTarGzSafely(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        Directory.CreateDirectory(destinationDirectory);
        var destRoot = Path.GetFullPath(destinationDirectory);
        var destPrefix = destRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gzip = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);

        while (reader.GetNextEntry() is { } entry)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                continue;

            var targetPath = ResolveSafePath(destRoot, destPrefix, entry.Name, comparison);

            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                ValidateLinkTarget(destRoot, destPrefix, parentDir ?? destRoot, entry.LinkName, entry.EntryType == TarEntryType.SymbolicLink, comparison);
                if (entry.EntryType == TarEntryType.SymbolicLink)
                {
                    try
                    {
                        if (File.Exists(targetPath)) File.Delete(targetPath);
                        File.CreateSymbolicLink(targetPath, entry.LinkName);
                    }
                    catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
                    {
                        // Windows 未开开发者模式时无权建符号链接；安全边界已校验，单测解压可跳过链接本身。
                    }
                }
                continue;
            }

            if (entry.DataStream is not null)
            {
                using var dest = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                entry.DataStream.CopyTo(dest);
            }
            else
            {
                File.WriteAllBytes(targetPath, []);
            }

            if (!OperatingSystem.IsWindows())
                ApplyPosixTarMode(targetPath, entry.Name, entry.Mode);
        }
    }

    private async Task DownloadWithProgressAsync(
        string url,
        string destinationPath,
        long expectedSize,
        IProgress<McJdkInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? expectedSize;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var dest = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);

        var buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await dest.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            progress?.Report(new McJdkInstallProgress("Downloading", received, totalBytes));
        }
    }

    private static string ResolveSafePath(string destRoot, string destPrefix, string entryName, StringComparison comparison)
    {
        var normalized = entryName.Replace('\\', '/').TrimStart('/');
        if (Path.IsPathRooted(entryName) || entryName.StartsWith('/') || entryName.StartsWith('\\') ||
            (entryName.Length >= 2 && entryName[1] == ':'))
            throw new InvalidDataException($"Archive entry uses a rooted path: {entryName}");

        var fullPath = Path.GetFullPath(Path.Combine(destRoot, normalized));
        if (!fullPath.StartsWith(destPrefix, comparison) && !string.Equals(fullPath, destRoot, comparison))
            throw new InvalidDataException($"Archive entry escapes destination directory: {entryName}");

        return fullPath;
    }

    private static void ValidateLinkTarget(
        string destRoot,
        string destPrefix,
        string linkParentDir,
        string linkTarget,
        bool isSymlink,
        StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(linkTarget) ||
            Path.IsPathRooted(linkTarget) ||
            linkTarget.StartsWith('/') ||
            linkTarget.StartsWith('\\') ||
            (linkTarget.Length >= 2 && linkTarget[1] == ':'))
        {
            throw new InvalidDataException($"Archive link escapes destination directory: {linkTarget}");
        }

        var baseDir = isSymlink ? linkParentDir : destRoot;
        var resolvedTarget = Path.GetFullPath(Path.Combine(baseDir, linkTarget));
        if (!resolvedTarget.StartsWith(destPrefix, comparison) && !string.Equals(resolvedTarget, destRoot, comparison))
            throw new InvalidDataException($"Archive link escapes destination directory: {linkTarget}");
    }

    private static void ApplyPosixZipMode(string targetPath, string entryName, int externalAttributes)
    {
        if (OperatingSystem.IsWindows())
            return;

        var posixPerm = (externalAttributes >> 16) & 0x1FF;
        var shouldExecute = (posixPerm & 0b001_000_000) != 0 || IsLikelyExecutablePath(entryName);
        if (!shouldExecute)
            return;

        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                   UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                   UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(targetPath, mode);
    }

    private static void ApplyPosixTarMode(string targetPath, string entryName, UnixFileMode tarMode)
    {
        if (OperatingSystem.IsWindows())
            return;

        var effective = tarMode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                   UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                   UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        if ((effective & UnixFileMode.UserExecute) == 0 && IsLikelyExecutablePath(entryName))
            effective |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        effective |= UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(targetPath, effective);
    }

    private static bool IsLikelyExecutablePath(string entryName)
    {
        var normalized = entryName.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("/jspawnhelper", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildInstallFolderName(MacOsJdkDownloadCandidate candidate)
    {
        var vendorTag = candidate.Vendor == MacOsJdkVendor.AzulZulu ? "zulu" : "temurin";
        var ver = candidate.Version?.ToString() ?? "unknown";
        var arch = candidate.Architecture == McArchType.Arm64 ? "arm64" : "x64";
        var hashSuffix = candidate.Sha256.Length >= 8 ? "-" + candidate.Sha256[..8] : string.Empty;
        return $"{vendorTag}-{ver}-macos-{arch}{hashSuffix}";
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
