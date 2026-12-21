using System;
using System.Linq;
using System.Windows.Media;

namespace SchoolPdf.Models;

/// <summary>UInk 1.1 Color Map：必填 fallback + 可选 HDR/扩展色（srgb / scrgb）。
/// 完整级保留扩展分量；显示颜色做软件侧 HDR→SDR 映射，fallback 始终作为 SDR 回退。</summary>
public sealed class UInkColor
{
    public Color Fallback { get; set; } = Colors.Black;
    public Color DisplayColor { get; set; } = Colors.Black;
    public bool HasExtended { get; set; }
    public string Space { get; set; } = "";
    public float[] Components { get; set; } = Array.Empty<float>();

    public bool IsHdr => HasExtended && string.Equals(Space, "scrgb", StringComparison.Ordinal)
        && Components.Length == 3 && Components.Any(c => c > 1.0001f);

    public static UInkColor FromColor(Color color) => new()
    {
        Fallback = Color.FromRgb(color.R, color.G, color.B),
        DisplayColor = Color.FromRgb(color.R, color.G, color.B)
    };

    public static UInkColor FromFallback(Color fallback) => FromColor(fallback);

    public static UInkColor Create(Color fallback, string? space, float[]? components)
    {
        var result = FromColor(fallback);
        if (string.IsNullOrEmpty(space) || components is null || components.Length != 3)
            return result;
        bool finite = components.All(c => !float.IsNaN(c) && !float.IsInfinity(c));
        if (!finite)
            return result;
        if (space == "srgb")
        {
            if (components.Any(c => c < 0f || c > 1f))
                return result;
            result.HasExtended = true;
            result.Space = "srgb";
            result.Components = components.ToArray();
            result.DisplayColor = Color.FromRgb(ToByte(components[0]), ToByte(components[1]), ToByte(components[2]));
            return result;
        }
        if (space == "scrgb")
        {
            result.HasExtended = true;
            result.Space = "scrgb";
            result.Components = components.ToArray();
            // WPF 显示面是 8-bit sRGB：线性 scRGB 经 sRGB 传递函数映射并钳制到显示色域。
            result.DisplayColor = Color.FromRgb(ToByte(LinearToSrgb(components[0])),
                ToByte(LinearToSrgb(components[1])), ToByte(LinearToSrgb(components[2])));
        }
        return result;
    }

    public UInkColor Clone() => new()
    {
        Fallback = Fallback,
        DisplayColor = DisplayColor,
        HasExtended = HasExtended,
        Space = Space,
        Components = Components.Length == 3 ? Components.ToArray() : Array.Empty<float>()
    };

    public Color WithAlpha(double opacity)
    {
        byte a = (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255.0);
        var c = DisplayColor;
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    public static Color Interpolate(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb((byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static byte ToByte(double v) => (byte)Math.Round(Math.Clamp(v, 0.0, 1.0) * 255.0);

    private static double LinearToSrgb(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v) || v <= 0)
            return 0;
        if (v <= 0.0031308)
            return 12.92 * v;
        return 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055;
    }
}