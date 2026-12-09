using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.CrossPlatform;

public static class McRuleEvaluator
{
    private static readonly TimeSpan _RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static bool Evaluate(
        JsonNode? rulesNode,
        McPlatformTarget target,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (rulesNode is null || rulesNode.GetValueKind() == JsonValueKind.Null)
            return true;

        if (rulesNode is not JsonArray rulesArray)
            return false;

        var allowed = false;
        foreach (var item in rulesArray)
        {
            if (item is not JsonObject ruleObj)
                continue;

            var action = TryGetString(ruleObj["action"]);
            if (!IsRuleMatch(ruleObj, target, features))
                continue;

            if (string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase))
                allowed = true;
            else if (string.Equals(action, "disallow", StringComparison.OrdinalIgnoreCase))
                allowed = false;
        }

        return allowed;
    }

    public static bool ContainsExplicitArchRule(JsonNode? rulesNode, McOsType os, McArchType arch)
    {
        if (rulesNode is not JsonArray rulesArray)
            return false;

        foreach (var item in rulesArray)
        {
            if (item is not JsonObject ruleObj || ruleObj["os"] is not JsonObject osObj)
                continue;

            var osName = TryGetString(osObj["name"]);
            if (osName is not null && !MatchesOsName(osName, os))
                continue;

            var archName = TryGetString(osObj["arch"]);
            if (archName is not null && MatchesArch(archName, arch))
                return true;
        }

        return false;
    }

    private static bool IsRuleMatch(
        JsonObject ruleObj,
        McPlatformTarget target,
        IReadOnlyDictionary<string, bool>? features)
    {
        if (ruleObj["os"] is JsonObject osObj)
        {
            var osName = TryGetString(osObj["name"]);
            if (osName is not null && !MatchesOsName(osName, target.Os))
                return false;

            var archName = TryGetString(osObj["arch"]);
            if (archName is not null && !MatchesArch(archName, target.Arch))
                return false;

            var versionPattern = TryGetString(osObj["version"]);
            if (versionPattern is not null && !MatchesOsVersion(target.OsVersion, versionPattern))
                return false;
        }

        if (ruleObj["features"] is JsonObject featuresObj)
        {
            foreach (var (featureKey, featureNode) in featuresObj)
            {
                if (featureNode is null || featureNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    return false;

                var expected = featureNode.GetValue<bool>();
                var actual = features is not null && features.TryGetValue(featureKey, out var value) && value;
                if (actual != expected)
                    return false;
            }
        }

        return true;
    }

    private static bool MatchesOsName(string osName, McOsType targetOs) =>
        osName.Trim().ToLowerInvariant() switch
        {
            "windows" or "win" or "win32" => targetOs == McOsType.Windows,
            "osx" or "macos" or "darwin" or "mac" => targetOs == McOsType.Osx,
            "linux" => targetOs == McOsType.Linux,
            _ => false
        };

    private static bool MatchesArch(string archName, McArchType targetArch) =>
        archName.Trim().ToLowerInvariant() switch
        {
            "x86" or "i386" or "i686" or "32" => targetArch == McArchType.X86,
            "x86_64" or "x64" or "amd64" => targetArch == McArchType.X64,
            "arm64" or "aarch64" => targetArch == McArchType.Arm64,
            _ => false
        };

    private static bool MatchesOsVersion(string osVersion, string pattern)
    {
        try
        {
            return Regex.IsMatch(osVersion ?? string.Empty, pattern, RegexOptions.CultureInvariant, _RegexTimeout);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? TryGetString(JsonNode? node) =>
        node is not null && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;
}
