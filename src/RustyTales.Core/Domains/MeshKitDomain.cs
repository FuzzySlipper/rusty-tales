using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Domains;

/// <summary>
/// Modular mesh-kit ("prefab tilemap") areas: the <c>mesh_kit</c> area
/// renderer kind, the reusable <c>mesh_kit</c> definition type (mapping
/// architectural roles and auto-tiled 2D glyphs to <c>.glb</c> kit pieces),
/// and the checks that an area's <c>mesh_kit</c> block fits its map and kit.
/// At runtime, placed pieces are combined into one material-grouped area mesh
/// to minimize drawcalls.
/// </summary>
public sealed class MeshKitDomain : ITalesDomain
{
    /// <summary>The area renderer kind.</summary>
    public const string Kind = "mesh_kit";

    /// <summary>Default lower |N·V| threshold where grazing foliage cards dissolve completely.</summary>
    public const float DefaultGrazingFadeLow = 0.24f;

    /// <summary>Default upper |N·V| threshold where grazing foliage cards reach full solidity.</summary>
    public const float DefaultGrazingFadeHigh = 0.50f;

    /// <summary>Default texels per card along U/V for the texel-locked 4×4 Bayer dissolve grid.</summary>
    public const float DefaultGrazingTexels = 64f;

    /// <summary>Shared PBR surface-material specification used by <c>mesh_kit.materials</c> and <c>prefab.materials</c>.</summary>
    public static ObjectKind MaterialSpecFieldKind { get; } = new(
    [
        new("texture", new ReferenceKind("asset", "surface"), false, "Optional base-color image asset (surface slot)."),
        new("normal", new ReferenceKind("asset", "surface"), false, "Optional tangent-space normal map image asset (surface slot, loaded linear)."),
        new("normal_scale", new NumberKind(), false, "Normal map strength (>= 0; defaults to 1)."),
        new("color", new TextKind(), false, "Base color / tint as #rgb or #rrggbb. Defaults to #ffffff."),
        new("roughness", new NumberKind(), false, "Roughness from 0 (polished) to 1 (matte). Defaults to 0.9."),
        new("metalness", new NumberKind(), false, "Metalness from 0 to 1. Defaults to 0."),
        new("glow", new TextKind(), false, "Optional emissive color as #rgb or #rrggbb. Defaults to none."),
        new("alpha_mode", new EnumKind(AreaMeshKit.AlphaModes), false, "Alpha blending mode: \"opaque\" (default), \"mask\" or \"blend\"."),
        new("alpha_cutoff", new NumberKind(), false, "Alpha mask threshold in [0, 1] when alpha_mode is \"mask\". Defaults to 0.5."),
        new("double_sided", new BooleanKind(), false, "Whether both faces of each triangle render (defaults to false, or true when foliage_lighting is enabled)."),
        new("foliage_lighting", new BooleanKind(), false, "Enables two-sided foliage card shading (defaults double_sided to true, ambient_lift to 0.28, and grazing_fade to [0.24, 0.50] at 64 texels) so crossed alpha-masked leaves keep crisp albedo stippling on shaded sides and dissolve edge-on cards cleanly."),
        new("ambient_lift", new NumberKind(), false, "Albedo-modulated sky/bounce ambient lift in [0, 1] (applied through the material's base texture as an emission map so shaded undersides never crush to black or wash out)."),
        new("wind_bend", new NumberKind(), false, "Optional wind sway amplitude per metre of height above origin (>= 0; defaults to 0)."),
        new("wind_flutter", new NumberKind(), false, "Optional leaf/tip wind flutter amplitude in metres (>= 0; defaults to 0)."),
        new("grazing_fade", new ListKind(new NumberKind(), 2), false, "Optional [lo, hi] geometric-angle |N·V| thresholds for texel-locked 4×4 Bayer grazing-angle card dissolve (0 <= lo < hi <= 1, or [0, 0] to disable). Defaults to [0.24, 0.50] when foliage_lighting is true."),
        new("grazing_texels", new NumberKind(), false, "Optional texture pixels per card along U/V for the texel-locked 4×4 Bayer grazing dissolve grid (> 0; defaults to 64)."),
    ]);

    /// <summary>Reads the resolved grazing-angle Bayer dissolve parameters from a material spec.</summary>
    public static (float Lo, float Hi, float Texels) ReadGrazingDissolve(JsonElement spec, bool foliageLighting)
    {
        float lo = foliageLighting ? DefaultGrazingFadeLow : 0f;
        float hi = foliageLighting ? DefaultGrazingFadeHigh : 0f;
        if (spec.TryGetProperty("grazing_fade", out JsonElement gfEl)
            && gfEl.ValueKind == JsonValueKind.Array
            && gfEl.GetArrayLength() >= 2)
        {
            lo = Math.Clamp((float)gfEl[0].GetDouble(), 0f, 1f);
            hi = Math.Clamp((float)gfEl[1].GetDouble(), 0f, 1f);
            if (hi <= lo)
            {
                lo = 0f;
                hi = 0f;
            }
        }

        float texels = spec.TryGetProperty("grazing_texels", out JsonElement gtEl)
            ? Math.Max(1f, (float)gtEl.GetDouble())
            : DefaultGrazingTexels;
        return (lo, hi, texels);
    }

    /// <summary>Validates grazing-angle dissolve fields (<c>grazing_fade</c>, <c>grazing_texels</c>) on a material spec.</summary>
    public static void CheckGrazingFields(JsonElement m, string path, Action<string, string> report)
    {
        if (m.TryGetProperty("grazing_fade", out JsonElement gfEl) && gfEl.ValueKind == JsonValueKind.Array && gfEl.GetArrayLength() == 2)
        {
            double lo = gfEl[0].GetDouble();
            double hi = gfEl[1].GetDouble();
            bool disabled = lo == 0 && hi == 0;
            if (!disabled && (lo < 0 || hi > 1 || lo >= hi))
            {
                report($"{path}.grazing_fade", "grazing_fade must be [0, 0] to disable or [lo, hi] with 0 <= lo < hi <= 1.");
            }
        }

        if (m.TryGetProperty("grazing_texels", out JsonElement gtEl) && gtEl.GetDouble() <= 0)
        {
            report($"{path}.grazing_texels", "grazing_texels must be above 0.");
        }
    }

    /// <summary>Validates all numeric and colour fields of a shared <see cref="MaterialSpecFieldKind"/> entry.</summary>
    public static void CheckMaterialSpec(JsonElement m, string path, Action<string, string> report)
    {
        foreach (string colorField in new[] { "color", "glow" })
        {
            if (m.TryGetProperty(colorField, out JsonElement color) && !IsColor(color.GetString()!))
            {
                report($"{path}.{colorField}", $"'{color.GetString()}' is not a colour; write #rgb or #rrggbb.");
            }
        }

        if (m.TryGetProperty("roughness", out JsonElement roughness) && roughness.GetDouble() is < 0 or > 1)
        {
            report($"{path}.roughness", "roughness runs from 0 (polished) to 1 (matte).");
        }

        if (m.TryGetProperty("metalness", out JsonElement metalness) && metalness.GetDouble() is < 0 or > 1)
        {
            report($"{path}.metalness", "metalness runs from 0 to 1.");
        }

        if (m.TryGetProperty("normal_scale", out JsonElement normalScale) && normalScale.GetDouble() < 0)
        {
            report($"{path}.normal_scale", "normal_scale must be 0 or above.");
        }

        if (m.TryGetProperty("alpha_cutoff", out JsonElement alphaCutoff) && alphaCutoff.GetDouble() is < 0 or > 1)
        {
            report($"{path}.alpha_cutoff", "alpha_cutoff runs from 0 to 1.");
        }

        if (m.TryGetProperty("ambient_lift", out JsonElement ambientLift) && ambientLift.GetDouble() is < 0 or > 1)
        {
            report($"{path}.ambient_lift", "ambient_lift runs from 0 to 1.");
        }

        if (m.TryGetProperty("wind_bend", out JsonElement windBend) && windBend.GetDouble() < 0)
        {
            report($"{path}.wind_bend", "wind_bend must be 0 or above.");
        }

        if (m.TryGetProperty("wind_flutter", out JsonElement windFlutter) && windFlutter.GetDouble() < 0)
        {
            report($"{path}.wind_flutter", "wind_flutter must be 0 or above.");
        }

        CheckGrazingFields(m, path, report);
    }

    public static ObjectKind PieceLightFieldKind { get; } = new(
    [
        new("offset", new ListKind(new NumberKind(), 3), true, "Light offset [x, y, z] in piece-local kit metres before scaling by 1 / cell_size and rotating by the piece's placement yaw."),
        new("color", new TextKind(), false, "Light colour as #rgb or #rrggbb. Defaults to #ffbb77."),
        new("intensity", new NumberKind(), false, "Light intensity (>= 0; defaults to 1.5)."),
        new("range", new NumberKind(), false, "Light attenuation radius in world cells (> 0; defaults to 3.5)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional campaign/area guard expression; the light emits only while true."),
        new("mode", new EnumKind(PlaceMeshDomain.LightModes), false, "Optional client-side animation mode: \"steady\" (default), \"flicker\", \"pulse\", or \"strobe\"."),
        new("speed", new NumberKind(), false, "Optional animation speed multiplier (> 0; default 1.0)."),
        new("min_intensity", new NumberKind(), false, "Optional minimum intensity fraction during animation (0..1; default 0.35)."),
        .. LightBeam.Fields("[x, y, z] in the piece's own axes (+X east, +Y up, +Z south), turned with it, [0, -1, 0] (straight down)"),
    ]);

    public static ObjectKind AreaMeshKitFieldKind { get; } = new(
    [
        new("kit", new ReferenceKind("mesh_kit"), true, "The mesh_kit definition supplying the pieces, materials, roles and tile rules."),
        new("cell_size", new NumberKind(), false, "Optional override for metres per logical cell (> 0; defaults to the kit's cell_size)."),
        new("eye_height", new NumberKind(), false, "Optional override for first-person eye height above the floor, in metres (> 0; defaults to the kit's eye_height)."),
        new("edge_placement", new EnumKind(AreaMeshKit.EdgePlacementModes), false, "Optional override for edge-wall piece placement: \"shared\" (one solid piece per shared grid edge) or \"per_cell\" (one inward-facing piece per cell edge)."),
        new("roles", new MapKind(new TextKind(), new TextKind()), false, "Optional per-area role overrides (role name -> piece ID in the kit), for example replacing \"wall\" with a mossy variant."),
        new("layers", new ListKind(new ListKind(new TextKind())), false, "Optional 2D character-grid layers (same shape as tilemap; space ' ' is empty) whose glyphs map to kit tiles with variants and 4bit_rotated / 4bit auto-tiling."),
        new("cells", new ListKind(new ObjectKind(
        [
            new("at", new ListKind(new IntegerKind(), 2), true, "Cell [x, y] to override."),
            new("floor", new TextKind(), false, "Kit piece ID replacing this cell's floor."),
            new("ceiling", new TextKind(), false, "Kit piece ID replacing this cell's ceiling."),
            new("overlay", new TextKind(), false, "Optional kit piece ID placed on this cell."),
            new("yaw", new NumberKind(), false, "Clockwise yaw in degrees around +Y (0 = north, 90 = east, 180 = south, 270 = west) for this cell's floor/overlay override."),
            new("elevation", new NumberKind(), false, "Optional floor elevation offset for this cell, in cells."),
        ])), false, "Optional per-cell piece and elevation overrides."),
    ]);

    public static DefinitionType KitType { get; } = new(
        "mesh_kit",
        "A reusable modular 3D dungeon/level kit (prefab tilemap): named PBR materials, static binary glTF (.glb) kit pieces, architectural edge-wall roles "
        + "(floor, ceiling, wall, door, arch, secret, post, inner_corner, outer_corner, pit), and 2D glyph tile rules (including 4bit_rotated 3D auto-tiling). "
        + "At runtime, every placed piece in an area is combined into one material-grouped area mesh to keep drawcalls minimal. "
        + "Canonical orientation: +Y up, -Z north, +X east, +Z south, -X west; yaw rotates clockwise from above (0 = north, 90 = east, 180 = south, 270 = west). "
        + "Wall/door/arch pieces sit on the north edge centered on X facing +Z into the cell; 4bit_rotated pieces connect along N (end), N-S (straight), N+E (corner), and N+E+S (tee).",
        [
            new("name", new TextKind(), true, "Display name."),
            new("cell_size", new NumberKind(), false, "Metres per logical cell (> 0; defaults to 1). Piece .glb geometry is scaled by 1 / cell_size into cell units."),
            new("eye_height", new NumberKind(), false, "First-person eye height above the floor, in metres (> 0; defaults to half a cell)."),
            new("edge_placement", new EnumKind(AreaMeshKit.EdgePlacementModes), false, "How edge-wall map pieces are placed: \"shared\" (default: one solid piece per shared grid edge, zero z-fighting) or \"per_cell\" (one inward-facing facade per cell edge)."),
            new("default_material", new TextKind(), false, "Optional fallback material name from \"materials\" used when a piece and its .glb primitive material name do not match a kit material."),
            new("materials", new MapKind(new TextKind(), MaterialSpecFieldKind), false, "Named PBR materials bound to kit pieces by piece.material or by matching each .glb primitive's material name. All primitives sharing a material merge into one drawcall group."),
            new("pieces", new MapKind(new TextKind(), new ObjectKind(
            [
                new("mesh", new TextKind(), true, "Module-relative path to a static binary glTF (.glb) mesh outside source/."),
                new("variants", new ListKind(new TextKind()), false, "Optional extra .glb paths picked deterministically alongside \"mesh\" for per-cell variation."),
                new("material", new TextKind(), false, "Optional material name from \"materials\" overriding every primitive in this piece."),
                new("offset", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] local offset in kit metres before scaling by 1 / cell_size. Defaults to [0, 0, 0]."),
                new("yaw", new NumberKind(), false, "Optional base clockwise yaw in degrees around +Y. Defaults to 0."),
                new("scale", new NumberKind(), false, "Optional uniform scale multiplier (> 0; defaults to 1)."),
                new("light", PieceLightFieldKind, false, "Optional single stationary light attached to this piece in piece-local kit metres."),
                new("lights", new ListKind(PieceLightFieldKind), false, "Optional list of stationary lights attached to this piece in piece-local kit metres (for example double-sided wall lantern sconces)."),
            ])), true, "Named kit pieces, each backed by one or more static .glb files."),
            new("roles", new MapKind(new TextKind(), new TextKind()), false, "Default architectural roles for edge-wall \"map\" areas (keys: floor, ceiling, wall, door, arch, secret, post, inner_corner, outer_corner, pit; values: piece IDs)."),
            new("tiles", new MapKind(new TextKind(), new ObjectKind(
            [
                new("piece", new TextKind(), false, "Kit piece ID placed on this cell."),
                new("variants", new ListKind(new TextKind()), false, "Optional list of kit piece IDs picked deterministically per cell."),
                new("ceiling", new TextKind(), false, "Optional kit piece ID placed as the ceiling over this tile (omitted under an area sky)."),
                new("overlay", new TextKind(), false, "Optional second kit piece ID stacked on this cell (such as a pillar or brazier over a floor tile)."),
                new("yaw", new NumberKind(), false, "Fixed clockwise yaw in degrees around +Y. Defaults to 0."),
                new("random_yaw", new BooleanKind(), false, "If true, deterministically picks 0, 90, 180 or 270 degrees clockwise per cell."),
                new("elevation", new NumberKind(), false, "Optional floor elevation for this tile, in cells."),
                new("autotile", new ObjectKind(
                [
                    new("mode", new EnumKind(AreaMeshKit.AutoTileModes), true, "\"4bit_rotated\" (6 canonical 3D shapes rotated by 90-degree yaw steps) or \"4bit\" (explicit 0..15 mask lookup)."),
                    new("isolated", new TextKind(), false, "4bit_rotated: piece for 0 connected neighbors (mask 0)."),
                    new("end", new TextKind(), false, "4bit_rotated: piece for 1 neighbor, authored connecting North (mask 1)."),
                    new("straight", new TextKind(), false, "4bit_rotated: piece for 2 opposite neighbors, authored connecting North-South (mask 5)."),
                    new("corner", new TextKind(), false, "4bit_rotated: piece for 2 adjacent neighbors, authored connecting North+East (mask 3)."),
                    new("tee", new TextKind(), false, "4bit_rotated: piece for 3 neighbors, authored connecting North+East+South (mask 7)."),
                    new("cross", new TextKind(), false, "4bit_rotated: piece for all 4 neighbors (mask 15)."),
                    new("masks", new MapKind(new TextKind(), new ObjectKind(
                    [
                        new("piece", new TextKind(), true, "Kit piece ID for this 4-bit cardinal mask (N=1, E=2, S=4, W=8)."),
                        new("yaw", new NumberKind(), false, "Optional clockwise yaw in degrees. Defaults to 0."),
                    ])), false, "Explicit mask overrides keyed by \"0\"..\"15\"."),
                    new("connects_to", new ListKind(new TextKind()), false, "Additional single-character glyphs counted as matching neighbors."),
                    new("out_of_bounds", new EnumKind(["same", "empty"]), false, "How map edges count for neighbor checks: \"same\" (default) or \"empty\"."),
                ]), false, "Neighbor-aware 3D auto-tiling rule for this glyph."),
            ])), false, "Tile rules keyed by a single non-space character glyph for areas using mesh_kit.layers."),
        ],
        """
        {
          "type": "mesh_kit",
          "id": "crypt_kit",
          "name": "Crypt Stone Kit",
          "cell_size": 3,
          "materials": {
            "stone": { "texture": "crypt-art:stone", "roughness": 0.9 }
          },
          "pieces": {
            "floor": { "mesh": "meshes/floor.glb", "material": "stone" },
            "ceiling": { "mesh": "meshes/ceiling.glb", "material": "stone" },
            "wall": { "mesh": "meshes/wall.glb", "material": "stone" },
            "door": { "mesh": "meshes/door.glb", "material": "stone" },
            "arch": { "mesh": "meshes/arch.glb", "material": "stone" }
          },
          "roles": {
            "floor": "floor",
            "ceiling": "ceiling",
            "wall": "wall",
            "door": "door",
            "arch": "arch"
          }
        }
        """);

    public string Id => "mesh_kit";

    public string Description => "Modular 3D mesh-kit (prefab tilemap) areas: assembles .glb pieces from plain JSON maps/layers into one combined material-grouped area mesh.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(KitType);
        domain.ReadCheck("mesh_kit", null, "mesh_kit.kit", CheckKit);
        domain.SetCheck("area.mesh_kit", CheckAreas);
        domain.RendererKind(new RendererKind(
            Kind,
            RendererSubject.Area,
            "The area assembled from a \"mesh_kit\" definition's modular .glb pieces over its edge-wall \"map\" and/or 2D auto-tiled \"mesh_kit.layers\", "
            + "combined at runtime into one material-grouped area mesh to keep drawcalls minimal. Opened doors swap from \"door\" to \"arch\", "
            + "and sky omits ceilings."));
    }

    private static void CheckKit(IDefinition definition, Action<string, string> report)
    {
        JsonElement json = ((Definition)definition).Json;
        foreach (string field in new[] { "cell_size", "eye_height" })
        {
            if (json.TryGetProperty(field, out JsonElement value) && value.GetDouble() <= 0)
            {
                report($"$.{field}", $"{field} is in metres, above 0.");
            }
        }

        HashSet<string> materials = new(StringComparer.Ordinal);
        if (json.TryGetProperty("materials", out JsonElement materialsJson))
        {
            foreach (JsonProperty entry in materialsJson.EnumerateObject())
            {
                materials.Add(entry.Name);
                CheckMaterialSpec(entry.Value, $"$.materials.{entry.Name}", report);
            }
        }

        if (json.TryGetProperty("default_material", out JsonElement defaultMat)
            && !materials.Contains(defaultMat.GetString()!))
        {
            report("$.default_material", $"default_material '{defaultMat.GetString()}' is not declared in \"materials\".");
        }

        HashSet<string> pieces = new(StringComparer.Ordinal);
        JsonElement piecesJson = json.GetProperty("pieces");
        foreach (JsonProperty entry in piecesJson.EnumerateObject())
        {
            pieces.Add(entry.Name);
            string path = $"$.pieces.{entry.Name}";
            JsonElement p = entry.Value;
            if (p.TryGetProperty("material", out JsonElement mat) && !materials.Contains(mat.GetString()!))
            {
                report($"{path}.material", $"Piece '{entry.Name}' names material '{mat.GetString()}', which is not in \"materials\".");
            }

            if (p.TryGetProperty("scale", out JsonElement scale) && scale.GetDouble() <= 0)
            {
                report($"{path}.scale", "scale must be above 0.");
            }

            if (p.TryGetProperty("light", out JsonElement singleLight))
            {
                CheckPieceLight(singleLight, $"{path}.light", report);
            }

            if (p.TryGetProperty("lights", out JsonElement lightList))
            {
                int li = 0;
                foreach (JsonElement lightEl in lightList.EnumerateArray())
                {
                    CheckPieceLight(lightEl, $"{path}.lights[{li}]", report);
                    li++;
                }
            }
        }

        if (pieces.Count == 0)
        {
            report("$.pieces", "A mesh_kit must declare at least one piece in \"pieces\".");
        }

        if (json.TryGetProperty("roles", out JsonElement rolesJson))
        {
            CheckRoles(rolesJson, "$.roles", pieces, report);
        }

        if (json.TryGetProperty("tiles", out JsonElement tilesJson))
        {
            foreach (JsonProperty entry in tilesJson.EnumerateObject())
            {
                string path = $"$.tiles.{entry.Name}";
                if (entry.Name.Length != 1 || entry.Name[0] == ' ')
                {
                    report(path, $"Tile key '{entry.Name}' must be a single non-space character glyph.");
                    continue;
                }

                CheckTile(entry.Value, path, pieces, report);
            }
        }
    }

    /// <summary>Reports what is wrong with the light of a kit's piece, a mesh's or a voxel one's.</summary>
    internal static void CheckPieceLight(JsonElement light, string path, Action<string, string> report)
    {
        if (light.TryGetProperty("color", out JsonElement color) && !IsColor(color.GetString()!))
        {
            report($"{path}.color", $"'{color.GetString()}' is not a colour; write #rgb or #rrggbb.");
        }

        if (light.TryGetProperty("intensity", out JsonElement intensity) && intensity.GetDouble() < 0)
        {
            report($"{path}.intensity", "light intensity must be 0 or above.");
        }

        if (light.TryGetProperty("range", out JsonElement range) && range.GetDouble() <= 0)
        {
            report($"{path}.range", "light range must be above 0.");
        }

        if (light.TryGetProperty("speed", out JsonElement speed) && speed.GetDouble() <= 0)
        {
            report($"{path}.speed", "light speed must be above 0.");
        }

        if (light.TryGetProperty("min_intensity", out JsonElement minInt) && (minInt.GetDouble() < 0 || minInt.GetDouble() > 1))
        {
            report($"{path}.min_intensity", "light min_intensity must be between 0 and 1.");
        }

        LightBeam.Check(light, LightBeam.Read(light).IsSpot, (field, message) => report($"{path}.{field}", message));
    }

    /// <summary>
    /// Computes active stationary lights attached to placed <c>mesh_kit</c> pieces in <paramref name="area"/>,
    /// transformed into Engine world cell coordinates for <c>SceneLights</c>.
    /// </summary>
    public static IReadOnlyList<AreaLight> ActiveLights(
        CampaignRunner runner,
        Definition area,
        IReadOnlySet<(int X, int Y)>? pitCells = null)
    {
        if (!area.Json.TryGetProperty("mesh_kit", out _))
        {
            return [];
        }

        Definition kitDef = runner.Rules.Reference(area, "$.mesh_kit.kit");
        bool hasMap = area.Json.TryGetProperty("map", out _);
        AreaMap? playerMap = hasMap ? runner.Grid.PlayerMap(area) : null;
        AreaMap? authoredMap = hasMap ? runner.Grid.Map(area) : null;
        bool sky = area.Json.TryGetProperty("sky", out _);
        AreaMeshKit meshKit = AreaMeshKit.Read(area, kitDef, playerMap?.Width ?? 0, playerMap?.Height ?? 0);
        if (!meshKit.HasPieceLights)
        {
            return [];
        }

        IReadOnlyList<MeshKitPlacement> placements = meshKit.Plan(
            playerMap,
            authoredMap,
            sky,
            pitCells,
            runner.State.Seed);
        return meshKit.PlanLights(placements, whenPath => runner.IsTrue(kitDef, whenPath));
    }

    private static void CheckTile(JsonElement tile, string path, HashSet<string> pieces, Action<string, string> report)
    {
        bool hasAny = tile.TryGetProperty("piece", out _)
            || tile.TryGetProperty("variants", out _)
            || tile.TryGetProperty("autotile", out _)
            || tile.TryGetProperty("overlay", out _)
            || tile.TryGetProperty("ceiling", out _);
        if (!hasAny)
        {
            report(path, "A tile rule must specify at least one of \"piece\", \"variants\", \"autotile\", \"overlay\", or \"ceiling\".");
        }

        foreach (string field in new[] { "piece", "ceiling", "overlay" })
        {
            if (tile.TryGetProperty(field, out JsonElement pieceRef) && !pieces.Contains(pieceRef.GetString()!))
            {
                report($"{path}.{field}", $"'{pieceRef.GetString()}' is not a piece in this mesh_kit.");
            }
        }

        if (tile.TryGetProperty("variants", out JsonElement variants))
        {
            if (variants.GetArrayLength() == 0)
            {
                report($"{path}.variants", "variants must contain at least one piece ID.");
            }

            int idx = 0;
            foreach (JsonElement v in variants.EnumerateArray())
            {
                if (!pieces.Contains(v.GetString()!))
                {
                    report($"{path}.variants[{idx}]", $"'{v.GetString()}' is not a piece in this mesh_kit.");
                }

                idx++;
            }
        }

        if (tile.TryGetProperty("autotile", out JsonElement at))
        {
            string atPath = $"{path}.autotile";
            string mode = at.GetProperty("mode").GetString()!;
            foreach (string slot in new[] { "isolated", "end", "straight", "corner", "tee", "cross" })
            {
                if (at.TryGetProperty(slot, out JsonElement pieceRef) && !pieces.Contains(pieceRef.GetString()!))
                {
                    report($"{atPath}.{slot}", $"'{pieceRef.GetString()}' is not a piece in this mesh_kit.");
                }
            }

            if (at.TryGetProperty("masks", out JsonElement masks))
            {
                foreach (JsonProperty entry in masks.EnumerateObject())
                {
                    if (!int.TryParse(entry.Name, out int mask) || mask is < 0 or > 15)
                    {
                        report($"{atPath}.masks.{entry.Name}", $"Auto-tile mask key '{entry.Name}' must be an integer from 0 to 15.");
                        continue;
                    }

                    string maskPiece = entry.Value.GetProperty("piece").GetString()!;
                    if (!pieces.Contains(maskPiece))
                    {
                        report($"{atPath}.masks.{entry.Name}.piece", $"'{maskPiece}' is not a piece in this mesh_kit.");
                    }
                }
            }
            else if (mode == "4bit")
            {
                report(atPath, "autotile mode \"4bit\" requires a \"masks\" map of bitmask \"0\"..\"15\" entries.");
            }

            if (at.TryGetProperty("connects_to", out JsonElement connects))
            {
                int idx = 0;
                foreach (JsonElement glyph in connects.EnumerateArray())
                {
                    if (glyph.GetString()!.Length != 1)
                    {
                        report($"{atPath}.connects_to[{idx}]", $"connects_to entry '{glyph.GetString()}' must be a single character.");
                    }

                    idx++;
                }
            }
        }
    }

    private static void CheckAreas(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition area in definitions.OfType("area").Cast<Definition>())
        {
            bool isMeshKit = area.Json.TryGetProperty("renderer", out JsonElement renderer) && renderer.GetString() == Kind;
            bool hasBlock = area.Json.TryGetProperty("mesh_kit", out JsonElement block);
            if (!isMeshKit && !hasBlock)
            {
                continue;
            }

            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
                report(new ModuleDiagnostic("area.mesh_kit", message, module, file, jsonPath));
            }

            if (!hasBlock)
            {
                Problem("$.renderer", "The mesh_kit renderer builds the area from its \"mesh_kit\" block, and this area has none. Add one (`tales schema area` shows it), or use \"edge_walls\".");
                continue;
            }

            if (!isMeshKit)
            {
                Problem("$.mesh_kit", "Only the mesh_kit renderer reads \"mesh_kit\". Add \"renderer\": \"mesh_kit\", or remove the block.");
                continue;
            }

            if (area.Json.TryGetProperty("generate", out _))
            {
                continue;
            }

            Definition kit = (Definition)definitions.Reference(area, "$.mesh_kit.kit");
            HashSet<string> pieces = kit.Json.GetProperty("pieces").EnumerateObject()
                .Select(p => p.Name)
                .ToHashSet(StringComparer.Ordinal);
            HashSet<char> tileGlyphs = kit.Json.TryGetProperty("tiles", out JsonElement kitTiles)
                ? kitTiles.EnumerateObject().Where(t => t.Name.Length == 1).Select(t => t.Name[0]).ToHashSet()
                : [];

            foreach (string field in new[] { "cell_size", "eye_height" })
            {
                if (block.TryGetProperty(field, out JsonElement value) && value.GetDouble() <= 0)
                {
                    Problem($"$.mesh_kit.{field}", $"{field} is in metres, above 0.");
                }
            }

            if (block.TryGetProperty("roles", out JsonElement roleOverrides))
            {
                CheckRoles(roleOverrides, "$.mesh_kit.roles", pieces, Problem);
            }

            int width = 0;
            int height = 0;
            bool hasMap = area.Json.TryGetProperty("map", out JsonElement mapJson);
            if (hasMap)
            {
                AreaMap? parsed = AreaMap.Parse(mapJson.EnumerateArray().Select(row => row.GetString()!).ToList(), []);
                if (parsed is not null)
                {
                    width = parsed.Width;
                    height = parsed.Height;
                }
            }

            bool hasLayers = block.TryGetProperty("layers", out JsonElement layersJson);
            if (!hasMap && !hasLayers)
            {
                Problem("$.mesh_kit", "A mesh_kit area needs an edge-wall \"map\", \"mesh_kit.layers\", or both.");
                continue;
            }

            if (hasLayers)
            {
                if (layersJson.GetArrayLength() == 0)
                {
                    Problem("$.mesh_kit.layers", "layers must contain at least one 2D character grid.");
                }

                int layerIdx = 0;
                foreach (JsonElement layer in layersJson.EnumerateArray())
                {
                    int rowCount = layer.GetArrayLength();
                    if (rowCount == 0)
                    {
                        Problem($"$.mesh_kit.layers[{layerIdx}]", "A mesh_kit layer cannot be empty.");
                        layerIdx++;
                        continue;
                    }

                    int rowWidth = layer[0].GetString()!.Length;
                    if (rowWidth == 0)
                    {
                        Problem($"$.mesh_kit.layers[{layerIdx}][0]", "A mesh_kit layer row cannot be empty.");
                        layerIdx++;
                        continue;
                    }

                    if (width == 0)
                    {
                        width = rowWidth;
                        height = rowCount;
                    }
                    else if (rowWidth != width || rowCount != height)
                    {
                        Problem($"$.mesh_kit.layers[{layerIdx}]", $"Layer {layerIdx} is {rowWidth}x{rowCount}, but this area is {width}x{height}.");
                    }

                    int y = 0;
                    foreach (JsonElement rowEl in layer.EnumerateArray())
                    {
                        string row = rowEl.GetString()!;
                        if (row.Length != rowWidth)
                        {
                            Problem($"$.mesh_kit.layers[{layerIdx}][{y}]", $"Row {y} has {row.Length} characters; expected {rowWidth}.");
                        }

                        for (int x = 0; x < row.Length; x++)
                        {
                            char glyph = row[x];
                            if (glyph != ' ' && !tileGlyphs.Contains(glyph))
                            {
                                Problem($"$.mesh_kit.layers[{layerIdx}][{y}]", $"Glyph '{glyph}' at column {x} is not defined in {kit.QualifiedId}'s \"tiles\".");
                            }
                        }

                        y++;
                    }

                    layerIdx++;
                }
            }

            if (block.TryGetProperty("cells", out JsonElement cellsJson))
            {
                int idx = 0;
                foreach (JsonElement cell in cellsJson.EnumerateArray())
                {
                    string cPath = $"$.mesh_kit.cells[{idx}]";
                    JsonElement at = cell.GetProperty("at");
                    int cx = at[0].GetInt32();
                    int cy = at[1].GetInt32();
                    if (width > 0 && (cx < 0 || cy < 0 || cx >= width || cy >= height))
                    {
                        Problem($"{cPath}.at", $"Cell [{cx}, {cy}] is outside the {width}x{height} area.");
                    }

                    foreach (string slot in new[] { "floor", "ceiling", "overlay" })
                    {
                        if (cell.TryGetProperty(slot, out JsonElement pieceRef) && !pieces.Contains(pieceRef.GetString()!))
                        {
                            Problem($"{cPath}.{slot}", $"'{pieceRef.GetString()}' is not a piece in {kit.QualifiedId}.");
                        }
                    }

                    idx++;
                }
            }
        }
    }

    private static void CheckRoles(JsonElement rolesJson, string basePath, HashSet<string> pieces, Action<string, string> report)
    {
        foreach (JsonProperty entry in rolesJson.EnumerateObject())
        {
            string path = $"{basePath}.{entry.Name}";
            if (!AreaMeshKit.RoleNames.Contains(entry.Name, StringComparer.Ordinal))
            {
                report(path, $"'{entry.Name}' is not a mesh_kit role. Roles: {string.Join(", ", AreaMeshKit.RoleNames)}.");
            }
            else if (!pieces.Contains(entry.Value.GetString()!))
            {
                report(path, $"Role '{entry.Name}' names piece '{entry.Value.GetString()}', which is not in \"pieces\".");
            }
        }
    }

    private static bool IsColor(string value)
    {
        if (value.Length is not (4 or 7) || value[0] != '#')
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            bool hex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }
}
