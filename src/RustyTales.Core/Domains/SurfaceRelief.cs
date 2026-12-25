using System.Text.Json;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Domains;

/// <summary>
/// Half-cube relief cut into visible faces of a surface in small-cube voxel areas and loose voxel bodies,
/// as its <c>surface_set</c> says.
/// </summary>
/// <param name="Picture">Rows of text joined with <c>'\n'</c>, top row first: <c>'.'</c> is cut half a cube deep, any other character stays.</param>
/// <param name="Border">Half cubes at each side kept to a flat patch's edges (0 to 8).</param>
/// <param name="Wear">Share of a patch's outer edges that is chipped (0 to 1).</param>
public sealed record SurfaceRelief(string Picture, uint Border = 0, float Wear = 0)
{
    /// <summary>Widest border the Engine accepts, in half cubes.</summary>
    public const int MaxBorder = 8;

    private static readonly Field[] ReliefFields =
    [
        new(
            "picture",
            new ListKind(new TextKind()),
            true,
            "Rows of text, top row first. Each character is a half cube (3 cm on 6.25 cm cubes): '.' is cut half a cube deep, any other character stays. Leading and trailing whitespace on each row is trimmed, blank rows are ignored, and rows shorter than the widest stay whole past their ends. At least one non-empty row."),
        new(
            "border",
            new IntegerKind(),
            false,
            "Half cubes at each side kept to a flat patch's edges, 0 to 8 (default 0). With 0 the picture repeats through the world (tread plates, planks, cast concrete); with > 0 it is laid like a window frame so corners, edges and shot holes keep their rim. Clamped by the Engine to less than half the picture's smaller side."),
        new(
            "wear",
            new NumberKind(),
            false,
            "Share of a patch's outer edges that is chipped, 0 to 1 (default 0)."),
    ];

    /// <summary>Optional top-level map of named reliefs on a <c>surface_set</c>.</summary>
    internal static Field SetField { get; } = new(
        "reliefs",
        new MapKind(new TextKind(), new ObjectKind(ReliefFields)),
        false,
        "Named half-cube relief patterns that surfaces of this set can reference by name in \"relief\". Give tone or worn variants the same relief so plates merge across variants instead of splitting.");

    /// <summary>Optional relief field on each surface of a <c>surface_set</c>.</summary>
    internal static Field SurfaceField { get; } = new(
        "relief",
        new TextOrObjectKind(ReliefFields),
        false,
        "Optional half-cube relief cut into visible faces of this surface in small-cube voxel areas and loose voxel bodies: either the name of an entry in this set's \"reliefs\" map, or an inline { picture, border?, wear? } object. Surfaces with equal relief share their patches; omit for plain cubes.");

    /// <summary>Reads the resolved relief for <paramref name="surface"/> inside <paramref name="surfaceSet"/>, or null when omitted.</summary>
    public static SurfaceRelief? Of(JsonElement surfaceSet, JsonElement surface)
    {
        if (!surface.TryGetProperty("relief", out JsonElement relief))
        {
            return null;
        }

        if (relief.ValueKind == JsonValueKind.String)
        {
            string name = relief.GetString()!;
            if (!surfaceSet.TryGetProperty("reliefs", out JsonElement reliefs) || !reliefs.TryGetProperty(name, out relief))
            {
                return null;
            }
        }

        if (relief.ValueKind != JsonValueKind.Object || !relief.TryGetProperty("picture", out JsonElement pictureEl))
        {
            return null;
        }

        string[] rows = pictureEl.EnumerateArray()
            .Select(row => row.GetString()!.Trim())
            .Where(row => row.Length > 0)
            .ToArray();
        if (rows.Length == 0)
        {
            return null;
        }

        uint border = relief.TryGetProperty("border", out JsonElement borderEl)
            ? (uint)Math.Clamp(borderEl.GetInt32(), 0, MaxBorder)
            : 0u;
        float wear = relief.TryGetProperty("wear", out JsonElement wearEl)
            ? Math.Clamp(wearEl.GetSingle(), 0f, 1f)
            : 0f;
        return new SurfaceRelief(string.Join('\n', rows), border, wear);
    }

    /// <summary>Validates top-level <c>reliefs</c> and per-surface <c>relief</c> entries on a <c>surface_set</c>.</summary>
    internal static void CheckSet(JsonElement surfaceSet, Action<string, string> report)
    {
        bool hasReliefs = surfaceSet.TryGetProperty("reliefs", out JsonElement reliefs);
        if (hasReliefs)
        {
            foreach (JsonProperty entry in reliefs.EnumerateObject())
            {
                CheckRelief(entry.Value, $"$.reliefs.{entry.Name}", report);
            }
        }

        foreach (JsonProperty surface in surfaceSet.GetProperty("surfaces").EnumerateObject())
        {
            if (!surface.Value.TryGetProperty("relief", out JsonElement relief))
            {
                continue;
            }

            string path = $"$.surfaces.{surface.Name}.relief";
            if (relief.ValueKind == JsonValueKind.String)
            {
                string name = relief.GetString()!;
                if (!hasReliefs || !reliefs.TryGetProperty(name, out _))
                {
                    string available = hasReliefs
                        ? string.Join(", ", reliefs.EnumerateObject().Select(other => other.Name).Order(StringComparer.Ordinal))
                        : string.Empty;
                    string hint = available.Length > 0
                        ? $"this set defines {available}."
                        : "this set defines no \"reliefs\". Add a \"reliefs\" map or write an inline { picture, border?, wear? } object.";
                    report(path, $"'{name}' is not a relief of this set; {hint}");
                }
            }
            else if (relief.ValueKind == JsonValueKind.Object)
            {
                CheckRelief(relief, path, report);
            }
        }
    }

    private static void CheckRelief(JsonElement relief, string path, Action<string, string> report)
    {
        if (relief.TryGetProperty("picture", out JsonElement pictureEl))
        {
            bool anyRow = pictureEl.EnumerateArray().Any(row => row.GetString()!.Trim().Length > 0);
            if (!anyRow)
            {
                report($"{path}.picture", "picture must have at least one non-empty row of half-cube characters ('.' is cut, anything else stays).");
            }
        }

        if (relief.TryGetProperty("border", out JsonElement borderEl) && borderEl.GetInt32() is < 0 or > MaxBorder)
        {
            report($"{path}.border", $"border runs from 0 to {MaxBorder} half cubes.");
        }

        if (relief.TryGetProperty("wear", out JsonElement wearEl) && wearEl.GetDouble() is < 0 or > 1)
        {
            report($"{path}.wear", "wear runs from 0 (crisp) to 1 (heavily chipped).");
        }
    }
}
