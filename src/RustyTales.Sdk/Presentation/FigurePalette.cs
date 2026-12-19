using System.Globalization;
using System.Numerics;

namespace RustyTales.Sdk.Presentation;

/// <summary>
/// Palette recolouring of model figures and the meshes they hold: a palette
/// maps zone names to <c>#rrggbb</c> colours, and a glTF material is in the
/// zone its name starts with (<c>primary</c>, or <c>primary.cloth</c> and
/// <c>primary.metal</c> for several materials in one zone). Zone names are
/// the author's own; none is special.
/// </summary>
public static class FigurePalette
{
    /// <summary>The zone a glTF material named <paramref name="material"/> is in: its name up to the first dot.</summary>
    public static string ZoneOf(string material)
    {
        int dot = material.IndexOf('.');
        return dot < 0 ? material : material[..dot];
    }

    /// <summary>What is wrong with <paramref name="color"/> as a palette colour, or null when it is one.</summary>
    public static string? Problem(string color) =>
        TryParse(color, out _) ? null : $"'{color}' is not a palette colour; write it as \"#rrggbb\", for example \"#5f6e44\".";

    /// <summary>The linear RGB of a <c>#rrggbb</c> sRGB colour, as glTF material factors take it.</summary>
    public static bool TryParse(string color, out Vector3 linear)
    {
        linear = default;
        if (color.Length != 7 || color[0] != '#' || !int.TryParse(color.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
        {
            return false;
        }

        linear = new Vector3(ToLinear((rgb >> 16) & 0xff), ToLinear((rgb >> 8) & 0xff), ToLinear(rgb & 0xff));
        return true;
    }

    /// <summary><paramref name="over"/>'s colours over <paramref name="under"/>'s, zone by zone; either may be empty.</summary>
    public static IReadOnlyDictionary<string, string> Merge(IReadOnlyDictionary<string, string>? under, IReadOnlyDictionary<string, string>? over)
    {
        if (over is null || over.Count == 0)
        {
            return under ?? Empty;
        }

        if (under is null || under.Count == 0)
        {
            return over;
        }

        Dictionary<string, string> merged = new(under, StringComparer.Ordinal);
        foreach ((string zone, string color) in over)
        {
            merged[zone] = color;
        }

        return merged;
    }

    /// <summary>A palette as one string, zones in order (<c>glow=#ffaa22;primary=#5f6e44</c>), to tell when it changed; empty for the empty palette.</summary>
    public static string Signature(IReadOnlyDictionary<string, string> palette) =>
        string.Join(';', palette.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));

    /// <summary>The palette that paints nothing.</summary>
    public static IReadOnlyDictionary<string, string> Empty { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    private static float ToLinear(int channel)
    {
        float c = channel / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }
}
