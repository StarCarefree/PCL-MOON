using PCL.Core.Minecraft.Java;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.CrossPlatform;

public enum MacOsJdkVendor
{
    AzulZulu,
    EclipseAdoptium
}

public sealed record MacOsJdkDownloadCandidate(
    MacOsJdkVendor Vendor,
    string Name,
    Version? Version,
    McArchType Architecture,
    string ArchiveType,
    string DownloadUrl,
    string Sha256,
    long Size,
    string? PackageId = null);

public sealed record MacOsExtractedJdkLayout(
    string JdkHomeDirectory,
    string JavaBinaryPath,
    bool IsBundleLayout);

public static class MacOsJdkDownloadPlanner
{
    public static string BuildZuluListUrl(JavaDownloadRequest request, McArchType arch = McArchType.Arm64)
    {
        ArgumentNullException.ThrowIfNull(request);
        return BuildZuluListUrl(request.MajorVersion, arch);
    }

    public static string BuildZuluListUrl(int majorVersion, McArchType arch)
    {
        var zuluArch = arch switch
        {
            McArchType.Arm64 => "arm",
            McArchType.X64 => "x86",
            _ => throw new ArgumentOutOfRangeException(nameof(arch), arch, "macOS JDK only supports arm64 or x64.")
        };

        return $"https://api.azul.com/metadata/v1/zulu/packages/?java_version={majorVersion}" +
               $"&os=macos&arch={zuluArch}&hw_bitness=64" +
               "&java_package_type=jdk&javafx_bundled=false&crac_supported=false" +
               "&release_status=ga&availability_types=CA&latest=true&page_size=100";
    }

    public static string BuildAdoptiumReleasesUrl(JavaDownloadRequest request, McArchType arch = McArchType.Arm64)
    {
        ArgumentNullException.ThrowIfNull(request);
        return BuildAdoptiumReleasesUrl(request.MajorVersion, arch);
    }

    public static string BuildAdoptiumReleasesUrl(int majorVersion, McArchType arch)
    {
        var adoptiumArch = MapAdoptiumArch(arch);
        return $"https://api.adoptium.net/v3/assets/feature_releases/{majorVersion}/ga" +
               $"?architecture={adoptiumArch}&image_type=jdk&os=mac&page_size=20&project=jdk&vendor=eclipse";
    }

    public static string BuildAdoptiumLatestBinaryUrl(int majorVersion, McArchType arch)
    {
        var adoptiumArch = MapAdoptiumArch(arch);
        return $"https://api.adoptium.net/v3/binary/latest/{majorVersion}/ga/mac/{adoptiumArch}/jdk/hotspot/normal/eclipse";
    }

    public static IReadOnlyList<MacOsJdkDownloadCandidate> FilterAndRankCandidates(
        IEnumerable<MacOsJdkDownloadCandidate> candidates,
        bool excludeInstallers = true)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var filtered = excludeInstallers
            ? candidates.Where(static c => IsExtractableArchive(c.ArchiveType, c.Name))
            : candidates;

        return filtered
            .OrderByDescending(static c => c.Version ?? new Version(0, 0))
            .ThenBy(static c => GetArchivePriority(c.ArchiveType, c.Name))
            .ThenBy(static c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<MacOsJdkDownloadCandidate> SelectZuluCandidates(
        JsonArray packages,
        int majorVersion,
        McArchType arch,
        bool excludeInstallers = true) =>
        SelectZuluCandidates(packages, new JavaDownloadRequest(majorVersion, Is64Bit: true), arch, excludeInstallers);

    public static IReadOnlyList<MacOsJdkDownloadCandidate> SelectZuluCandidates(
        JsonArray packages,
        JavaDownloadRequest request,
        McArchType arch,
        bool excludeInstallers = true)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(request);

        var expectedArchTag = arch switch
        {
            McArchType.Arm64 => "aarch64",
            McArchType.X64 => "x64",
            _ => throw new ArgumentOutOfRangeException(nameof(arch), arch, "macOS JDK only supports arm64 or x64.")
        };

        var expectedZuluArch = arch == McArchType.Arm64 ? "arm" : "x86";
        var namePattern = @"^zulu[\d.]+-ca-jdk[\d.]+-macosx_" + expectedArchTag + @"\.(tar\.gz|zip|dmg|pkg)$";
        var candidates = new List<MacOsJdkDownloadCandidate>();

        foreach (var item in packages.OfType<JsonObject>())
        {
            var name = TryGetString(item["name"]) ?? string.Empty;
            if (!Regex.IsMatch(name, namePattern, RegexOptions.IgnoreCase))
                continue;

            var os = TryGetString(item["os"]);
            if (os is not null && !os.Equals("macos", StringComparison.OrdinalIgnoreCase))
                continue;

            var itemArch = TryGetString(item["arch"]);
            if (itemArch is not null && !itemArch.Equals(expectedZuluArch, StringComparison.OrdinalIgnoreCase))
                continue;

            if (item["hw_bitness"] is JsonNode bitnessNode && bitnessNode.GetValueKind() == JsonValueKind.Number &&
                bitnessNode.GetValue<int>() != 64)
                continue;

            if (item["javafx_bundled"] is JsonNode fxNode && fxNode.GetValueKind() is JsonValueKind.True or JsonValueKind.False &&
                fxNode.GetValue<bool>())
                continue;

            if (item["crac_supported"] is JsonNode cracNode && cracNode.GetValueKind() is JsonValueKind.True or JsonValueKind.False &&
                cracNode.GetValue<bool>())
                continue;

            var version = ReadZuluVersion(item["java_version"]);
            if (version is null || !request.Accepts(version))
                continue;

            var url = TryGetString(item["download_url"]) ?? string.Empty;
            if (!IsTrustedHttpsUrl(url, "cdn.azul.com"))
                continue;

            var archiveType = InferArchiveType(TryGetString(item["archive_type"]), name);
            var sha256 = TryReadSha256(TryGetString(item["sha256_hash"])) ?? string.Empty;
            var size = item["size"] is JsonNode sizeNode && sizeNode.GetValueKind() == JsonValueKind.Number
                ? sizeNode.GetValue<long>()
                : 0L;
            var packageId = TryGetString(item["package_uuid"]);

            candidates.Add(new MacOsJdkDownloadCandidate(
                MacOsJdkVendor.AzulZulu,
                name,
                version,
                arch,
                archiveType,
                url,
                sha256,
                size,
                packageId));
        }

        return FilterAndRankCandidates(candidates, excludeInstallers);
    }

    public static IReadOnlyList<MacOsJdkDownloadCandidate> SelectAdoptiumCandidates(
        JsonArray releases,
        int majorVersion,
        McArchType arch,
        bool excludeInstallers = true) =>
        SelectAdoptiumCandidates(releases, new JavaDownloadRequest(majorVersion, Is64Bit: true), arch, excludeInstallers);

    public static IReadOnlyList<MacOsJdkDownloadCandidate> SelectAdoptiumCandidates(
        JsonArray releases,
        JavaDownloadRequest request,
        McArchType arch,
        bool excludeInstallers = true)
    {
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(request);

        var expectedArch = MapAdoptiumArch(arch);
        var candidates = new List<MacOsJdkDownloadCandidate>();

        foreach (var release in releases.OfType<JsonObject>())
        {
            var version = ReadAdoptiumVersion(release["version_data"] as JsonObject);
            if (version is null || !request.Accepts(version))
                continue;

            if (release["binaries"] is not JsonArray binaries)
                continue;

            foreach (var binary in binaries.OfType<JsonObject>())
            {
                if (!string.Equals(TryGetString(binary["os"]), "mac", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(TryGetString(binary["architecture"]), expectedArch, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(TryGetString(binary["image_type"]), "jdk", StringComparison.OrdinalIgnoreCase))
                    continue;

                AddAdoptiumAsset(binary["package"] as JsonObject, version, arch, candidates);
                AddAdoptiumAsset(binary["installer"] as JsonObject, version, arch, candidates);
            }
        }

        return FilterAndRankCandidates(candidates, excludeInstallers);
    }

    public static MacOsExtractedJdkLayout? FindExtractedJdkLayout(string extractedRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(extractedRootDirectory) || !Directory.Exists(extractedRootDirectory))
            return null;

        // macOS JDK 压缩包常见为 <root>/<top>.jdk/Contents/Home/bin/java，也可能是 <root>/<top>/bin/java。
        var bundleJava = Path.Combine(extractedRootDirectory, "Contents", "Home", "bin", "java");
        if (File.Exists(bundleJava))
            return new MacOsExtractedJdkLayout(
                Path.GetFullPath(Path.Combine(extractedRootDirectory, "Contents", "Home")),
                Path.GetFullPath(bundleJava),
                IsBundleLayout: true);

        var directJava = Path.Combine(extractedRootDirectory, "bin", "java");
        if (File.Exists(directJava))
            return new MacOsExtractedJdkLayout(
                Path.GetFullPath(extractedRootDirectory),
                Path.GetFullPath(directJava),
                IsBundleLayout: false);

        foreach (var topDir in SafeEnumerateDirectories(extractedRootDirectory))
        {
            var nestedBundleJava = Path.Combine(topDir, "Contents", "Home", "bin", "java");
            if (File.Exists(nestedBundleJava))
                return new MacOsExtractedJdkLayout(
                    Path.GetFullPath(Path.Combine(topDir, "Contents", "Home")),
                    Path.GetFullPath(nestedBundleJava),
                    IsBundleLayout: true);
        }

        foreach (var topDir in SafeEnumerateDirectories(extractedRootDirectory))
        {
            var nestedDirectJava = Path.Combine(topDir, "bin", "java");
            if (File.Exists(nestedDirectJava))
                return new MacOsExtractedJdkLayout(
                    Path.GetFullPath(topDir),
                    Path.GetFullPath(nestedDirectJava),
                    IsBundleLayout: false);

            foreach (var subDir in SafeEnumerateDirectories(topDir))
            {
                var deepBundleJava = Path.Combine(subDir, "Contents", "Home", "bin", "java");
                if (File.Exists(deepBundleJava))
                    return new MacOsExtractedJdkLayout(
                        Path.GetFullPath(Path.Combine(subDir, "Contents", "Home")),
                        Path.GetFullPath(deepBundleJava),
                        IsBundleLayout: true);
            }
        }

        return null;
    }

    private static void AddAdoptiumAsset(
        JsonObject? assetObj,
        Version version,
        McArchType arch,
        List<MacOsJdkDownloadCandidate> candidates)
    {
        if (assetObj is null)
            return;

        var name = TryGetString(assetObj["name"]) ?? string.Empty;
        var url = TryGetString(assetObj["link"]) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name) || !IsTrustedAdoptiumUrl(url))
            return;

        var archiveType = InferArchiveType(null, name);
        var sha256 = TryReadSha256(TryGetString(assetObj["checksum"])) ?? string.Empty;
        var size = assetObj["size"] is JsonNode sizeNode && sizeNode.GetValueKind() == JsonValueKind.Number
            ? sizeNode.GetValue<long>()
            : 0L;

        candidates.Add(new MacOsJdkDownloadCandidate(
            MacOsJdkVendor.EclipseAdoptium,
            name,
            version,
            arch,
            archiveType,
            url,
            sha256,
            size));
    }

    private static string MapAdoptiumArch(McArchType arch) => arch switch
    {
        McArchType.Arm64 => "aarch64",
        McArchType.X64 => "x64",
        _ => throw new ArgumentOutOfRangeException(nameof(arch), arch, "macOS JDK only supports arm64 or x64.")
    };

    private static bool IsExtractableArchive(string archiveType, string fileName) =>
        GetArchivePriority(archiveType, fileName) <= 1;

    private static int GetArchivePriority(string archiveType, string fileName)
    {
        var ext = InferArchiveType(archiveType, fileName);
        return ext switch
        {
            "tar.gz" or "tgz" => 0,
            "zip" => 1,
            "dmg" => 2,
            "pkg" => 3,
            _ => 4
        };
    }

    private static string InferArchiveType(string? archiveType, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(archiveType))
            return archiveType.Trim().TrimStart('.').ToLowerInvariant();

        if (fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) return "tar.gz";
        if (fileName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) return "tgz";
        if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return "zip";
        if (fileName.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase)) return "dmg";
        if (fileName.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)) return "pkg";
        return string.Empty;
    }

    private static Version? ReadZuluVersion(JsonNode? node)
    {
        if (node is not JsonArray { Count: >= 3 } parts)
            return null;

        var values = new int[Math.Min(parts.Count, 4)];
        for (var i = 0; i < values.Length; i++)
        {
            if (parts[i] is not JsonNode part || part.GetValueKind() != JsonValueKind.Number)
                return null;
            var val = part.GetValue<int>();
            if (val < 0) return null;
            values[i] = val;
        }

        return values.Length > 3
            ? new Version(values[0], values[1], values[2], values[3])
            : new Version(values[0], values[1], values[2]);
    }

    private static Version? ReadAdoptiumVersion(JsonObject? versionData)
    {
        if (versionData is null)
            return null;

        if (versionData["major"] is not JsonNode majorNode || majorNode.GetValueKind() != JsonValueKind.Number)
            return null;

        var major = majorNode.GetValue<int>();
        var minor = versionData["minor"] is JsonNode minorNode && minorNode.GetValueKind() == JsonValueKind.Number
            ? minorNode.GetValue<int>()
            : 0;
        var security = versionData["security"] is JsonNode secNode && secNode.GetValueKind() == JsonValueKind.Number
            ? secNode.GetValue<int>()
            : 0;

        return major > 0 && minor >= 0 && security >= 0
            ? new Version(major, minor, security)
            : null;
    }

    private static bool IsTrustedHttpsUrl(string url, string expectedHost) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals(expectedHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsTrustedAdoptiumUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("api.adoptium.net", StringComparison.OrdinalIgnoreCase));

    private static string? TryReadSha256(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var match = Regex.Match(text.Trim(), @"\A([a-fA-F0-9]{64})(?:\s|\z)");
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try { return Directory.GetDirectories(path); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return []; }
    }

    private static string? TryGetString(JsonNode? node) =>
        node is not null && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;
}
