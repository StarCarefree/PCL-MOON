using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public sealed record McManifestVersionEntry(
    string Id,
    string Type,
    string Url,
    DateTimeOffset Time,
    DateTimeOffset ReleaseTime,
    string? Sha1);

public sealed record McDownloadProgress(
    string Stage,
    int CompletedCount,
    int TotalCount,
    string CurrentItem)
{
    public double Ratio => TotalCount <= 0 ? 0d : Math.Clamp((double)CompletedCount / TotalCount, 0d, 1d);
}

public sealed class McVersionDownloadOptions
{
    public bool DownloadClientJar { get; init; } = true;
    public bool DownloadLibraries { get; init; } = true;
    public bool ExtractNatives { get; init; } = true;
    public bool DownloadAssets { get; init; } = true;
    public int MaxConcurrency { get; init; } = 6;
    public string? NativesDirectory { get; init; }
}

public sealed record McVersionDownloadResult(
    string VersionId,
    string VersionJsonPath,
    string ClientJarPath,
    string NativesDirectory,
    McNativeLibraryResolutionResult LibraryResolution,
    int DownloadedFilesCount,
    int SkippedFilesCount);

public sealed class McVersionDownloadService : IDisposable
{
    public const string OfficialManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    public const string BmclApiManifestUrl = "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public McVersionDownloadService(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public static string GetManifestUrl(McDownloadMirror mirror) =>
        mirror == McDownloadMirror.BmclApi ? BmclApiManifestUrl : OfficialManifestUrl;

    public static string RewriteUrlForMirror(string url, McDownloadMirror mirror)
    {
        if (mirror != McDownloadMirror.BmclApi || string.IsNullOrWhiteSpace(url))
            return url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var host = uri.Host.ToLowerInvariant();
        if (host is "piston-meta.mojang.com" or "launchermeta.mojang.com" or "launcher.mojang.com" or "piston-data.mojang.com")
            return $"https://bmclapi2.bangbang93.com{uri.PathAndQuery}";

        if (host == "libraries.minecraft.net")
            return $"https://bmclapi2.bangbang93.com/maven{uri.PathAndQuery}";

        if (host == "resources.download.minecraft.net")
            return $"https://bmclapi2.bangbang93.com/assets{uri.PathAndQuery}";

        return url;
    }

    public async Task<IReadOnlyList<McManifestVersionEntry>> GetVersionManifestAsync(
        McDownloadMirror mirror = McDownloadMirror.Official,
        CancellationToken cancellationToken = default)
    {
        var jsonText = await _httpClient.GetStringAsync(GetManifestUrl(mirror), cancellationToken).ConfigureAwait(false);
        var root = JsonNode.Parse(jsonText) as JsonObject
                   ?? throw new InvalidDataException("Invalid version manifest JSON.");

        if (root["versions"] is not JsonArray versionsArray)
            return [];

        var entries = new List<McManifestVersionEntry>(versionsArray.Count);
        foreach (var node in versionsArray.OfType<JsonObject>())
        {
            var id = TryGetString(node["id"]);
            var type = TryGetString(node["type"]) ?? "unknown";
            var url = TryGetString(node["url"]);
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url))
                continue;

            var time = DateTimeOffset.TryParse(TryGetString(node["time"]), out var t) ? t : DateTimeOffset.MinValue;
            var releaseTime = DateTimeOffset.TryParse(TryGetString(node["releaseTime"]), out var rt) ? rt : DateTimeOffset.MinValue;
            var sha1 = TryGetString(node["sha1"]);

            entries.Add(new McManifestVersionEntry(id, type, url, time, releaseTime, sha1));
        }

        return entries;
    }

    public async Task<McVersionDownloadResult> DownloadVersionAsync(
        string versionId,
        string minecraftDirectory,
        McPlatformTarget? target = null,
        McDownloadMirror mirror = McDownloadMirror.Official,
        McVersionDownloadOptions? options = null,
        IProgress<McDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        var manifest = await GetVersionManifestAsync(mirror, cancellationToken).ConfigureAwait(false);
        var entry = manifest.FirstOrDefault(v => string.Equals(v.Id, versionId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException($"Version '{versionId}' not found in manifest.");

        return await DownloadVersionAsync(entry, minecraftDirectory, target, mirror, options, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<McVersionDownloadResult> DownloadVersionAsync(
        McManifestVersionEntry entry,
        string minecraftDirectory,
        McPlatformTarget? target = null,
        McDownloadMirror mirror = McDownloadMirror.Official,
        McVersionDownloadOptions? options = null,
        IProgress<McDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftDirectory);

        options ??= new McVersionDownloadOptions();
        var effectiveTarget = target ?? McPlatformTarget.Current();
        var versionDir = Path.Combine(minecraftDirectory, "versions", entry.Id);
        var librariesDir = Path.Combine(minecraftDirectory, "libraries");
        var assetsDir = Path.Combine(minecraftDirectory, "assets");
        var nativesDir = !string.IsNullOrWhiteSpace(options.NativesDirectory)
            ? options.NativesDirectory
            : Path.Combine(versionDir, $"natives-{effectiveTarget.OsName}-{effectiveTarget.ArchName}");
        Directory.CreateDirectory(versionDir);

        var downloaded = 0;
        var skipped = 0;

        progress?.Report(new McDownloadProgress("Metadata", 0, 1, $"{entry.Id}.json"));
        var versionJsonPath = Path.Combine(versionDir, $"{entry.Id}.json");
        var jsonUrl = RewriteUrlForMirror(entry.Url, mirror);
        var jsonChanged = await DownloadFileWithSha1Async(jsonUrl, versionJsonPath, entry.Sha1, cancellationToken)
            .ConfigureAwait(false);
        if (jsonChanged) downloaded++;
        else skipped++;

        var versionJson = JsonNode.Parse(await File.ReadAllTextAsync(versionJsonPath, cancellationToken).ConfigureAwait(false)) as JsonObject
                          ?? throw new InvalidDataException($"Invalid version JSON for {entry.Id}.");

        var resolution = McNativeLibraryResolver.Resolve(versionJson, effectiveTarget, librariesDir);
        var clientJarPath = Path.Combine(versionDir, $"{entry.Id}.jar");

        var downloadItems = new List<(string Url, string Path, string? Sha1, string Label)>();
        if (options.DownloadClientJar && versionJson["downloads"]?["client"] is JsonObject clientObj)
        {
            var clientUrl = TryGetString(clientObj["url"]);
            if (!string.IsNullOrWhiteSpace(clientUrl))
                downloadItems.Add((RewriteUrlForMirror(clientUrl, mirror), clientJarPath, TryGetString(clientObj["sha1"]), $"{entry.Id}.jar"));
        }

        if (options.DownloadLibraries)
        {
            foreach (var lib in resolution.Libraries)
            {
                if (lib.IsLocal || string.IsNullOrWhiteSpace(lib.Url))
                    continue;
                downloadItems.Add((RewriteUrlForMirror(lib.Url, mirror), lib.LocalPath, lib.Sha1, lib.OriginalName));
            }
        }

        if (options.DownloadAssets && versionJson["assetIndex"] is JsonObject assetIndexObj)
        {
            var indexId = TryGetString(assetIndexObj["id"]);
            var indexUrl = TryGetString(assetIndexObj["url"]);
            if (!string.IsNullOrWhiteSpace(indexId) && !string.IsNullOrWhiteSpace(indexUrl))
            {
                var indexPath = Path.Combine(assetsDir, "indexes", $"{indexId}.json");
                var indexChanged = await DownloadFileWithSha1Async(
                        RewriteUrlForMirror(indexUrl, mirror), indexPath, TryGetString(assetIndexObj["sha1"]), cancellationToken)
                    .ConfigureAwait(false);
                if (indexChanged) downloaded++;
                else skipped++;

                var indexJson = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, cancellationToken).ConfigureAwait(false)) as JsonObject;
                if (indexJson?["objects"] is JsonObject objectsObj)
                {
                    foreach (var (assetName, assetNode) in objectsObj)
                    {
                        if (assetNode is not JsonObject assetMeta)
                            continue;
                        var hash = TryGetString(assetMeta["hash"]);
                        if (string.IsNullOrWhiteSpace(hash) || hash.Length < 2)
                            continue;
                        var prefix = hash[..2];
                        var objectPath = Path.Combine(assetsDir, "objects", prefix, hash);
                        var objectUrl = RewriteUrlForMirror($"https://resources.download.minecraft.net/{prefix}/{hash}", mirror);
                        downloadItems.Add((objectUrl, objectPath, hash, assetName));
                    }
                }
            }
        }

        var totalCount = downloadItems.Count;
        var completedCount = 0;
        var maxConcurrency = Math.Clamp(options.MaxConcurrency, 1, 16);
        using var semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        var tasks = downloadItems.Select(async item =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var wasDownloaded = await DownloadFileWithSha1Async(item.Url, item.Path, item.Sha1, cancellationToken)
                    .ConfigureAwait(false);
                if (wasDownloaded) Interlocked.Increment(ref downloaded);
                else Interlocked.Increment(ref skipped);

                var done = Interlocked.Increment(ref completedCount);
                progress?.Report(new McDownloadProgress("Downloading", done, totalCount, item.Label));
            }
            finally
            {
                semaphore.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (options.ExtractNatives && resolution.NativeLibraries.Count > 0)
        {
            Directory.CreateDirectory(nativesDir);
            var nativeIndex = 0;
            foreach (var nativeLib in resolution.NativeLibraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nativeIndex++;
                progress?.Report(new McDownloadProgress("ExtractingNatives", nativeIndex, resolution.NativeLibraries.Count, nativeLib.OriginalName));
                if (File.Exists(nativeLib.LocalPath))
                    ExtractNativeArchiveSafely(nativeLib.LocalPath, nativesDir, nativeLib.ExtractExcludes, cancellationToken);
            }
        }

        return new McVersionDownloadResult(
            entry.Id,
            versionJsonPath,
            clientJarPath,
            nativesDir,
            resolution,
            downloaded,
            skipped);
    }

    public async Task<bool> DownloadFileWithSha1Async(
        string url,
        string destinationPath,
        string? expectedSha1,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        if (File.Exists(destinationPath) &&
            !string.IsNullOrWhiteSpace(expectedSha1) &&
            VerifySha1(destinationPath, expectedSha1))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                       .ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var dest = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(dest, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(expectedSha1) && !VerifySha1(tempPath, expectedSha1))
                throw new InvalidDataException($"SHA-1 mismatch for downloaded file: {destinationPath}");

            File.Move(tempPath, destinationPath, overwrite: true);
            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
        }
    }

    public static void ExtractNativeArchiveSafely(
        string archivePath,
        string destinationDirectory,
        IReadOnlyList<string>? excludes = null,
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

            var normalizedEntry = entry.FullName.Replace('\\', '/');
            if (IsExcluded(normalizedEntry, excludes))
                continue;

            var targetPath = Path.GetFullPath(Path.Combine(destRoot, entry.FullName));
            if (!targetPath.StartsWith(destPrefix, comparison))
                throw new InvalidDataException($"Native archive entry escapes destination directory: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using var source = entry.Open();
            using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(output);
        }
    }

    public static bool VerifySha1(string filePath, string expectedSha1)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedSha1))
            return false;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = SHA1.HashData(stream);
        return Convert.ToHexStringLower(hash).Equals(expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcluded(string normalizedEntry, IReadOnlyList<string>? excludes)
    {
        if (excludes is null || excludes.Count == 0)
            return false;

        foreach (var exclude in excludes)
        {
            if (string.IsNullOrWhiteSpace(exclude))
                continue;
            var normalizedExclude = exclude.Replace('\\', '/');
            if (normalizedEntry.StartsWith(normalizedExclude, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? TryGetString(JsonNode? node) =>
        node is not null && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
