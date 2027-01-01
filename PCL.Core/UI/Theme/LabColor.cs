using System;

namespace PCL.Core.UI.Theme;

/// <summary>
/// Color definition, cast and other utilities based on OKLAB color space.
/// </summary>
public class LabColor
{
    public double L { get; }

    public double A { get; }

    public double B { get; }

    public double Alpha { get; }

    public override int GetHashCode() => HashCode.Combine(L, A, B, Alpha);

    // ReSharper disable CompareOfFloatsByEqualityOperator
    public override bool Equals(object? obj) => (obj is LabColor c) && c.L == L && c.A == A && c.B == B && c.Alpha == Alpha;

    private LabColor(double l, double a, double b, double alpha)
    {
        L = l;
        A = a;
        B = b;
        Alpha = alpha;
    }

    public static LabColor Create(double l, double a, double b, double alpha = 1.0) => new(l, a, b, alpha);

    public static LabColor FromLch(double l, double c = 0, double h = 0, double alpha = 1.0)
    {
        var (okl, oka, okb) = OklabColorMath.OklchToOklab(l, c, h);
        return new LabColor(okl, oka, okb, alpha);
    }

    /// <summary>
    /// Create a <see cref="LabColor"/> instance from RGB values.<br/>
    /// <b>NOTE</b>: The alpha value is a number typed double, not byte.
    /// </summary>
    public static LabColor FromRgb(byte r, byte g, byte b, double alpha = 1.0)
    {
        var lr = OklabColorMath.SrgbToLinear(r / 255.0);
        var lg = OklabColorMath.SrgbToLinear(g / 255.0);
        var lb = OklabColorMath.SrgbToLinear(b / 255.0);
        var (okl, oka, okb) = OklabColorMath.LinearSrgbToOklab(lr, lg, lb);
        return new LabColor(okl, oka, okb, alpha);
    }

    public static LabColor FromRgb(double r, double g, double b, double alpha = 1.0)
    {
        var (okl, oka, okb) = OklabColorMath.LinearSrgbToOklab(r, g, b);
        return new LabColor(okl, oka, okb, alpha);
    }

    public static LabColor FromWpfColor(System.Windows.Media.Color color)
        => FromRgb(color.ScR, color.ScG, color.ScB, color.ScA);

    public static implicit operator LabColor(System.Windows.Media.Color color) => FromWpfColor(color);

    public enum ScRgbMappingMode
    {
        Disable = -1,
        Clip = 0,
        ReduceChroma = 1,
        ReducePurity = 2,
    }

    public static ScRgbMappingMode ScRgbMapping { get; set; } = ScRgbMappingMode.ReduceChroma;

    public (float Alpha, float Red, float Green, float Blue) ToScRgb()
    {
        var (r, g, b) = OklabColorMath.MapToLinearSrgbGamut(L, A, B, ScRgbMapping);
        return ((float)Alpha, (float)r, (float)g, (float)b);
    }

    private bool _isScRgbInitialized;

    public (float Alpha, float Red, float Green, float Blue) ScRgb
    {
        get
        {
            if (_isScRgbInitialized) return field;
            _isScRgbInitialized = true;
            return field = ToScRgb();
        }
    } = default;

    public System.Windows.Media.Color ToWpfColor()
    {
        var (a, r, g, b) = ScRgb;
        return System.Windows.Media.Color.FromScRgb(a, r, g, b);
    }

    public static implicit operator System.Windows.Media.Color(LabColor lab) => lab.ToWpfColor();

    public CatColorResource ToCatColor(string suffix, bool applyToColor = true, bool applyToBrush = true)
    {
        var (a, r, g, b) = ScRgb;
        return new CatColorResource
        {
            Red = r,
            Green = g,
            Blue = b,
            Alpha = a,
            ApplyToBrush = applyToBrush,
            ApplyToColor = applyToColor,
            Suffix = suffix
        };
    }

    public static LabColor Mix(LabColor c1, LabColor c2, double c1Amount = 0.5)
    {
        var (l, a, b, alpha) = OklabColorMath.MixOklab(
            (c1.L, c1.A, c1.B, c1.Alpha),
            (c2.L, c2.A, c2.B, c2.Alpha),
            c1Amount);
        return new LabColor(l, a, b, alpha);
    }

    public static LabColor operator +(LabColor c1, LabColor c2) => Mix(c1, c2);
}
