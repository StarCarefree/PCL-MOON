using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using PCL.Core.Logging;

namespace PCL;

internal static class CrashRegex
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> Cache = new();

    private static Regex _GetRegex(string pattern, RegexOptions options) =>
        Cache.GetOrAdd((pattern, options), static key => new Regex(key.Pattern, key.Options | RegexOptions.Compiled, MatchTimeout));

    public static string? First(
        string text,
        string pattern,
        RegexOptions options = RegexOptions.None)
    {
        try
        {
            var value = _GetRegex(pattern, options).Match(text).Value;
            return string.IsNullOrEmpty(value)
                ? null
                : value;
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "Crash", "正则匹配第一项出错");
            return null;
        }
    }

    public static List<string> All(
        string text,
        string pattern,
        RegexOptions options = RegexOptions.None)
    {
        try
        {
            return _GetRegex(pattern, options).Matches(text)
                .Select(match => match.Value)
                .ToList();
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "Crash", "正则匹配全部项出错");
            return [];
        }
    }

    public static bool IsMatch(
        string text,
        string pattern,
        RegexOptions options = RegexOptions.None)
    {
        try
        {
            return _GetRegex(pattern, options).IsMatch(text);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "Crash", "正则检查出错");
            return false;
        }
    }
}