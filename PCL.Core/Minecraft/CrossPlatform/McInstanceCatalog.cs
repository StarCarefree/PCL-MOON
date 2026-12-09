using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.CrossPlatform;

public enum McModLoaderType
{
    Vanilla,
    Fabric,
    Forge,
    NeoForge,
    Quilt
}

public sealed record McInstanceNativeSummary(
    int TotalLibrariesCount,
    int ClasspathLibrariesCount,
    int NativeLibrariesCount,
    McPlatformTarget EffectiveTarget,
    bool RequiresRosetta)
{
    public string Describe() => RequiresRosetta
        ? $"Classpath {ClasspathLibrariesCount} / Native {NativeLibrariesCount} (Rosetta x64)"
        : $"Classpath {ClasspathLibrariesCount} / Native {NativeLibrariesCount} ({EffectiveTarget.ArchName})";
}

public sealed record McInstanceInfo(
    string Id,
    string MinecraftVersion,
    McModLoaderType LoaderType,
    string? LoaderVersion,
    string MainClass,
    int RequiredJavaMajorVersion,
    string VersionDirectory,
    string JsonPath,
    string ClientJarPath,
    string GameDirectory,
    string LibrariesDirectory,
    string AssetsDirectory,
    string? InheritsFrom,
    DateTimeOffset? ReleaseTime,
    McInstanceNativeSummary NativeSummary);

public static class McInstanceCatalog
{
    public static IReadOnlyList<McInstanceInfo> ScanInstances(
        string minecraftDirectory,
        McPlatformTarget? target = null,
        bool useIsolatedGameDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(minecraftDirectory))
            return [];

        var versionsDir = Path.Combine(minecraftDirectory, "versions");
        if (!Directory.Exists(versionsDir))
            return [];

        var effectiveTarget = target ?? McPlatformTarget.Current();
        var results = new List<McInstanceInfo>();

        foreach (var dir in SafeGetDirectories(versionsDir))
        {
            var dirName = Path.GetFileName(dir);
            var jsonPath = Path.Combine(dir, $"{dirName}.json");
            if (!File.Exists(jsonPath))
                continue;

            var instance = LoadInstance(jsonPath, minecraftDirectory, effectiveTarget, useIsolatedGameDirectory);
            if (instance is not null)
                results.Add(instance);
        }

        return results
            .OrderByDescending(static item => item.ReleaseTime ?? DateTimeOffset.MinValue)
            .ThenBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static McInstanceInfo? LoadInstance(
        string versionDirectoryOrJsonPath,
        string? minecraftDirectory = null,
        McPlatformTarget? target = null,
        bool useIsolatedGameDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(versionDirectoryOrJsonPath))
            return null;

        var jsonPath = Directory.Exists(versionDirectoryOrJsonPath)
            ? Path.Combine(versionDirectoryOrJsonPath, $"{Path.GetFileName(Path.TrimEndingDirectorySeparator(versionDirectoryOrJsonPath))}.json")
            : versionDirectoryOrJsonPath;

        if (!File.Exists(jsonPath))
            return null;

        var versionDir = Path.GetDirectoryName(jsonPath)!;
        var versionsDir = Directory.GetParent(versionDir)?.FullName ?? versionDir;
        var mcDir = !string.IsNullOrWhiteSpace(minecraftDirectory)
            ? minecraftDirectory
            : Directory.GetParent(versionsDir)?.FullName ?? versionsDir;

        JsonObject rawJson;
        JsonObject mergedJson;
        try
        {
            rawJson = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject ?? throw new InvalidDataException();
            mergedJson = LoadMergedVersionJson(jsonPath, versionsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }

        var effectiveTarget = target ?? McPlatformTarget.Current();
        var id = TryGetString(rawJson["id"]) ?? Path.GetFileName(versionDir);
        var inheritsFrom = TryGetString(rawJson["inheritsFrom"]);
        var mainClass = TryGetString(mergedJson["mainClass"]) ?? "net.minecraft.client.main.Main";
        var releaseTime = TryGetDateTimeOffset(mergedJson["releaseTime"]);
        var (loaderType, loaderVersion) = DetectLoader(mergedJson, id);
        var mcVersion = ResolveMinecraftVersion(mergedJson, id, inheritsFrom);
        var javaMajor = ResolveRequiredJavaMajorVersion(mergedJson, mcVersion, releaseTime);

        var librariesDir = Path.Combine(mcDir, "libraries");
        var assetsDir = Path.Combine(mcDir, "assets");
        var gameDir = useIsolatedGameDirectory ? versionDir : mcDir;
        var jarName = TryGetString(mergedJson["jar"]) ?? id;
        var clientJarPath = Path.Combine(versionsDir, jarName, $"{jarName}.jar");
        if (!File.Exists(clientJarPath))
            clientJarPath = Path.Combine(versionDir, $"{id}.jar");

        var resolution = McNativeLibraryResolver.Resolve(mergedJson, effectiveTarget, librariesDir);
        var summary = new McInstanceNativeSummary(
            resolution.Libraries.Count,
            resolution.ClasspathLibraries.Count,
            resolution.NativeLibraries.Count,
            resolution.EffectiveTarget,
            resolution.RequiresRosetta);

        return new McInstanceInfo(
            Id: id,
            MinecraftVersion: mcVersion,
            LoaderType: loaderType,
            LoaderVersion: loaderVersion,
            MainClass: mainClass,
            RequiredJavaMajorVersion: javaMajor,
            VersionDirectory: versionDir,
            JsonPath: jsonPath,
            ClientJarPath: clientJarPath,
            GameDirectory: gameDir,
            LibrariesDirectory: librariesDir,
            AssetsDirectory: assetsDir,
            InheritsFrom: inheritsFrom,
            ReleaseTime: releaseTime,
            NativeSummary: summary);
    }

    public static JsonObject LoadMergedVersionJson(string versionJsonPath, string versionsDirectory)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return LoadMergedInternal(versionJsonPath, versionsDirectory, visited);
    }

    private static JsonObject LoadMergedInternal(string jsonPath, string versionsDirectory, HashSet<string> visited)
    {
        var fullPath = Path.GetFullPath(jsonPath);
        if (!visited.Add(fullPath))
            throw new InvalidDataException($"Circular inheritsFrom detected at {jsonPath}.");

        var child = JsonNode.Parse(File.ReadAllText(fullPath)) as JsonObject
                    ?? throw new InvalidDataException($"Invalid version JSON: {jsonPath}");

        var parentId = TryGetString(child["inheritsFrom"]);
        if (string.IsNullOrWhiteSpace(parentId))
            return child;

        var parentPath = Path.Combine(versionsDirectory, parentId, $"{parentId}.json");
        if (!File.Exists(parentPath))
            return child;

        var parent = LoadMergedInternal(parentPath, versionsDirectory, visited);
        return MergeVersionObjects(parent, child);
    }

    public static JsonObject MergeVersionObjects(JsonObject parent, JsonObject child)
    {
        var merged = (JsonObject)parent.DeepClone();

        foreach (var (key, childNode) in child)
        {
            if (childNode is null || key == "inheritsFrom")
                continue;

            if (key == "libraries" && merged["libraries"] is JsonArray parentLibs && childNode is JsonArray childLibs)
            {
                // 子版本库置前，使加载器覆盖库在类路径与去重时优先于原版库。
                var combinedLibs = new JsonArray();
                foreach (var lib in childLibs)
                    if (lib is not null) combinedLibs.Add(lib.DeepClone());
                foreach (var lib in parentLibs)
                    if (lib is not null) combinedLibs.Add(lib.DeepClone());
                merged["libraries"] = combinedLibs;
                continue;
            }

            if (key == "arguments" && merged["arguments"] is JsonObject parentArgs && childNode is JsonObject childArgs)
            {
                var mergedArgs = (JsonObject)parentArgs.DeepClone();
                foreach (var argType in new[] { "jvm", "game" })
                {
                    if (childArgs[argType] is JsonArray childArgArr)
                    {
                        var combinedArr = new JsonArray();
                        if (mergedArgs[argType] is JsonArray parentArgArr)
                        {
                            foreach (var item in parentArgArr)
                                if (item is not null) combinedArr.Add(item.DeepClone());
                        }
                        foreach (var item in childArgArr)
                            if (item is not null) combinedArr.Add(item.DeepClone());
                        mergedArgs[argType] = combinedArr;
                    }
                }
                merged["arguments"] = mergedArgs;
                continue;
            }

            merged[key] = childNode.DeepClone();
        }

        return merged;
    }

    private static (McModLoaderType LoaderType, string? Version) DetectLoader(JsonObject mergedJson, string id)
    {
        var mainClass = TryGetString(mergedJson["mainClass"]) ?? string.Empty;
        var libraries = mergedJson["libraries"] as JsonArray;

        if (libraries is not null)
        {
            foreach (var item in libraries.OfType<JsonObject>())
            {
                var name = TryGetString(item["name"]) ?? string.Empty;
                if (name.StartsWith("net.neoforged:", StringComparison.OrdinalIgnoreCase))
                    return (McModLoaderType.NeoForge, ExtractMavenVersion(name));
            }

            foreach (var item in libraries.OfType<JsonObject>())
            {
                var name = TryGetString(item["name"]) ?? string.Empty;
                if (name.StartsWith("org.quiltmc:quilt-loader:", StringComparison.OrdinalIgnoreCase))
                    return (McModLoaderType.Quilt, ExtractMavenVersion(name));
                if (name.StartsWith("net.fabricmc:fabric-loader:", StringComparison.OrdinalIgnoreCase))
                    return (McModLoaderType.Fabric, ExtractMavenVersion(name));
                if (name.StartsWith("net.minecraftforge:", StringComparison.OrdinalIgnoreCase))
                    return (McModLoaderType.Forge, ExtractMavenVersion(name));
            }
        }

        if (mainClass.Contains("neoforged", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("neoforge", StringComparison.OrdinalIgnoreCase))
            return (McModLoaderType.NeoForge, null);

        if (mainClass.Contains("quiltmc", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("quilt", StringComparison.OrdinalIgnoreCase))
            return (McModLoaderType.Quilt, null);

        if (mainClass.Contains("fabricmc", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("fabric", StringComparison.OrdinalIgnoreCase))
            return (McModLoaderType.Fabric, null);

        if (mainClass.Contains("minecraftforge", StringComparison.OrdinalIgnoreCase) ||
            mainClass.Contains("fml", StringComparison.OrdinalIgnoreCase) ||
            mainClass.Contains("bootstraplauncher", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("forge", StringComparison.OrdinalIgnoreCase))
            return (McModLoaderType.Forge, null);

        return (McModLoaderType.Vanilla, null);
    }

    private static string ResolveMinecraftVersion(JsonObject mergedJson, string id, string? inheritsFrom)
    {
        if (!string.IsNullOrWhiteSpace(inheritsFrom))
            return inheritsFrom;

        var jar = TryGetString(mergedJson["jar"]);
        if (!string.IsNullOrWhiteSpace(jar))
            return jar;

        var match = Regex.Match(id, @"^\d+\.\d+(?:\.\d+)?");
        if (match.Success)
            return match.Value;

        return id;
    }

    private static int ResolveRequiredJavaMajorVersion(JsonObject mergedJson, string mcVersion, DateTimeOffset? releaseTime)
    {
        if (mergedJson["javaVersion"]?["majorVersion"] is JsonNode majorNode &&
            majorNode.GetValueKind() == JsonValueKind.Number)
        {
            var explicitMajor = majorNode.GetValue<int>();
            if (explicitMajor > 0)
                return explicitMajor;
        }

        if (TryParseMcMinorPatch(mcVersion, out var minor, out var patch))
        {
            if (minor > 20 || (minor == 20 && patch >= 5)) return 21;
            if (minor >= 18) return 17;
            if (minor == 17) return 16;
            return 8;
        }

        if (releaseTime.HasValue)
        {
            if (releaseTime.Value >= new DateTimeOffset(2024, 4, 1, 0, 0, 0, TimeSpan.Zero)) return 21;
            if (releaseTime.Value >= new DateTimeOffset(2021, 11, 1, 0, 0, 0, TimeSpan.Zero)) return 17;
            if (releaseTime.Value >= new DateTimeOffset(2021, 6, 1, 0, 0, 0, TimeSpan.Zero)) return 16;
        }

        return 8;
    }

    private static bool TryParseMcMinorPatch(string mcVersion, out int minor, out int patch)
    {
        minor = 0;
        patch = 0;
        var match = Regex.Match(mcVersion, @"^1\.(\d+)(?:\.(\d+))?");
        if (!match.Success)
            return false;

        minor = int.Parse(match.Groups[1].Value);
        if (match.Groups[2].Success)
            patch = int.Parse(match.Groups[2].Value);
        return true;
    }

    private static string? ExtractMavenVersion(string coordinate)
    {
        var parts = coordinate.Split(':');
        return parts.Length >= 3 ? parts[2] : null;
    }

    private static string? TryGetString(JsonNode? node) =>
        node is not null && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonNode? node)
    {
        var raw = TryGetString(node);
        return DateTimeOffset.TryParse(raw, out var parsed) ? parsed : null;
    }

    private static IEnumerable<string> SafeGetDirectories(string path)
    {
        try { return Directory.GetDirectories(path); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return []; }
    }
}
