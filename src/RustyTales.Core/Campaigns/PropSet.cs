using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>Backing representation of one entry in a <c>prop_set</c> catalog.</summary>
public enum PropBackingKind
{
    /// <summary>Area-baked voxel boxes (<c>shapes</c>, plus optional <c>light</c>).</summary>
    Shapes,

    /// <summary>Small-cube <c>.cubeobject</c> furniture/breakable object (<c>object</c>).</summary>
    CubeObject,

    /// <summary>Static unbreakable <c>.glb</c> mesh (<c>mesh</c>).</summary>
    Mesh,
}

/// <summary>
/// One reusable prop entry declared in a <c>prop_set</c> definition, carrying
/// non-exclusive room/theme tags, placement rules, and one of three backing forms
/// (<c>shapes</c>, <c>object</c>, or <c>mesh</c>).
/// </summary>
public sealed record PropSetEntry(
    string Id,
    string SourceSetId,
    string? Name,
    IReadOnlyList<string> Tags,
    bool Breakable,
    string Anchor,
    int FootprintWidth,
    int FootprintDepth,
    int Clearance,
    int Spacing,
    double Weight,
    string YawMode,
    string? OnBreakEventId,
    PropBackingKind Backing,
    IReadOnlyList<VoxelPropBox>? Boxes,
    VoxelPropLight? Light,
    string? ObjectAssetId,
    string? MeshAssetId,
    IReadOnlyDictionary<string, string>? Materials,
    (double X, double Y, double Z) Offset,
    double Scale,
    bool Loose,
    bool Solid = true,
    (double W, double D, double H) Collider = default);

/// <summary>
/// A parsed <c>prop_set</c> definition: reusable tagged props shared across
/// procedural generators (<c>place_props</c>) and hand-authored voxel areas
/// (<c>area.voxels.prop_sets</c>).
/// </summary>
public sealed class PropSet
{
    public static readonly (double W, double D, double H) DefaultMeshCollider = (0.6, 0.6, 0.8);

    public static IReadOnlyList<string> AnchorNames { get; } = ["floor", "wall", "corner", "alcove", "ceiling"];

    public static IReadOnlyList<string> YawModes { get; } = ["quarter", "wall", "any"];

    private static readonly ConditionalWeakTable<Definition, PropSet> Cache = [];

    private PropSet(string qualifiedId, string? surfacesId, IReadOnlyDictionary<string, PropSetEntry> props)
    {
        QualifiedId = qualifiedId;
        SurfacesId = surfacesId;
        Props = props;
    }

    public string QualifiedId { get; }

    public string? SurfacesId { get; }

    public IReadOnlyDictionary<string, PropSetEntry> Props { get; }

    /// <summary>Reads and caches <paramref name="definition"/> as a <see cref="PropSet"/>.</summary>
    public static PropSet Read(IDefinitionLookup? definitions, Definition definition)
    {
        if (definitions is null)
        {
            return Parse(null, definition);
        }

        return Cache.GetValue(definition, def => Parse(definitions, def));
    }

    /// <summary>
    /// Composes one or more <c>prop_set</c> definitions in order; later sets override earlier entries by prop ID.
    /// </summary>
    public static Dictionary<string, PropSetEntry> Compose(IDefinitionLookup definitions, IEnumerable<Definition> sets)
    {
        Dictionary<string, PropSetEntry> merged = new(StringComparer.Ordinal);
        foreach (Definition def in sets)
        {
            PropSet parsed = Read(definitions, def);
            foreach ((string id, PropSetEntry entry) in parsed.Props)
            {
                merged[id] = entry;
            }
        }

        return merged;
    }

    internal static List<VoxelPropBox> ReadBoxes(JsonElement boxesJson)
    {
        List<VoxelPropBox> boxes = [];
        foreach (JsonElement box in boxesJson.EnumerateArray())
        {
            JsonElement min = box.GetProperty("min");
            JsonElement max = box.GetProperty("max");
            (double X, double Y, double Z) by = default;
            int times = 1;
            if (box.TryGetProperty("repeat", out JsonElement repeat))
            {
                JsonElement step = repeat.GetProperty("by");
                by = (step[0].GetDouble(), step[1].GetDouble(), step[2].GetDouble());
                times = repeat.GetProperty("times").GetInt32();
            }

            string? surface = box.TryGetProperty("surface", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString()
                : null;
            for (int i = 0; i < times; i++)
            {
                boxes.Add(new VoxelPropBox(
                    min[0].GetDouble() + (i * by.X), min[1].GetDouble() + (i * by.Y), min[2].GetDouble() + (i * by.Z),
                    max[0].GetDouble() + (i * by.X), max[1].GetDouble() + (i * by.Y), max[2].GetDouble() + (i * by.Z),
                    surface));
            }
        }

        return boxes;
    }

    private static PropSet Parse(IDefinitionLookup? definitions, Definition definition)
    {
        JsonElement root = definition.Json;
        string? surfacesId = definitions?.TryReferenceValue(definition, "$.surfaces")?.QualifiedId
            ?? (root.TryGetProperty("surfaces", out JsonElement surfEl) && surfEl.ValueKind == JsonValueKind.String ? surfEl.GetString() : null);

        Dictionary<string, PropSetEntry> props = new(StringComparer.Ordinal);
        if (root.TryGetProperty("props", out JsonElement propsJson) && propsJson.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in propsJson.EnumerateObject())
            {
                string id = entry.Name;
                JsonElement val = entry.Value;
                string path = $"$.props.{id}";

                string? name = val.OptionalText("name");
                List<string> tags = val.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array
                    ? tagsEl.EnumerateArray().Select(t => t.GetString()!).Distinct(StringComparer.Ordinal).ToList()
                    : ["universal"];
                if (tags.Count == 0)
                {
                    tags.Add("universal");
                }

                string anchor = val.OptionalText("anchor") ?? "floor";
                int footprintW = 1;
                int footprintD = 1;
                if (val.TryGetProperty("footprint", out JsonElement fpEl) && fpEl.ValueKind == JsonValueKind.Array && fpEl.GetArrayLength() == 2)
                {
                    footprintW = Math.Max(1, fpEl[0].GetInt32());
                    footprintD = Math.Max(1, fpEl[1].GetInt32());
                }

                int clearance = val.TryGetProperty("clearance", out JsonElement clEl) ? Math.Max(0, clEl.GetInt32()) : 0;
                int spacing = val.TryGetProperty("spacing", out JsonElement spEl) ? Math.Max(0, spEl.GetInt32()) : 0;
                double weight = val.TryGetProperty("weight", out JsonElement wEl) ? wEl.GetDouble() : 1.0;
                string yawMode = val.OptionalText("yaw") ?? (anchor is "wall" or "corner" or "alcove" ? "wall" : "quarter");
                string? onBreakEventId = definitions?.TryReferenceValue(definition, $"{path}.on_break")?.QualifiedId
                    ?? val.OptionalText("on_break");

                (double X, double Y, double Z) offset = default;
                if (val.TryGetProperty("offset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Array && offEl.GetArrayLength() == 3)
                {
                    offset = (offEl[0].GetDouble(), offEl[1].GetDouble(), offEl[2].GetDouble());
                }

                double scale = val.TryGetProperty("scale", out JsonElement scEl) ? scEl.GetDouble() : 1.0;
                bool loose = val.TryGetProperty("loose", out JsonElement looseEl) && looseEl.GetBoolean();

                bool hasShapes = val.TryGetProperty("shapes", out JsonElement shapesEl) && shapesEl.ValueKind == JsonValueKind.Array;
                bool hasObject = val.TryGetProperty("object", out JsonElement objEl) && objEl.ValueKind == JsonValueKind.String;
                bool hasMesh = val.TryGetProperty("mesh", out JsonElement meshEl) && meshEl.ValueKind == JsonValueKind.String;
                if (((hasShapes ? 1 : 0) + (hasObject ? 1 : 0) + (hasMesh ? 1 : 0)) != 1)
                {
                    // Incomplete or invalid prop entry — CheckPropSets reports the exact diagnostic; skip here so validation never throws.
                    continue;
                }

                PropBackingKind backing;
                IReadOnlyList<VoxelPropBox>? boxes = null;
                VoxelPropLight? light = null;
                string? objectAssetId = null;
                string? meshAssetId = null;
                Dictionary<string, string>? materials = null;
                bool breakable;
                bool solid = true;
                (double W, double D, double H) collider = DefaultMeshCollider;

                if (hasShapes)
                {
                    backing = PropBackingKind.Shapes;
                    boxes = ReadBoxes(shapesEl);
                    breakable = !val.TryGetProperty("breakable", out JsonElement brkEl) || brkEl.GetBoolean();
                    if (val.TryGetProperty("light", out JsonElement lightEl) && lightEl.TryGetProperty("at", out JsonElement from))
                    {
                        VoxelPieceLight pieceLight = VoxelKit.ReadLight(lightEl, $"{path}.light") with { Source = definition };
                        light = new VoxelPropLight(from[0].GetDouble(), from[1].GetDouble(), from[2].GetDouble(), pieceLight);
                    }
                }
                else if (hasObject)
                {
                    backing = PropBackingKind.CubeObject;
                    objectAssetId = definitions?.TryReferenceValue(definition, $"{path}.object")?.QualifiedId
                        ?? objEl.GetString()!;
                    breakable = !val.TryGetProperty("breakable", out JsonElement brkEl) || brkEl.GetBoolean();
                    if (val.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Object)
                    {
                        materials = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (JsonProperty m in matsEl.EnumerateObject())
                        {
                            materials[m.Name] = m.Value.GetString()!;
                        }
                    }
                }
                else
                {
                    backing = PropBackingKind.Mesh;
                    meshAssetId = definitions?.TryReferenceValue(definition, $"{path}.mesh")?.QualifiedId
                        ?? meshEl.GetString()!;
                    // Static .glb mesh props are always unbreakable (breakable flag ignored by contract).
                    breakable = false;
                    solid = !val.TryGetProperty("solid", out JsonElement solidEl) || solidEl.GetBoolean();
                    if (val.TryGetProperty("collider", out JsonElement colEl) && colEl.ValueKind == JsonValueKind.Array && colEl.GetArrayLength() == 3)
                    {
                        collider = (colEl[0].GetDouble(), colEl[1].GetDouble(), colEl[2].GetDouble());
                    }
                }

                props[id] = new PropSetEntry(
                    id,
                    definition.QualifiedId,
                    name,
                    tags,
                    breakable,
                    anchor,
                    footprintW,
                    footprintD,
                    clearance,
                    spacing,
                    weight,
                    yawMode,
                    backing == PropBackingKind.Mesh ? null : onBreakEventId,
                    backing,
                    boxes,
                    light,
                    objectAssetId,
                    meshAssetId,
                    materials,
                    offset,
                    scale,
                    loose,
                    solid,
                    collider);
            }
        }

        return new PropSet(definition.QualifiedId, surfacesId, props);
    }
}
