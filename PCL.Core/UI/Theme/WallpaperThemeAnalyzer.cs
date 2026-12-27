using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wacton.Unicolour;

namespace PCL.Core.UI.Theme;

public readonly record struct WallpaperThemeAnalysis(
    bool PreferDarkMode,
    double AverageLuminance,
    bool HasAccentHue,
    double AccentHue,
    double AccentChroma,
    Color SeedColor);

public static class WallpaperThemeAnalyzer
{
    private const int HueBucketCount = 24;
    private const double BucketWidth = 360.0 / HueBucketCount;
    private const int MaxAnalysisDimension = 64;

    public static readonly WallpaperThemeAnalysis Default = new(
        PreferDarkMode: true,
        AverageLuminance: 0.15,
        HasAccentHue: false,
        AccentHue: 0,
        AccentChroma: 0,
        SeedColor: Color.FromRgb(0xFF, 0xB9, 0x42));

    public static WallpaperThemeAnalysis AnalyzeBitmap(BitmapSource? source)
    {
        if (source is null || source.PixelWidth <= 0 || source.PixelHeight <= 0)
            return Default;

        BitmapSource scaled = source;
        var longest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (longest > MaxAnalysisDimension)
        {
            var scale = (double)MaxAnalysisDimension / longest;
            scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        var converted = scaled.Format == PixelFormats.Bgra32
            ? scaled
            : new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);

        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        if (width <= 0 || height <= 0)
            return Default;

        var stride = width * 4;
        var buffer = new byte[stride * height];
        converted.CopyPixels(new Int32Rect(0, 0, width, height), buffer, stride, 0);
        return AnalyzeBgra32(buffer, width, height);
    }

    public static WallpaperThemeAnalysis AnalyzeBgra32(ReadOnlySpan<byte> bgra32, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return Default;

        var requiredBytes = (long)width * height * 4;
        if (bgra32.Length < requiredBytes)
            return Default;

        var minCenterX = width * 0.2;
        var maxCenterX = width * 0.8;
        var minCenterY = height * 0.2;
        var maxCenterY = height * 0.8;

        double totalLuma = 0;
        double totalWeight = 0;
        int validPixels = 0;
        int colorfulPixels = 0;

        Span<double> bucketWeights = stackalloc double[HueBucketCount];
        Span<double> bucketR = stackalloc double[HueBucketCount];
        Span<double> bucketG = stackalloc double[HueBucketCount];
        Span<double> bucketB = stackalloc double[HueBucketCount];

        for (var y = 0; y < height; y++)
        {
            var inCenterY = y >= minCenterY && y <= maxCenterY;
            var rowOffset = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var idx = rowOffset + x * 4;
                var a = bgra32[idx + 3];
                if (a < 128) continue;

                var b = bgra32[idx] / 255.0;
                var g = bgra32[idx + 1] / 255.0;
                var r = bgra32[idx + 2] / 255.0;

                var regionWeight = inCenterY && x >= minCenterX && x <= maxCenterX ? 1.25 : 1.0;
                var luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                totalLuma += luma * regionWeight;
                totalWeight += regionWeight;
                validPixels++;

                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                var delta = max - min;
                var v = max;
                var s = max > 0 ? delta / max : 0;

                if (s < 0.14 || v < 0.14 || (v > 0.94 && s < 0.18) || delta <= 0)
                    continue;

                colorfulPixels++;
                double h;
                if (max == r)
                    h = 60.0 * (((g - b) / delta) % 6.0);
                else if (max == g)
                    h = 60.0 * (((b - r) / delta) + 2.0);
                else
                    h = 60.0 * (((r - g) / delta) + 4.0);
                if (h < 0) h += 360.0;

                var l = (max + min) * 0.5;
                var lightnessFactor = Math.Max(0.05, 1.0 - Math.Abs(l - 0.52) * 0.85);
                var w = Math.Pow(s, 1.35) * lightnessFactor * regionWeight;

                var bucket = (int)(h / BucketWidth) % HueBucketCount;
                bucketWeights[bucket] += w;
                bucketR[bucket] += r * 255.0 * w;
                bucketG[bucket] += g * 255.0 * w;
                bucketB[bucket] += b * 255.0 * w;
            }
        }

        if (validPixels == 0 || totalWeight <= 0)
            return Default;

        var avgLuma = totalLuma / totalWeight;
        var preferDark = avgLuma < 0.56;

        if (colorfulPixels < Math.Max(1, (int)Math.Ceiling(validPixels * 0.02)))
        {
            return new WallpaperThemeAnalysis(preferDark, avgLuma, false, 0, 0, Default.SeedColor);
        }

        var bestBucket = 0;
        var bestWeight = -1.0;
        for (var i = 0; i < HueBucketCount; i++)
        {
            if (bucketWeights[i] > bestWeight)
            {
                bestWeight = bucketWeights[i];
                bestBucket = i;
            }
        }

        double mergedW = 0, mergedR = 0, mergedG = 0, mergedB = 0;
        for (var offset = -1; offset <= 1; offset++)
        {
            var bi = (bestBucket + offset + HueBucketCount) % HueBucketCount;
            mergedW += bucketWeights[bi];
            mergedR += bucketR[bi];
            mergedG += bucketG[bi];
            mergedB += bucketB[bi];
        }

        if (mergedW <= 0)
            return new WallpaperThemeAnalysis(preferDark, avgLuma, false, 0, 0, Default.SeedColor);

        var avgR = Math.Clamp((int)Math.Round(mergedR / mergedW), 0, 255);
        var avgG = Math.Clamp((int)Math.Round(mergedG / mergedW), 0, 255);
        var avgB = Math.Clamp((int)Math.Round(mergedB / mergedW), 0, 255);

        var uni = new Unicolour(ColourSpace.Rgb255, avgR, avgG, avgB);
        var oklch = uni.Oklch;
        if (double.IsNaN(oklch.H) || oklch.C < 0.035)
        {
            return new WallpaperThemeAnalysis(preferDark, avgLuma, false, 0, 0, Default.SeedColor);
        }

        var hue = oklch.H % 360.0;
        if (hue < 0) hue += 360.0;
        var chroma = Math.Clamp(oklch.C, 0.08, 0.16);
        var seed = Color.FromRgb((byte)avgR, (byte)avgG, (byte)avgB);

        return new WallpaperThemeAnalysis(preferDark, avgLuma, true, hue, chroma, seed);
    }

    public static double GetContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var lighter = Math.Max(la, lb);
        var darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
    }
}
