using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace PCL.Core.Minecraft.Launcher;

public readonly record struct StartupAgentDecision(bool ShouldInject, string ExtraJvmArguments);

/// <summary>兼容实例默认启用启动加速，保留显式关闭和参数安全检查。</summary>
public static class StartupAccelerationPolicy
{
    private const string TokenPattern = """(?:[^\s"]|"[^"]*")+""";

    private static readonly string[] CdsConflictPrefixes =
    [
        "-Xshare:dump", "-XX:SharedArchiveFile", "-XX:ArchiveClassesAtExit",
        "-XX:+AutoCreateSharedArchive", "-XX:+DumpSharedSpaces",
        "-XX:SharedClassListFile", "-XX:DumpLoadedClassList"
    ];

    public static bool ShouldInject(int javaMajor, bool is64Bit, string arguments, bool hasForge)
        => Evaluate(javaMajor, is64Bit, arguments, hasForge, hasFabricLike: false).ShouldInject;

    public static bool HasCdsArchivingConflict(string? arguments)
    {
        if (arguments is null) return true;
        if (arguments.Count(ch => ch == '"') % 2 != 0 || arguments.Contains("\\\"", StringComparison.Ordinal))
            return true;

        var hasCdsConflict = false;
        var allowArchivingWithAgent = false;
        foreach (Match match in Regex.Matches(arguments, TokenPattern))
        {
            var token = match.Value.Replace("\"", "", StringComparison.Ordinal);
            if (token.StartsWith('@') || token.StartsWith("-XX:Flags=", StringComparison.Ordinal))
                return true;
            if (token.Equals("-XX:+AllowArchivingWithJavaAgent", StringComparison.Ordinal))
                allowArchivingWithAgent = true;
            else if (token.Equals("-XX:-AllowArchivingWithJavaAgent", StringComparison.Ordinal))
                allowArchivingWithAgent = false;
            else if (CdsConflictPrefixes.Any(prefix => token.StartsWith(prefix, StringComparison.Ordinal)))
                hasCdsConflict = true;
        }
        return hasCdsConflict && !allowArchivingWithAgent;
    }

    public static StartupAgentDecision Evaluate(
        int javaMajor, bool is64Bit, string arguments, bool hasForgeLike, bool hasFabricLike)
    {
        if (javaMajor is not (17 or 21) || !is64Bit || arguments is null) return new(false, "");
        if (javaMajor == 17 && !hasForgeLike) return new(false, "");
        if (arguments.Count(ch => ch == '"') % 2 != 0 || arguments.Contains("\\\"", StringComparison.Ordinal))
            return new(false, "");

        var enabled = true;
        var disabled = false;
        var hasJdkLookupOverride = false;
        var hasForgeFastReadOverride = false;

        foreach (Match match in Regex.Matches(arguments, TokenPattern))
        {
            var token = match.Value.Replace("\"", "", StringComparison.Ordinal);
            // Do not guess options hidden in argument files, or inject the same agent twice.
            if (token.StartsWith('@') || token.StartsWith("-XX:Flags=", StringComparison.Ordinal) ||
                (token.StartsWith("-javaagent:", StringComparison.Ordinal) &&
                 (token.Contains("pcl-moon-startup-agent", StringComparison.OrdinalIgnoreCase) ||
                  token.Contains("mooncl-startup-agent", StringComparison.OrdinalIgnoreCase))))
                return new(false, "");

            foreach (var prefix in new[] { "-Dpclmoon.startup.enabled=", "-Dmooncl.startup.enabled=" })
                if (token.StartsWith(prefix, StringComparison.Ordinal))
                    enabled = token[prefix.Length..].Equals("true", StringComparison.OrdinalIgnoreCase);
            foreach (var prefix in new[] { "-Dpclmoon.startup.disabled=", "-Dmooncl.startup.disabled=" })
                if (token.StartsWith(prefix, StringComparison.Ordinal))
                    disabled = token[prefix.Length..].Equals("true", StringComparison.OrdinalIgnoreCase);
            if (token.StartsWith("-Dpclmoon.startup.jdkLookup.", StringComparison.Ordinal))
                hasJdkLookupOverride = true;
            if (token.StartsWith("-Dpclmoon.startup.forgeFastRead.", StringComparison.Ordinal))
                hasForgeFastReadOverride = true;
        }

        if (!enabled || disabled || HasCdsArchivingConflict(arguments))
            return new(false, "");

        if (javaMajor != 21 || hasFabricLike)
            return new(true, "");

        var extraParts = new System.Collections.Generic.List<string>(2);
        if (!hasJdkLookupOverride)
            extraParts.Add("-Dpclmoon.startup.jdkLookup.disabled=true");
        if (!hasForgeLike && !hasForgeFastReadOverride)
            extraParts.Add("-Dpclmoon.startup.forgeFastRead.disabled=true");
        return new(true, string.Join(' ', extraParts));
    }

    internal static bool IsExplicitlyEnabled(string arguments)
    {
        var explicitEnabled = false;
        var disabled = false;
        foreach (Match match in Regex.Matches(arguments, TokenPattern))
        {
            var token = match.Value.Replace("\"", "", StringComparison.Ordinal);
            foreach (var prefix in new[] { "-Dpclmoon.startup.enabled=", "-Dmooncl.startup.enabled=" })
                if (token.StartsWith(prefix, StringComparison.Ordinal))
                    explicitEnabled = token[prefix.Length..].Equals("true", StringComparison.OrdinalIgnoreCase);
            foreach (var prefix in new[] { "-Dpclmoon.startup.disabled=", "-Dmooncl.startup.disabled=" })
                if (token.StartsWith(prefix, StringComparison.Ordinal))
                    disabled = token[prefix.Length..].Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        return explicitEnabled && !disabled;
    }
}
