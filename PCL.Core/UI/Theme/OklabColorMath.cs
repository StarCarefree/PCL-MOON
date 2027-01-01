using System;

namespace PCL.Core.UI.Theme;

internal static class OklabColorMath
{
    public static double SrgbToLinear(double c)
    {
        if (c < 0)
            return -SrgbToLinear(-c);
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    public static double LinearToSrgb(double c)
    {
        if (c < 0)
            return -LinearToSrgb(-c);
        return c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
    }

    public static (double L, double A, double B) LinearSrgbToOklab(double r, double g, double b)
    {
        var l = 0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b;
        var m = 0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b;
        var s = 0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b;

        var l_ = Math.Cbrt(l);
        var m_ = Math.Cbrt(m);
        var s_ = Math.Cbrt(s);

        return (
            0.2104542553 * l_ + 0.7936177850 * m_ - 0.0040720468 * s_,
            1.9779984951 * l_ - 2.4285922050 * m_ + 0.4505937099 * s_,
            0.0259040371 * l_ + 0.7827717662 * m_ - 0.8086757660 * s_);
    }

    public static (double R, double G, double B) OklabToLinearSrgb(double l, double a, double b)
    {
        var l_ = l + 0.3963377774 * a + 0.2158037573 * b;
        var m_ = l - 0.1055613458 * a - 0.0638541728 * b;
        var s_ = l - 0.0894841775 * a - 1.2914855480 * b;

        var lc = l_ * l_ * l_;
        var mc = m_ * m_ * m_;
        var sc = s_ * s_ * s_;

        return (
            4.0767416621 * lc - 3.3077115913 * mc + 0.2309699292 * sc,
            -1.2684380046 * lc + 2.6097574011 * mc - 0.3413193965 * sc,
            -0.0041960863 * lc - 0.7034186147 * mc + 1.7076147010 * sc);
    }

    public static (double L, double A, double B) OklchToOklab(double l, double c, double hDegrees)
    {
        if (double.IsNaN(hDegrees) || c <= 0)
            return (l, 0, 0);

        var rad = hDegrees * (Math.PI / 180.0);
        return (l, c * Math.Cos(rad), c * Math.Sin(rad));
    }

    public static (double L, double C, double H) OklabToOklch(double l, double a, double b)
    {
        var c = Math.Sqrt(a * a + b * b);
        if (c < 1e-7)
            return (l, 0, double.NaN);

        var h = Math.Atan2(b, a) * (180.0 / Math.PI);
        if (h < 0) h += 360.0;
        return (l, c, h);
    }

    public static (double L, double C, double H) Rgb255ToOklch(double r, double g, double b)
    {
        var lr = SrgbToLinear(r / 255.0);
        var lg = SrgbToLinear(g / 255.0);
        var lb = SrgbToLinear(b / 255.0);
        var (l, a, okb) = LinearSrgbToOklab(lr, lg, lb);
        return OklabToOklch(l, a, okb);
    }

    public static (double L, double A, double B, double Alpha) MixOklab(
        (double L, double A, double B, double Alpha) c1,
        (double L, double A, double B, double Alpha) c2,
        double c1Amount)
    {
        var w1 = Math.Clamp(c1Amount, 0.0, 1.0);
        var w2 = 1.0 - w1;
        return (
            c1.L * w1 + c2.L * w2,
            c1.A * w1 + c2.A * w2,
            c1.B * w1 + c2.B * w2,
            c1.Alpha * w1 + c2.Alpha * w2);
    }

    public static (double R, double G, double B) MapToLinearSrgbGamut(
        double l,
        double a,
        double b,
        LabColor.ScRgbMappingMode mode)
    {
        var raw = OklabToLinearSrgb(l, a, b);
        return mode switch
        {
            LabColor.ScRgbMappingMode.Disable => raw,
            LabColor.ScRgbMappingMode.Clip => Clip(raw),
            LabColor.ScRgbMappingMode.ReduceChroma => ReduceChroma(l, a, b, raw),
            LabColor.ScRgbMappingMode.ReducePurity => ReducePurity(raw),
            _ => ReduceChroma(l, a, b, raw)
        };
    }

    private static bool IsInGamut(double r, double g, double b)
        => r is >= 0.0 and <= 1.0 && g is >= 0.0 and <= 1.0 && b is >= 0.0 and <= 1.0;

    private static (double R, double G, double B) Clip((double R, double G, double B) rgb)
        => (Math.Clamp(rgb.R, 0.0, 1.0), Math.Clamp(rgb.G, 0.0, 1.0), Math.Clamp(rgb.B, 0.0, 1.0));

    private static (double R, double G, double B) ReduceChroma(
        double l,
        double a,
        double b,
        (double R, double G, double B) raw)
    {
        if (l >= 1.0) return (1.0, 1.0, 1.0);
        if (l <= 0.0) return (0.0, 0.0, 0.0);
        if (IsInGamut(raw.R, raw.G, raw.B)) return raw;

        var (_, chroma, hue) = OklabToOklch(l, a, b);
        if (chroma <= 0 || double.IsNaN(hue))
            return Clip(raw);

        var low = 0.0;
        var high = chroma;
        var rad = hue * (Math.PI / 180.0);
        var cosH = Math.Cos(rad);
        var sinH = Math.Sin(rad);
        var best = OklabToLinearSrgb(l, 0, 0);

        while (high - low > 1e-6)
        {
            var mid = (low + high) * 0.5;
            var candidate = OklabToLinearSrgb(l, mid * cosH, mid * sinH);
            if (IsInGamut(candidate.R, candidate.G, candidate.B))
            {
                best = candidate;
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return Clip(best);
    }

    private static (double R, double G, double B) ReducePurity((double R, double G, double B) rgb)
    {
        if (IsInGamut(rgb.R, rgb.G, rgb.B)) return rgb;

        var y = Math.Clamp(0.2126 * rgb.R + 0.7152 * rgb.G + 0.0722 * rgb.B, 0.0, 1.0);
        var t = 1.0;

        static double LimitFactor(double current, double channel, double gray)
        {
            if (channel > 1.0 && channel != gray)
                return Math.Min(current, (1.0 - gray) / (channel - gray));
            if (channel < 0.0 && channel != gray)
                return Math.Min(current, -gray / (channel - gray));
            return current;
        }

        t = LimitFactor(t, rgb.R, y);
        t = LimitFactor(t, rgb.G, y);
        t = LimitFactor(t, rgb.B, y);
        t = Math.Clamp(t, 0.0, 1.0);

        return (
            Math.Clamp(y + t * (rgb.R - y), 0.0, 1.0),
            Math.Clamp(y + t * (rgb.G - y), 0.0, 1.0),
            Math.Clamp(y + t * (rgb.B - y), 0.0, 1.0));
    }
}
