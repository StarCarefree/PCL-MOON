using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PCL.Core.App.Updates;

public enum MacOsArchitecture
{
    Arm64,
    X64,
    Universal
}

public enum MacOsUpdatePackageKind
{
    Zip,
    Dmg
}

public sealed record MacOsReleaseAsset(
    string FileName,
    string DownloadUrl,
    long SizeBytes = 0,
    string? Sha256 = null);

public sealed record MacOsUpdatePlan(
    string CurrentVersion,
    string TargetVersion,
    MacOsReleaseAsset SelectedAsset,
    MacOsUpdatePackageKind PackageKind,
    MacOsArchitecture MatchedArchitecture,
    string? NormalizedSha256);

public readonly record struct MacOsSemVer(
    int Major,
    int Minor,
    int Patch,
    string? PreRelease) : IComparable<MacOsSemVer>
{
    public int CompareTo(MacOsSemVer other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        var selfPre = string.IsNullOrEmpty(PreRelease);
        var otherPre = string.IsNullOrEmpty(other.PreRelease);
        if (selfPre && otherPre) return 0;
        if (selfPre) return 1;
        if (otherPre) return -1;

        var leftParts = PreRelease!.Split('.');
        var rightParts = other.PreRelease!.Split('.');
        var len = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < len; i++)
        {
            var leftIsNum = int.TryParse(leftParts[i], out var leftNum);
            var rightIsNum = int.TryParse(rightParts[i], out var rightNum);
            if (leftIsNum && rightIsNum)
            {
                cmp = leftNum.CompareTo(rightNum);
                if (cmp != 0) return cmp;
            }
            else if (leftIsNum != rightIsNum)
            {
                return leftIsNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(leftParts[i], rightParts[i]);
                if (cmp != 0) return cmp;
            }
        }
        return leftParts.Length.CompareTo(rightParts.Length);
    }
}

public static partial class MacOsAppUpdatePlanner
{
    [GeneratedRegex(@"^v?(?<maj>\d+)\.(?<min>\d+)(?:\.(?<pat>\d+))?(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();

    public static bool TryParseSemVer(string? raw, out MacOsSemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var match = SemVerRegex().Match(raw.Trim());
        if (!match.Success) return false;

        if (!int.TryParse(match.Groups["maj"].Value, out var maj) ||
            !int.TryParse(match.Groups["min"].Value, out var min))
            return false;

        var pat = 0;
        if (match.Groups["pat"].Success && !int.TryParse(match.Groups["pat"].Value, out pat))
            return false;

        var pre = match.Groups["pre"].Success ? match.Groups["pre"].Value : null;
        version = new MacOsSemVer(maj, min, pat, pre);
        return true;
    }

    public static int CompareVersions(string versionA, string versionB)
    {
        if (!TryParseSemVer(versionA, out var left))
            throw new ArgumentException($"Invalid semantic version: {versionA}", nameof(versionA));
        if (!TryParseSemVer(versionB, out var right))
            throw new ArgumentException($"Invalid semantic version: {versionB}", nameof(versionB));
        return left.CompareTo(right);
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion) =>
        TryParseSemVer(currentVersion, out var current) &&
        TryParseSemVer(candidateVersion, out var candidate) &&
        candidate.CompareTo(current) > 0;

    public static bool IsTrustedDownloadUrl(string? url, IReadOnlyCollection<string>? allowedHosts = null)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrEmpty(uri.Host))
            return false;
        if (allowedHosts is null || allowedHosts.Count == 0)
            return true;

        return allowedHosts.Any(host =>
            string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith("." + host.TrimStart('.'), StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryNormalizeSha256(string? sha256, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(sha256)) return false;
        var trimmed = sha256.Trim();
        if (!Sha256Regex().IsMatch(trimmed)) return false;
        normalized = trimmed.ToLowerInvariant();
        return true;
    }

    public static bool VerifySha256(string filePath, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        if (!TryNormalizeSha256(expectedSha256, out var normalized)) return false;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = SHA256.HashData(stream);
        var actual = Convert.ToHexStringLower(hash);
        return string.Equals(actual, normalized, StringComparison.Ordinal);
    }

    public static (MacOsReleaseAsset Asset, MacOsUpdatePackageKind Kind, MacOsArchitecture Arch)? SelectBestAsset(
        IEnumerable<MacOsReleaseAsset> assets,
        MacOsArchitecture targetArch,
        bool preferZip = true)
    {
        ArgumentNullException.ThrowIfNull(assets);

        var candidates = new List<(MacOsReleaseAsset Asset, MacOsUpdatePackageKind Kind, MacOsArchitecture Arch, int Score)>();
        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.FileName)) continue;
            var lower = asset.FileName.Trim().ToLowerInvariant();

            MacOsUpdatePackageKind kind;
            if (lower.EndsWith(".zip", StringComparison.Ordinal)) kind = MacOsUpdatePackageKind.Zip;
            else if (lower.EndsWith(".dmg", StringComparison.Ordinal)) kind = MacOsUpdatePackageKind.Dmg;
            else continue;

            if (lower.Contains("win-", StringComparison.Ordinal) ||
                lower.Contains("windows", StringComparison.Ordinal) ||
                lower.Contains("linux", StringComparison.Ordinal))
                continue;

            var isArm64 = lower.Contains("arm64", StringComparison.Ordinal) ||
                          lower.Contains("aarch64", StringComparison.Ordinal) ||
                          lower.Contains("apple-silicon", StringComparison.Ordinal);
            var isX64 = lower.Contains("x64", StringComparison.Ordinal) ||
                        lower.Contains("x86_64", StringComparison.Ordinal) ||
                        lower.Contains("amd64", StringComparison.Ordinal);
            var isUniversal = lower.Contains("universal", StringComparison.Ordinal) ||
                              (isArm64 && isX64);

            MacOsArchitecture? matchedArch = isUniversal
                ? MacOsArchitecture.Universal
                : isArm64
                    ? MacOsArchitecture.Arm64
                    : isX64
                        ? MacOsArchitecture.X64
                        : null;
            if (matchedArch is null) continue;

            var archScore = (targetArch, matchedArch.Value) switch
            {
                (MacOsArchitecture.Arm64, MacOsArchitecture.Arm64) => 30,
                (MacOsArchitecture.Arm64, MacOsArchitecture.Universal) => 20,
                (MacOsArchitecture.X64, MacOsArchitecture.X64) => 30,
                (MacOsArchitecture.X64, MacOsArchitecture.Universal) => 20,
                (MacOsArchitecture.Universal, MacOsArchitecture.Universal) => 30,
                (MacOsArchitecture.Universal, MacOsArchitecture.Arm64) => 20,
                (MacOsArchitecture.Universal, MacOsArchitecture.X64) => 10,
                _ => -1
            };
            if (archScore < 0) continue;

            var kindScore = (preferZip, kind) switch
            {
                (true, MacOsUpdatePackageKind.Zip) => 2,
                (false, MacOsUpdatePackageKind.Dmg) => 2,
                _ => 1
            };
            candidates.Add((asset, kind, matchedArch.Value, archScore + kindScore));
        }

        if (candidates.Count == 0) return null;
        var best = candidates.OrderByDescending(c => c.Score).First();
        return (best.Asset, best.Kind, best.Arch);
    }

    public static MacOsUpdatePlan? CreatePlan(
        string currentVersion,
        string targetVersion,
        IEnumerable<MacOsReleaseAsset> assets,
        MacOsArchitecture targetArch,
        IReadOnlyCollection<string>? allowedHosts = null,
        bool requireSha256 = true,
        bool preferZip = true)
    {
        if (!IsNewerVersion(currentVersion, targetVersion))
            return null;

        var filtered = assets.Where(a => IsTrustedDownloadUrl(a.DownloadUrl, allowedHosts));
        if (requireSha256)
            filtered = filtered.Where(a => TryNormalizeSha256(a.Sha256, out _));

        var selected = SelectBestAsset(filtered, targetArch, preferZip);
        if (selected is null) return null;

        TryNormalizeSha256(selected.Value.Asset.Sha256, out var normalizedSha);
        return new MacOsUpdatePlan(
            currentVersion,
            targetVersion,
            selected.Value.Asset,
            selected.Value.Kind,
            selected.Value.Arch,
            string.IsNullOrEmpty(normalizedSha) ? null : normalizedSha);
    }

    public static string BuildAppUpgradeScript(
        string stagedAppPath,
        string targetAppBundlePath,
        int parentPid = 0,
        bool relaunch = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagedAppPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetAppBundlePath);

        if (!stagedAppPath.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Staged path must point to a .app bundle.", nameof(stagedAppPath));
        if (!targetAppBundlePath.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Target path must point to a .app bundle.", nameof(targetAppBundlePath));

        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env bash");
        sb.AppendLine("set -euo pipefail");
        sb.AppendLine($"STAGED_APP={_ShellQuote(stagedAppPath)}");
        sb.AppendLine($"TARGET_APP={_ShellQuote(targetAppBundlePath)}");
        sb.AppendLine("BACKUP_APP=\"${TARGET_APP}.bak\"");

        if (parentPid > 0)
        {
            sb.AppendLine($"PARENT_PID={parentPid}");
            sb.AppendLine("for _ in $(seq 1 120); do");
            sb.AppendLine("  if ! kill -0 \"$PARENT_PID\" 2>/dev/null; then break; fi");
            sb.AppendLine("  sleep 0.25");
            sb.AppendLine("done");
        }

        sb.AppendLine("if [ ! -d \"$STAGED_APP\" ]; then");
        sb.AppendLine("  echo \"Staged app bundle missing: $STAGED_APP\" >&2");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine("xattr -dr com.apple.quarantine \"$STAGED_APP\" 2>/dev/null || true");
        sb.AppendLine("rm -rf \"$BACKUP_APP\"");
        sb.AppendLine("if [ -d \"$TARGET_APP\" ]; then");
        sb.AppendLine("  mv \"$TARGET_APP\" \"$BACKUP_APP\"");
        sb.AppendLine("fi");
        sb.AppendLine("if ! mv \"$STAGED_APP\" \"$TARGET_APP\"; then");
        sb.AppendLine("  if [ -d \"$BACKUP_APP\" ] && [ ! -d \"$TARGET_APP\" ]; then");
        sb.AppendLine("    mv \"$BACKUP_APP\" \"$TARGET_APP\" || true");
        sb.AppendLine("  fi");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine("rm -rf \"$BACKUP_APP\"");
        sb.AppendLine("xattr -dr com.apple.quarantine \"$TARGET_APP\" 2>/dev/null || true");
        if (relaunch)
            sb.AppendLine("open -n \"$TARGET_APP\"");

        return sb.ToString().Replace("\r\n", "\n");
    }

    private static string _ShellQuote(string value) =>
        "'" + value.Replace("'", "'\"'\"'") + "'";
}
