using System;
using System.Collections.Generic;
using System.Globalization;

namespace PCL.Core.App.Localization;

public enum TimeUnit
{
    Millisecond = 0,
    Second = 1,
    Minute = 2,
    Hour = 3,
    Day = 4,
    Week = 5,
    Month = 6,
    Year = 7
}

public static class TimeSpanFormatter
{
    private readonly record struct UnitDef(TimeUnit Unit, double Milliseconds);

    private static readonly UnitDef[] UnitsDescending =
    [
        new(TimeUnit.Year, 365.0 * 24 * 60 * 60 * 1000),
        new(TimeUnit.Month, 30.0 * 24 * 60 * 60 * 1000),
        new(TimeUnit.Week, 7.0 * 24 * 60 * 60 * 1000),
        new(TimeUnit.Day, 24.0 * 60 * 60 * 1000),
        new(TimeUnit.Hour, 60.0 * 60 * 1000),
        new(TimeUnit.Minute, 60.0 * 1000),
        new(TimeUnit.Second, 1000.0),
        new(TimeUnit.Millisecond, 1.0)
    ];

    public static string Format(
        TimeSpan span,
        int precision = 2,
        TimeUnit maxUnit = TimeUnit.Year,
        TimeUnit minUnit = TimeUnit.Hour,
        CultureInfo? culture = null)
    {
        if (precision <= 0)
            precision = 1;
        if (maxUnit < minUnit)
            maxUnit = minUnit;

        var totalMs = Math.Abs(span.TotalMilliseconds);
        var activeCulture = culture ?? CultureInfo.CurrentCulture;
        var mode = ResolveLanguageMode(activeCulture);
        var separator = mode == LanguageMode.English ? ", " : " ";

        var parts = new List<string>(precision);
        var remainingMs = totalMs;

        foreach (var def in UnitsDescending)
        {
            if (def.Unit > maxUnit || def.Unit < minUnit)
                continue;

            var value = (long)Math.Floor(remainingMs / def.Milliseconds + 1e-9);
            if (value <= 0)
                continue;

            parts.Add(FormatUnit(value, def.Unit, mode));
            remainingMs -= value * def.Milliseconds;
            if (remainingMs < 0) remainingMs = 0;

            if (parts.Count >= precision)
                break;
        }

        if (parts.Count == 0)
            return FormatUnit(0, minUnit, mode);

        return string.Join(separator, parts);
    }

    private enum LanguageMode
    {
        SimplifiedChinese,
        TraditionalChinese,
        English
    }

    private static LanguageMode ResolveLanguageMode(CultureInfo culture)
    {
        var name = culture.Name;
        if (name.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase))
        {
            return LanguageMode.TraditionalChinese;
        }

        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "lzh", StringComparison.OrdinalIgnoreCase))
        {
            return LanguageMode.SimplifiedChinese;
        }

        return LanguageMode.English;
    }

    private static string FormatUnit(long value, TimeUnit unit, LanguageMode mode) => mode switch
    {
        LanguageMode.SimplifiedChinese => $"{value} {unit switch
        {
            TimeUnit.Year => "年",
            TimeUnit.Month => "个月",
            TimeUnit.Week => "周",
            TimeUnit.Day => "天",
            TimeUnit.Hour => "小时",
            TimeUnit.Minute => "分钟",
            TimeUnit.Second => "秒",
            _ => "毫秒"
        }}",
        LanguageMode.TraditionalChinese => $"{value} {unit switch
        {
            TimeUnit.Year => "年",
            TimeUnit.Month => "個月",
            TimeUnit.Week => "週",
            TimeUnit.Day => "天",
            TimeUnit.Hour => "小時",
            TimeUnit.Minute => "分鐘",
            TimeUnit.Second => "秒",
            _ => "毫秒"
        }}",
        _ => value == 1
            ? $"1 {unit switch
            {
                TimeUnit.Year => "year",
                TimeUnit.Month => "month",
                TimeUnit.Week => "week",
                TimeUnit.Day => "day",
                TimeUnit.Hour => "hour",
                TimeUnit.Minute => "minute",
                TimeUnit.Second => "second",
                _ => "millisecond"
            }}"
            : $"{value} {unit switch
            {
                TimeUnit.Year => "years",
                TimeUnit.Month => "months",
                TimeUnit.Week => "weeks",
                TimeUnit.Day => "days",
                TimeUnit.Hour => "hours",
                TimeUnit.Minute => "minutes",
                TimeUnit.Second => "seconds",
                _ => "milliseconds"
            }}"
    };
}
