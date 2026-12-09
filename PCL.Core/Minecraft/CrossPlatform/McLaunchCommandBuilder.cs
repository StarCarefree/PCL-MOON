using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCL.Core.Minecraft.CrossPlatform;

public sealed class McLaunchCommandOptions
{
    public McPlatformTarget Target { get; init; } = McPlatformTarget.Current();
    public string? JavaExecutablePath { get; init; }
    public string? MinecraftDirectory { get; init; }
    public string? HomeDirectory { get; init; }
    public string? GameDirectory { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? NativesDirectory { get; init; }
    public string? LibrariesDirectory { get; init; }
    public string? AssetsDirectory { get; init; }
    public string? AssetsIndexName { get; init; }
    public string VersionName { get; init; } = "1.0";
    public string VersionType { get; init; } = "PCL-MOON";
    public string LauncherName { get; init; } = "PCL-MOON";
    public string LauncherVersion { get; init; } = "1.0";
    public string MainClass { get; init; } = "net.minecraft.client.main.Main";
    public IReadOnlyList<string> ClasspathEntries { get; init; } = [];
    public IReadOnlyList<string> JvmArguments { get; init; } = [];
    public IReadOnlyList<string> GameArguments { get; init; } = [];
    public IReadOnlyList<string> ExtraJvmArguments { get; init; } = [];
    public IReadOnlyList<string> ExtraGameArguments { get; init; } = [];
    public string PlayerName { get; init; } = "Player";
    public string Uuid { get; init; } = "00000000000000000000000000000000";
    public string AccessToken { get; init; } = "0";
    public string UserType { get; init; } = "msa";
    public int? MaxMemoryMb { get; init; }
    public int? MinMemoryMb { get; init; }
    public int WindowWidth { get; init; } = 854;
    public int WindowHeight { get; init; } = 480;
    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; init; }
}

public sealed record McLaunchCommand(
    string FileName,
    IReadOnlyList<string> ArgumentList,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    McPlatformTarget Target)
{
    public ProcessStartInfo CreateProcessStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            FileName = FileName,
            WorkingDirectory = WorkingDirectory,
            UseShellExecute = false
        };

        foreach (var arg in ArgumentList)
            psi.ArgumentList.Add(arg);

        foreach (var (key, value) in EnvironmentVariables)
            psi.Environment[key] = value;

        return psi;
    }

    public string ToShellScript(bool includeShebang = true, bool includeExec = true) =>
        McLaunchCommandBuilder.ExportShellScript(this, includeShebang, includeExec);
}

public static class McLaunchCommandBuilder
{
    public const string MacOsFirstThreadFlag = "-XstartOnFirstThread";
    public const string FrameGenDisabledFlag = "-Dpclmoon.framegen.disabled=true";
    public const string MmcssDisabledFlag = "-Dpclmoon.startup.mmcss.disabled=true";

    public static string GetDefaultMinecraftDirectory(McPlatformTarget target, string? homeDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (target.IsMacOs)
        {
            var home = ResolvePosixHome(homeDirectory);
            return JoinTargetPath(target, home, "Library", "Application Support", "minecraft");
        }

        if (target.IsLinux)
        {
            var home = ResolvePosixHome(homeDirectory);
            return JoinTargetPath(target, home, ".minecraft");
        }

        var appData = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
            appData = ".";
        return JoinTargetPath(target, appData, ".minecraft");
    }

    public static string ResolveJavaExecutable(string? javaExecutablePath, McPlatformTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (string.IsNullOrWhiteSpace(javaExecutablePath))
            return target.IsWindows ? "javaw.exe" : "java";

        var trimmed = javaExecutablePath.Trim();
        if (target.IsWindows)
            return trimmed;

        var sepIndex = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        var fileName = sepIndex >= 0 ? trimmed[(sepIndex + 1)..] : trimmed;
        if (fileName.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("java.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("javaw", StringComparison.OrdinalIgnoreCase))
        {
            return sepIndex >= 0 ? trimmed[..(sepIndex + 1)] + "java" : "java";
        }

        return trimmed;
    }

    public static McLaunchCommand Build(McLaunchCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var target = options.Target;
        var mcDir = !string.IsNullOrWhiteSpace(options.MinecraftDirectory)
            ? options.MinecraftDirectory
            : GetDefaultMinecraftDirectory(target, options.HomeDirectory);
        var gameDir = !string.IsNullOrWhiteSpace(options.GameDirectory) ? options.GameDirectory : mcDir;
        var workingDir = !string.IsNullOrWhiteSpace(options.WorkingDirectory) ? options.WorkingDirectory : gameDir;
        var nativesDir = !string.IsNullOrWhiteSpace(options.NativesDirectory)
            ? options.NativesDirectory
            : JoinTargetPath(target, gameDir, "natives");
        var librariesDir = !string.IsNullOrWhiteSpace(options.LibrariesDirectory)
            ? options.LibrariesDirectory
            : JoinTargetPath(target, mcDir, "libraries");
        var assetsDir = !string.IsNullOrWhiteSpace(options.AssetsDirectory)
            ? options.AssetsDirectory
            : JoinTargetPath(target, mcDir, "assets");
        var legacyAssetsDir = JoinTargetPath(target, assetsDir, "virtual", "legacy");
        var classpath = string.Join(target.ClasspathSeparator, options.ClasspathEntries);

        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["${classpath}"] = classpath,
            ["${classpath_separator}"] = target.ClasspathSeparator.ToString(),
            ["${natives_directory}"] = nativesDir,
            ["${library_directory}"] = librariesDir,
            ["${libraries_directory}"] = librariesDir,
            ["${game_directory}"] = gameDir,
            ["${assets_root}"] = assetsDir,
            ["${game_assets}"] = legacyAssetsDir,
            ["${assets_index_name}"] = options.AssetsIndexName ?? options.VersionName,
            ["${auth_player_name}"] = options.PlayerName,
            ["${auth_uuid}"] = options.Uuid,
            ["${auth_access_token}"] = options.AccessToken,
            ["${access_token}"] = options.AccessToken,
            ["${auth_session}"] = options.AccessToken,
            ["${user_type}"] = options.UserType,
            ["${user_properties}"] = "{}",
            ["${version_name}"] = options.VersionName,
            ["${version_type}"] = options.VersionType,
            ["${launcher_name}"] = options.LauncherName,
            ["${launcher_version}"] = options.LauncherVersion,
            ["${resolution_width}"] = options.WindowWidth.ToString(CultureInfo.InvariantCulture),
            ["${resolution_height}"] = options.WindowHeight.ToString(CultureInfo.InvariantCulture)
        };

        var args = new List<string>();
        foreach (var rawArg in options.JvmArguments)
            AddSubstitutedArg(args, rawArg, placeholders);

        foreach (var rawArg in options.ExtraJvmArguments)
            AddSubstitutedArg(args, rawArg, placeholders);

        if (options.MinMemoryMb is > 0 && !args.Any(static a => a.StartsWith("-Xms", StringComparison.Ordinal)))
            args.Add($"-Xms{options.MinMemoryMb.Value}m");

        if (options.MaxMemoryMb is > 0 && !args.Any(static a => a.StartsWith("-Xmx", StringComparison.Ordinal)))
            args.Add($"-Xmx{options.MaxMemoryMb.Value}m");

        if (!args.Any(static a => a.StartsWith("-Djava.library.path=", StringComparison.Ordinal)))
            args.Add($"-Djava.library.path={nativesDir}");

        if (options.ClasspathEntries.Count > 0 &&
            !args.Any(static a => a is "-cp" or "-classpath"))
        {
            args.Add("-cp");
            args.Add(classpath);
        }

        if (target.IsMacOs)
        {
            if (!args.Contains(MacOsFirstThreadFlag, StringComparer.Ordinal))
                args.Insert(0, MacOsFirstThreadFlag);

            if (!args.Contains(FrameGenDisabledFlag, StringComparer.OrdinalIgnoreCase))
                args.Add(FrameGenDisabledFlag);

            if (!args.Contains(MmcssDisabledFlag, StringComparer.OrdinalIgnoreCase))
                args.Add(MmcssDisabledFlag);
        }

        args.Add(options.MainClass);

        foreach (var rawArg in options.GameArguments)
            AddSubstitutedArg(args, rawArg, placeholders);

        foreach (var rawArg in options.ExtraGameArguments)
            AddSubstitutedArg(args, rawArg, placeholders);

        var env = options.EnvironmentVariables is not null
            ? new Dictionary<string, string>(options.EnvironmentVariables, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        return new McLaunchCommand(
            ResolveJavaExecutable(options.JavaExecutablePath, target),
            args,
            workingDir,
            env,
            target);
    }

    public static McLaunchCommand BuildFromVersionJson(
        JsonObject versionJson,
        McLaunchCommandOptions options,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        ArgumentNullException.ThrowIfNull(versionJson);
        ArgumentNullException.ThrowIfNull(options);

        var target = options.Target;
        var mcDir = !string.IsNullOrWhiteSpace(options.MinecraftDirectory)
            ? options.MinecraftDirectory
            : GetDefaultMinecraftDirectory(target, options.HomeDirectory);
        var librariesDir = !string.IsNullOrWhiteSpace(options.LibrariesDirectory)
            ? options.LibrariesDirectory
            : JoinTargetPath(target, mcDir, "libraries");

        var classpathEntries = options.ClasspathEntries;
        if (classpathEntries.Count == 0 && versionJson["libraries"] is not null)
        {
            var resolution = McNativeLibraryResolver.Resolve(versionJson, target, librariesDir, features);
            classpathEntries = resolution.ClasspathLibraries.Select(static lib => lib.LocalPath).ToArray();
        }

        var mainClass = versionJson["mainClass"]?.GetValueKind() == JsonValueKind.String
            ? versionJson["mainClass"]!.GetValue<string>()
            : options.MainClass;

        var jvmArgs = new List<string>(options.JvmArguments);
        var gameArgs = new List<string>(options.GameArguments);

        if (versionJson["arguments"] is JsonObject argumentsObj)
        {
            if (argumentsObj["jvm"] is JsonArray jvmArray)
                CollectConditionalArgs(jvmArray, target, features, jvmArgs);

            if (argumentsObj["game"] is JsonArray gameArray)
                CollectConditionalArgs(gameArray, target, features, gameArgs);
        }
        else if (versionJson["minecraftArguments"] is JsonNode legacyNode &&
                 legacyNode.GetValueKind() == JsonValueKind.String)
        {
            foreach (var token in TokenizeCommandString(legacyNode.GetValue<string>()))
                gameArgs.Add(token);
        }

        var assetsIndex = options.AssetsIndexName
                          ?? (versionJson["assetIndex"]?["id"]?.GetValueKind() == JsonValueKind.String
                              ? versionJson["assetIndex"]!["id"]!.GetValue<string>()
                              : versionJson["assets"]?.GetValueKind() == JsonValueKind.String
                                  ? versionJson["assets"]!.GetValue<string>()
                                  : null);

        var versionName = versionJson["id"]?.GetValueKind() == JsonValueKind.String
            ? versionJson["id"]!.GetValue<string>()
            : options.VersionName;

        var effectiveOptions = new McLaunchCommandOptions
        {
            Target = target,
            JavaExecutablePath = options.JavaExecutablePath,
            MinecraftDirectory = mcDir,
            HomeDirectory = options.HomeDirectory,
            GameDirectory = options.GameDirectory,
            WorkingDirectory = options.WorkingDirectory,
            NativesDirectory = options.NativesDirectory,
            LibrariesDirectory = librariesDir,
            AssetsDirectory = options.AssetsDirectory,
            AssetsIndexName = assetsIndex,
            VersionName = versionName,
            VersionType = options.VersionType,
            LauncherName = options.LauncherName,
            LauncherVersion = options.LauncherVersion,
            MainClass = mainClass,
            ClasspathEntries = classpathEntries,
            JvmArguments = jvmArgs,
            GameArguments = gameArgs,
            ExtraJvmArguments = options.ExtraJvmArguments,
            ExtraGameArguments = options.ExtraGameArguments,
            PlayerName = options.PlayerName,
            Uuid = options.Uuid,
            AccessToken = options.AccessToken,
            UserType = options.UserType,
            MaxMemoryMb = options.MaxMemoryMb,
            MinMemoryMb = options.MinMemoryMb,
            WindowWidth = options.WindowWidth,
            WindowHeight = options.WindowHeight,
            EnvironmentVariables = options.EnvironmentVariables
        };

        return Build(effectiveOptions);
    }

    public static string ExportShellScript(
        McLaunchCommand command,
        bool includeShebang = true,
        bool includeExec = true)
    {
        ArgumentNullException.ThrowIfNull(command);

        var sb = new StringBuilder();
        if (includeShebang)
            sb.Append("#!/usr/bin/env bash\nset -euo pipefail\n");

        if (!string.IsNullOrWhiteSpace(command.WorkingDirectory))
            sb.Append("cd ").Append(EscapeShellArg(command.WorkingDirectory)).Append('\n');

        foreach (var (key, value) in command.EnvironmentVariables)
            sb.Append("export ").Append(key).Append('=').Append(EscapeShellArg(value)).Append('\n');

        if (includeExec)
            sb.Append("exec ");

        sb.Append(EscapeShellArg(command.FileName));
        foreach (var arg in command.ArgumentList)
            sb.Append(" \\\n  ").Append(EscapeShellArg(arg));

        sb.Append('\n');
        return sb.ToString();
    }

    private static void CollectConditionalArgs(
        JsonArray array,
        McPlatformTarget target,
        IReadOnlyDictionary<string, bool>? features,
        List<string> destination)
    {
        foreach (var node in array)
        {
            if (node is null)
                continue;

            if (node.GetValueKind() == JsonValueKind.String)
            {
                destination.Add(node.GetValue<string>());
                continue;
            }

            if (node is not JsonObject obj)
                continue;

            if (!McRuleEvaluator.Evaluate(obj["rules"], target, features))
                continue;

            var valueNode = obj["value"];
            if (valueNode is null)
                continue;

            if (valueNode.GetValueKind() == JsonValueKind.String)
            {
                destination.Add(valueNode.GetValue<string>());
            }
            else if (valueNode is JsonArray values)
            {
                foreach (var item in values)
                {
                    if (item is not null && item.GetValueKind() == JsonValueKind.String)
                        destination.Add(item.GetValue<string>());
                }
            }
        }
    }

    private static void AddSubstitutedArg(
        List<string> args,
        string rawArg,
        Dictionary<string, string> placeholders)
    {
        if (string.IsNullOrEmpty(rawArg))
            return;

        var value = rawArg;
        foreach (var (key, replacement) in placeholders)
        {
            if (value.Contains(key, StringComparison.Ordinal))
                value = value.Replace(key, replacement, StringComparison.Ordinal);
        }

        args.Add(value);
    }

    private static IEnumerable<string> TokenizeCommandString(string input)
    {
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in input)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
            yield return current.ToString();
    }

    private static string ResolvePosixHome(string? homeDirectory)
    {
        if (!string.IsNullOrWhiteSpace(homeDirectory))
            return homeDirectory;

        var envHome = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
            return envHome;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrWhiteSpace(profile) ? profile : "~";
    }

    private static string JoinTargetPath(McPlatformTarget target, string root, params string[] segments)
    {
        var sep = target.PathSeparatorChar;
        var normalizedRoot = root.Replace('/', sep).Replace('\\', sep).TrimEnd(sep);
        var parts = new List<string>(segments.Length + 1);
        if (!string.IsNullOrEmpty(normalizedRoot))
            parts.Add(normalizedRoot);
        foreach (var seg in segments)
            parts.Add(seg.Trim('/', '\\'));
        return root.StartsWith('/') && target.PathSeparatorChar == '/'
            ? "/" + string.Join('/', parts).TrimStart('/')
            : string.Join(sep, parts);
    }

    private static string EscapeShellArg(string value) =>
        "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
