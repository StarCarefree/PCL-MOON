using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCL.Core.Minecraft.CrossPlatform;

public sealed record McResolvedLibrary(
    string OriginalName,
    string ArtifactKey,
    string RelativePath,
    string LocalPath,
    string? Url,
    string? Sha1,
    long Size,
    bool IsNative,
    bool IsLocal,
    IReadOnlyList<string>? ExtractExcludes = null,
    string? Classifier = null);

public sealed record McNativeLibraryResolutionResult(
    IReadOnlyList<McResolvedLibrary> Libraries,
    IReadOnlyList<McResolvedLibrary> ClasspathLibraries,
    IReadOnlyList<McResolvedLibrary> NativeLibraries,
    McPlatformTarget EffectiveTarget,
    bool RequiresRosetta);

public static class McNativeLibraryResolver
{
    public static McNativeLibraryResolutionResult Resolve(
        JsonObject versionJson,
        McPlatformTarget target,
        string librariesDirectory = "libraries",
        IReadOnlyDictionary<string, bool>? features = null,
        bool allowRosettaFallback = true)
    {
        ArgumentNullException.ThrowIfNull(versionJson);
        ArgumentNullException.ThrowIfNull(target);

        if (versionJson["libraries"] is not JsonArray librariesArray)
        {
            return new McNativeLibraryResolutionResult([], [], [], target, false);
        }

        return ResolveFromLibraries(librariesArray, target, librariesDirectory, features, allowRosettaFallback);
    }

    public static McNativeLibraryResolutionResult ResolveFromLibraries(
        JsonArray librariesArray,
        McPlatformTarget target,
        string librariesDirectory = "libraries",
        IReadOnlyDictionary<string, bool>? features = null,
        bool allowRosettaFallback = true)
    {
        ArgumentNullException.ThrowIfNull(librariesArray);
        ArgumentNullException.ThrowIfNull(target);

        var primary = ResolveInternal(librariesArray, target, librariesDirectory, features);
        var effectiveTarget = target;
        var requiresRosetta = false;

        if (allowRosettaFallback && target.IsAppleSilicon && !HasArm64NativeSupport(primary, librariesArray))
        {
            var rosettaTarget = target.AsRosettaX64();
            var rosetta = ResolveInternal(librariesArray, rosettaTarget, librariesDirectory, features);
            if (rosetta.Any(static lib => lib.IsNative))
            {
                primary = rosetta;
                effectiveTarget = rosettaTarget;
                requiresRosetta = true;
            }
        }

        var classpath = primary.Where(static lib => !lib.IsNative).ToArray();
        var natives = primary.Where(static lib => lib.IsNative).ToArray();
        return new McNativeLibraryResolutionResult(primary, classpath, natives, effectiveTarget, requiresRosetta);
    }

    private static List<McResolvedLibrary> ResolveInternal(
        JsonArray librariesArray,
        McPlatformTarget target,
        string librariesDirectory,
        IReadOnlyDictionary<string, bool>? features)
    {
        var deduplicated = new Dictionary<string, McResolvedLibrary>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var node in librariesArray)
        {
            if (node is not JsonObject libObj)
                continue;

            if (!McRuleEvaluator.Evaluate(libObj["rules"], target, features))
                continue;

            var name = TryGetString(libObj["name"]);
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var rootUrl = TryGetString(libObj["url"]);
            var isLocal = string.Equals(TryGetString(libObj["hint"]), "local", StringComparison.OrdinalIgnoreCase);
            var excludes = ReadExtractExcludes(libObj["extract"] as JsonObject);
            var downloadsObj = libObj["downloads"] as JsonObject;
            var nativesObj = libObj["natives"] as JsonObject;
            var artifactObj = downloadsObj?["artifact"] as JsonObject;

            if (artifactObj is not null || nativesObj is null)
            {
                var entry = BuildArtifactEntry(name, artifactObj, rootUrl, isLocal, excludes, librariesDirectory, target);
                if (entry is not null)
                    Upsert(deduplicated, order, entry);
            }

            if (nativesObj is not null)
            {
                var nativeEntry = BuildLegacyNativeEntry(name, nativesObj, downloadsObj, rootUrl, isLocal, excludes, librariesDirectory, target);
                if (nativeEntry is not null)
                    Upsert(deduplicated, order, nativeEntry);
            }
        }

        var result = new List<McResolvedLibrary>(order.Count);
        foreach (var key in order)
            result.Add(deduplicated[key]);
        return result;
    }

    private static McResolvedLibrary? BuildArtifactEntry(
        string name,
        JsonObject? artifactObj,
        string? rootUrl,
        bool isLocal,
        IReadOnlyList<string>? excludes,
        string librariesDirectory,
        McPlatformTarget target)
    {
        var (group, artifact, version, coordClassifier, ext) = ParseMavenCoordinate(name);
        var explicitPath = TryGetString(artifactObj?["path"]);
        var relativePath = explicitPath is not null
            ? ValidateRelativeArtifactPath(explicitPath)
            : BuildMavenRelativePath(group, artifact, version, coordClassifier, ext);

        if (relativePath is null)
            return null;

        var url = TryGetString(artifactObj?["url"]);
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(rootUrl))
            url = rootUrl.TrimEnd('/') + "/" + relativePath;

        var classifier = coordClassifier ?? ExtractClassifierFromRelativePath(relativePath, artifact, version);
        var isNative = IsNativeClassifierOrPath(classifier, relativePath);
        var artifactKey = BuildArtifactKey(group, artifact, classifier, isNative);

        return new McResolvedLibrary(
            OriginalName: name,
            ArtifactKey: artifactKey,
            RelativePath: relativePath,
            LocalPath: CombineTargetPath(librariesDirectory, relativePath, target),
            Url: string.IsNullOrWhiteSpace(url) ? null : url,
            Sha1: TryGetString(artifactObj?["sha1"]),
            Size: TryGetInt64(artifactObj?["size"]),
            IsNative: isNative,
            IsLocal: isLocal,
            ExtractExcludes: isNative ? excludes : null,
            Classifier: classifier);
    }

    private static McResolvedLibrary? BuildLegacyNativeEntry(
        string name,
        JsonObject nativesObj,
        JsonObject? downloadsObj,
        string? rootUrl,
        bool isLocal,
        IReadOnlyList<string>? excludes,
        string librariesDirectory,
        McPlatformTarget target)
    {
        var classifierTemplate = target.Os switch
        {
            McOsType.Windows => TryGetString(nativesObj["windows"]),
            McOsType.Linux => TryGetString(nativesObj["linux"]),
            McOsType.Osx => TryGetString(nativesObj["osx"]) ?? TryGetString(nativesObj["macos"]),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(classifierTemplate))
            return null;

        var classifier = classifierTemplate.Replace("${arch}", target.Bitness, StringComparison.Ordinal);
        var classifiersObj = downloadsObj?["classifiers"] as JsonObject;
        var classifierObj = classifiersObj?[classifier] as JsonObject;

        var (group, artifact, version, _, ext) = ParseMavenCoordinate(name);
        var explicitPath = TryGetString(classifierObj?["path"]);
        var relativePath = explicitPath is not null
            ? ValidateRelativeArtifactPath(explicitPath)
            : BuildMavenRelativePath(group, artifact, version, classifier, ext);

        if (relativePath is null)
            return null;

        var url = TryGetString(classifierObj?["url"]);
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(rootUrl))
            url = rootUrl.TrimEnd('/') + "/" + relativePath;

        var artifactKey = BuildArtifactKey(group, artifact, classifier, isNative: true);

        return new McResolvedLibrary(
            OriginalName: name,
            ArtifactKey: artifactKey,
            RelativePath: relativePath,
            LocalPath: CombineTargetPath(librariesDirectory, relativePath, target),
            Url: string.IsNullOrWhiteSpace(url) ? null : url,
            Sha1: TryGetString(classifierObj?["sha1"]),
            Size: TryGetInt64(classifierObj?["size"]),
            IsNative: true,
            IsLocal: isLocal,
            ExtractExcludes: excludes,
            Classifier: classifier);
    }

    private static bool HasArm64NativeSupport(List<McResolvedLibrary> resolved, JsonArray librariesArray)
    {
        foreach (var lib in resolved)
        {
            if (!lib.IsNative) continue;
            if ((lib.Classifier?.Contains("arm64", StringComparison.OrdinalIgnoreCase) ?? false) ||
                (lib.Classifier?.Contains("aarch64", StringComparison.OrdinalIgnoreCase) ?? false) ||
                lib.OriginalName.Contains("arm64", StringComparison.OrdinalIgnoreCase) ||
                lib.RelativePath.Contains("arm64", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var node in librariesArray)
        {
            if (node is JsonObject libObj &&
                McRuleEvaluator.ContainsExplicitArchRule(libObj["rules"], McOsType.Osx, McArchType.Arm64) &&
                McRuleEvaluator.Evaluate(libObj["rules"], McPlatformTarget.MacOsArm64()))
            {
                return true;
            }
        }

        return false;
    }

    private static void Upsert(
        Dictionary<string, McResolvedLibrary> map,
        List<string> order,
        McResolvedLibrary entry)
    {
        var dedupKey = entry.ArtifactKey + "|" + (entry.IsNative ? "N" : "C");
        if (map.ContainsKey(dedupKey))
        {
            map[dedupKey] = entry;
            return;
        }

        map[dedupKey] = entry;
        order.Add(dedupKey);
    }

    private static (string Group, string Artifact, string Version, string? Classifier, string Ext) ParseMavenCoordinate(string coordinate)
    {
        var ext = "jar";
        var atIndex = coordinate.IndexOf('@');
        var core = coordinate;
        if (atIndex > 0)
        {
            ext = coordinate[(atIndex + 1)..];
            core = coordinate[..atIndex];
        }

        var parts = core.Split(':');
        var group = parts.Length > 0 ? parts[0] : string.Empty;
        var artifact = parts.Length > 1 ? parts[1] : string.Empty;
        var version = parts.Length > 2 ? parts[2] : string.Empty;
        var classifier = parts.Length > 3 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : null;
        return (group, artifact, version, classifier, ext);
    }

    private static string BuildMavenRelativePath(string group, string artifact, string version, string? classifier, string ext)
    {
        var groupPath = group.Replace('.', '/');
        var fileName = string.IsNullOrWhiteSpace(classifier)
            ? $"{artifact}-{version}.{ext}"
            : $"{artifact}-{version}-{classifier}.{ext}";
        return $"{groupPath}/{artifact}/{version}/{fileName}";
    }

    private static string BuildArtifactKey(string group, string artifact, string? classifier, bool isNative)
    {
        if (!string.IsNullOrEmpty(classifier))
            return $"{group}:{artifact}:{classifier}";
        return isNative ? $"{group}:{artifact}:natives" : $"{group}:{artifact}";
    }

    private static string? ValidateRelativeArtifactPath(string artifactPath)
    {
        if (string.IsNullOrWhiteSpace(artifactPath))
            return null;

        var normalized = artifactPath.Replace('\\', '/').TrimStart();
        if (normalized.StartsWith('/') || (normalized.Length >= 2 && normalized[1] == ':'))
            return null;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(static s => s == ".."))
            return null;

        return string.Join('/', segments);
    }

    private static string CombineTargetPath(string librariesDirectory, string relativePath, McPlatformTarget target)
    {
        var sep = target.PathSeparatorChar;
        var root = librariesDirectory.TrimEnd('/', '\\');
        var rel = relativePath.Replace('/', sep).Replace('\\', sep);
        return string.IsNullOrEmpty(root) ? rel : $"{root}{sep}{rel}";
    }

    private static string? ExtractClassifierFromRelativePath(string relativePath, string artifact, string version)
    {
        var fileName = Path.GetFileNameWithoutExtension(relativePath);
        var prefix = $"{artifact}-{version}-";
        return fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && fileName.Length > prefix.Length
            ? fileName[prefix.Length..]
            : null;
    }

    private static bool IsNativeClassifierOrPath(string? classifier, string relativePath)
    {
        if (!string.IsNullOrEmpty(classifier) &&
            classifier.StartsWith("natives-", StringComparison.OrdinalIgnoreCase))
            return true;

        var fileName = Path.GetFileName(relativePath);
        return fileName.Contains("-natives-", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string>? ReadExtractExcludes(JsonObject? extractObj)
    {
        if (extractObj?["exclude"] is not JsonArray excludeArray)
            return null;

        var list = new List<string>(excludeArray.Count);
        foreach (var node in excludeArray)
        {
            var value = TryGetString(node);
            if (!string.IsNullOrEmpty(value))
                list.Add(value);
        }
        return list.Count > 0 ? list : null;
    }

    private static string? TryGetString(JsonNode? node) =>
        node is not null && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;

    private static long TryGetInt64(JsonNode? node)
    {
        if (node is null || node.GetValueKind() != JsonValueKind.Number)
            return 0;

        try { return node.GetValue<long>(); }
        catch { return 0; }
    }
}
