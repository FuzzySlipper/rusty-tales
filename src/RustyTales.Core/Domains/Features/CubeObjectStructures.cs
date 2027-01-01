using System.Numerics;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Terrain-height anchoring mode for placed <c>area.cube_objects[]</c> structures on terrain heightfields.</summary>
public static class CubeObjectGroundAnchors
{
    public static readonly string[] Names = ["center", "max", "min", "average"];
}

/// <summary>One resolved <c>.cubeobject</c> part belonging to a placed <see cref="ResolvedCubeStructure"/>.</summary>
public sealed record ResolvedCubeStructurePart(
    string StructureId,
    string PartId,
    Definition Asset,
    CubeObjectData? Model,
    Definition? SurfaceSet,
    IReadOnlyDictionary<string, string>? Materials,
    Vector3 WorldOriginEngine,
    Quaternion WorldRotation,
    float TotalYawDegrees,
    float TotalScale,
    double CubeSizeInCells,
    bool Solid,
    string? SurfaceId,
    string? CutawayRoofId,
    string? CutawayRole,
    int? CutawayStory,
    Facing? CutawayFacing,
    int ExtraSkirtRows,
    string? SkirtSurface,
    int AuthoredPartIndex = 0,
    bool IsConditional = false,
    ulong CollisionPartId = 0UL);

/// <summary>One resolved static or cutaway <c>.cubeobject</c> building/structure placed in <c>area.cube_objects[]</c>.</summary>
public sealed record ResolvedCubeStructure(
    string Id,
    int AuthoredIndex,
    SpatialVec3 AnchorPosTales,
    double MinWorldX,
    double MinWorldY,
    double MaxWorldX,
    double MaxWorldY,
    IReadOnlyList<ResolvedCubeStructurePart> Parts);

/// <summary>
/// Schema, validation, terrain anchoring, ground-skirt calculation, cutaway evaluation, and
/// exact voxel-accurate greedy-meshed collision for <c>area.cube_objects[]</c> static and
/// multi-part cutaway <c>.cubeobject</c> buildings on terrain, place_mesh, continuous, and
/// tilemap areas (#13251).
/// </summary>
public static class CubeObjectStructures
{
    /// <summary>Maximum extruded foundation skirt rows per part (512 cubes = 16 m at 3.125 cm).</summary>
    public const int MaxSkirtRows = 512;

    /// <summary>Extra margin (in metres) extending auto-computed ground skirts below the lowest footprint terrain sample.</summary>
    public const double DefaultSkirtEmbedMetres = 0.25;

    /// <summary>Collision part ID base for <c>when</c>-guarded <c>area.cube_objects[]</c> parts synced via <c>ApplyCollisionResidency</c>.</summary>
    public const ulong FirstDynamicCollisionPartId = 0x5000_0000UL;

    /// <summary>Stable non-zero collision part ID for one <c>when</c>-guarded <c>area.cube_objects[]</c> part.</summary>
    public static ulong PartCollisionId(int structureIndex, int partIndex) =>
        FirstDynamicCollisionPartId
        | ((ulong)(uint)(structureIndex & 0xFFFF) << 12)
        | (ulong)(uint)(partIndex & 0xFFF);

    /// <summary>
    /// Returns the distinct surface names from <see cref="CubeObjectData.Surfaces"/> actually used by at least
    /// one solid cell run in <paramref name="model"/>.
    /// </summary>
    public static IReadOnlyList<string> UsedSurfaceNames(CubeObjectData model)
    {
        HashSet<int> usedIndices = [];
        foreach (CubeObjectBodyData body in model.Bodies)
        {
            foreach ((uint count, uint look) in body.Runs)
            {
                if (count == 0 || look == 0 || look > model.Looks.Count)
                {
                    continue;
                }

                int surfIdx = model.Looks[(int)look - 1].Surface;
                if (surfIdx >= 0 && surfIdx < model.Surfaces.Count)
                {
                    usedIndices.Add(surfIdx);
                }
            }
        }

        List<string> names = new(usedIndices.Count);
        foreach (int idx in usedIndices.OrderBy(i => i))
        {
            string name = model.Surfaces[idx];
            if (!names.Contains(name, StringComparer.Ordinal))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// Checks that every solid surface used by <paramref name="asset"/> exists in <paramref name="surfaceSet"/>
    /// after applying <paramref name="materials"/>, invoking <paramref name="reportError"/> for each missing surface.
    /// </summary>
    public static void CheckModelSurfacesAgainstPalette(
        RuleSet rules,
        Definition asset,
        Definition? surfaceSet,
        IReadOnlyDictionary<string, string>? materials,
        string remapFieldName,
        Action<string> reportError)
    {
        if (surfaceSet is null
            || !surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfMap)
            || !rules.ModuleRules.CubeObjects.TryGetValue(asset, out CubeObjectData? model))
        {
            return;
        }

        IReadOnlyList<string> used = UsedSurfaceNames(model);
        if (used.Count == 0)
        {
            return;
        }

        string? availableList = null;
        foreach (string surfName in used)
        {
            if (materials is not null && materials.TryGetValue(surfName, out string? mapped))
            {
                // Explicit remap target existence is validated directly on the remap entry.
                if (surfMap.TryGetProperty(mapped, out _))
                {
                    continue;
                }

                continue;
            }

            if (!surfMap.TryGetProperty(surfName, out _))
            {
                availableList ??= string.Join(", ", surfMap.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
                reportError(
                    $"Cube object '{asset.QualifiedId}' uses surface '{surfName}', which is not in {surfaceSet.QualifiedId} (has: {availableList}); add it to the surface_set or remap it via \"{remapFieldName}\": {{ \"{surfName}\": \"<surface>\" }}.");
            }
        }
    }

    /// <summary>Optional per-part roof/upper-story/front-wall cutaway binding tied to <c>area.roofs[]</c>.</summary>
    public static readonly ObjectKind PartCutawayFieldKind = new(
    [
        new("roof", new TextKind(), false, "Roof footprint ID matching an entry in area.roofs[].id (inherits the parent cube_objects entry's \"roof\" when omitted)."),
        new("role", new EnumKind(["roof", "upper_story", "front_wall", "front_wall_stub"]), true,
            "Cutaway role: \"roof\" (hidden when party enters roof footprint), \"upper_story\" (hidden when party_story < story), \"front_wall\" (hidden when inside roof and facing toward camera), or \"front_wall_stub\" (shown only when its matching camera-facing front_wall is cut away)."),
        new("story", new IntegerKind(), false, "Optional 0-based floor index for upper_story cutaway (default 1 when role is upper_story, else 0)."),
        new("facing", new EnumKind(Facings.Names), false, "Optional outward wall normal (\"north\"|\"east\"|\"south\"|\"west\") for camera-facing front_wall / front_wall_stub cutaway."),
    ]);

    /// <summary>One part of a composite or multi-tile <c>area.cube_objects[]</c> structure.</summary>
    public static readonly ObjectKind PartFieldKind = new(
    [
        new("id", new TextKind(), false, "Optional unique part identifier within this structure (defaults to part_<index>)."),
        new("cube_object", new ReferenceKind("asset", "cube_object"), true, "Packed .cubeobject asset drawn for this part."),
        new("offset", new ListKind(new NumberKind(), 3), false, "Optional local [dx, dy, dz] offset in Tales cells (X east, Y south, Z up), rotated by parent yaw and scaled by parent scale. Mutually exclusive with offset_metres."),
        new("offset_metres", new ListKind(new NumberKind(), 3), false, "Optional local [dx, dy, dz] offset in metres (X east, Y south, Z up; converted using the area's cell_size, rotated by parent yaw, scaled by parent scale) for seamless multi-tile >8 m composition across areas with any cell_size. Mutually exclusive with offset."),
        new("yaw", new NumberKind(), false, "Optional clockwise yaw in degrees added to the parent structure's yaw (default 0)."),
        new("scale", new NumberKind(), false, "Optional uniform scale multiplier (> 0; multiplied with parent scale; default 1.0)."),
        new("surfaces", new ReferenceKind("surface_set"), false, "Optional surface_set override for this part (defaults to the parent entry's surfaces or area terrain/voxels surfaces)."),
        new("materials", new MapKind(new TextKind(), new TextKind()), false, "Optional remap from this .cubeobject's surface names to surface names in the active surface_set (merged over parent materials)."),
        new("solid", new BooleanKind(), false, "Whether this part contributes exact voxel-accurate walk/wall collision (defaults to false for cutaway roles \"roof\" and \"front_wall_stub\", true otherwise)."),
        new("surface", new TextKind(), false, "Optional continuous surface rule ID hit when standing on this part (overrides parent surface)."),
        new("cutaway", PartCutawayFieldKind, false, "Optional roof, multi-story, or camera-facing front-wall cutaway binding tied to area.roofs[]."),
        new("ground_skirt", new BooleanKind(), false, "Whether to extrude a foundation skirt downward from this part's base layer on sloped terrain (defaults to parent ground_skirt for non-cutaway parts, false for cutaway parts)."),
        new("skirt_depth", new NumberKind(), false, "Optional minimum foundation skirt depth in metres (>= 0; overrides parent skirt_depth)."),
        new("skirt_surface", new TextKind(), false, "Optional surface name in the active surface_set used for this part's extruded foundation skirt (defaults to each bottom cube's own surface)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard expression; this part is active only while true."),
    ]);

    /// <summary>One placed static or cutaway <c>.cubeobject</c> structure (single asset or composite multi-part / multi-tile building) in <c>area.cube_objects[]</c>.</summary>
    public static readonly ObjectKind EntryFieldKind = new(
    [
        new("id", new TextKind(), false, "Optional unique structure identifier within this area (defaults to cube_obj_<index>)."),
        new("pos", new ListKind(new NumberKind(), 3), true, "World placement [x, y, z] in Tales coordinates (cells: X east, Y south, Z up)."),
        new("yaw", new NumberKind(), false, "Clockwise yaw in degrees from north (default 0)."),
        new("scale", new NumberKind(), false, "Uniform scale multiplier (> 0; default 1.0)."),
        new("ground_snap", new BooleanKind(), false, "If true on a terrain area, lifts pos.z by the terrain heightfield sampled according to ground_anchor (default false)."),
        new("ground_anchor", new EnumKind(CubeObjectGroundAnchors.Names), false, "Which terrain height sample anchors pos.z when ground_snap is true: \"center\" (default), \"max\" (highest footprint corner so sloped terrain never pokes through an interior floor), \"min\" (lowest footprint corner), or \"average\"."),
        new("ground_skirt", new BooleanKind(), false, "If true, automatically extrudes a foundation skirt beneath the base solid layer down past the lowest footprint terrain height (preventing floating corners on sloped terrain)."),
        new("skirt_depth", new NumberKind(), false, "Optional minimum foundation skirt depth in metres (>= 0; default 0)."),
        new("skirt_surface", new TextKind(), false, "Optional surface name in the active surface_set used for extruded foundation skirts (defaults to each bottom cube's own surface)."),
        new("surfaces", new ReferenceKind("surface_set"), false, "Optional surface_set supplying materials (defaults to area.terrain.surfaces or area.voxels.surfaces)."),
        new("materials", new MapKind(new TextKind(), new TextKind()), false, "Optional remap from the .cubeobject's surface names to surface names in the active surface_set."),
        new("roof", new TextKind(), false, "Optional default roof footprint ID matching area.roofs[].id, inherited by any child cutaway binding that omits \"roof\"."),
        new("solid", new BooleanKind(), false, "Optional default collision solidity for this structure (defaults to false for cutaway roles \"roof\" and \"front_wall_stub\", true otherwise)."),
        new("surface", new TextKind(), false, "Optional continuous surface rule ID hit when standing on solid parts of this structure."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard expression; this structure is active only while true."),
        new("cube_object", new ReferenceKind("asset", "cube_object"), false, "Packed .cubeobject asset for a single-part structure (mutually exclusive with \"parts\")."),
        new("cutaway", PartCutawayFieldKind, false, "Optional cutaway binding for a single-part structure (for composite structures, place cutaway on individual entries of \"parts\")."),
        new("parts", new ListKind(PartFieldKind), false, "Composite multi-part / multi-tile .cubeobject building parts (for example walkable ground shell + upper story + cutaway front walls + pitched roof, or multiple 256-cube / 8 m tiles). Mutually exclusive with \"cube_object\"."),
    ]);

    /// <summary>Schema for <c>area.cube_objects</c>.</summary>
    public static ListKind AreaFieldKind { get; } = new(EntryFieldKind);

    /// <summary>Returns <see langword="true"/> when <paramref name="area"/> declares any <c>area.cube_objects[]</c> entries.</summary>
    public static bool HasStructures(Definition? area) =>
        area is not null
        && area.Json.TryGetProperty("cube_objects", out JsonElement listEl)
        && listEl.ValueKind == JsonValueKind.Array
        && listEl.GetArrayLength() > 0;

    /// <summary>
    /// Returns the world size in metres of one Tales cell in <paramref name="area"/>:
    /// <c>terrain.cell_size</c> (default 4.0) on terrain areas, <c>voxels.cell_size</c> (default 3.0) on voxel areas, else 1.0.
    /// </summary>
    public static double AreaCellSizeOf(Definition area)
    {
        if (area.Json.TryGetProperty("terrain", out JsonElement terrainEl) && terrainEl.ValueKind == JsonValueKind.Object)
        {
            return terrainEl.TryGetProperty("cell_size", out JsonElement tcs) && tcs.ValueKind == JsonValueKind.Number && tcs.GetDouble() > 0
                ? tcs.GetDouble()
                : 4.0;
        }

        if (area.Json.TryGetProperty("voxels", out JsonElement voxelsEl) && voxelsEl.ValueKind == JsonValueKind.Object)
        {
            return voxelsEl.TryGetProperty("cell_size", out JsonElement vcs) && vcs.ValueKind == JsonValueKind.Number && vcs.GetDouble() > 0
                ? vcs.GetDouble()
                : 3.0;
        }

        return 1.0;
    }

    /// <summary>Returns the default <c>surface_set</c> of <paramref name="area"/> (<c>voxels.surfaces</c> or <c>terrain.surfaces</c>), or null.</summary>
    public static Definition? DefaultSurfaceSetOf(RuleSet rules, Definition area)
    {
        if (area.Json.TryGetProperty("voxels", out _))
        {
            if (VoxelAreaResolver.SurfaceSetOf(rules, area) is Definition voxSurf)
            {
                return voxSurf;
            }
        }

        if (area.Json.TryGetProperty("terrain", out _))
        {
            if (rules.TryReference(area, "$.terrain.surfaces") is Definition terrSurf)
            {
                return terrSurf;
            }
        }

        return null;
    }

    /// <summary>Evaluates whether a placed cube-object part should be visually hidden given active cutaway roofs, camera yaw, and party story.</summary>
    public static bool IsPartHidden(
        ResolvedCubeStructurePart part,
        IReadOnlySet<string>? activeCutawayRoofs,
        double cameraYawDegrees,
        int partyStory = 0) =>
        CompiledPlaceMesh.IsCutawayHidden(
            part.CutawayRoofId,
            part.CutawayRole,
            part.CutawayStory,
            part.CutawayFacing,
            startsHidden: false,
            activeCutawayRoofs,
            cameraYawDegrees,
            partyStory);

    /// <summary>Validates <c>area.cube_objects[]</c> entries, references, cutaway roof IDs, surface names, and numeric bounds.</summary>
    public static void CheckArea(RuleSet rules, Definition area, Action<ModuleDiagnostic> report)
    {
        if (!area.Json.TryGetProperty("cube_objects", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        void Error(string path, string message)
        {
            (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
            report(new ModuleDiagnostic("area.cube_objects", message, module, file, jsonPath));
        }

        HashSet<string> declaredRoofs = new(StringComparer.Ordinal);
        if (area.Json.TryGetProperty("roofs", out JsonElement roofsEl) && roofsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement r in roofsEl.EnumerateArray())
            {
                if (r.TryGetProperty("id", out JsonElement rIdEl) && rIdEl.ValueKind == JsonValueKind.String)
                {
                    declaredRoofs.Add(rIdEl.GetString()!);
                }
            }
        }

        Definition? areaDefaultSurfaces = DefaultSurfaceSetOf(rules, area);
        HashSet<string> seenIds = new(StringComparer.Ordinal);

        void CheckMaterialsAndSkirt(JsonElement owner, string ownerPath, Definition? surfaceSet)
        {
            if (surfaceSet is null || !surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfMap))
            {
                return;
            }

            if (owner.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty entry in matsEl.EnumerateObject())
                {
                    string target = entry.Value.GetString()!;
                    if (!surfMap.TryGetProperty(target, out _))
                    {
                        Error($"{ownerPath}.materials.{entry.Name}", $"'{target}' is not a surface of {surfaceSet.QualifiedId}.");
                    }
                }
            }

            if (owner.TryGetProperty("skirt_surface", out JsonElement skSurfEl) && skSurfEl.ValueKind == JsonValueKind.String)
            {
                string skirtName = skSurfEl.GetString()!;
                if (!surfMap.TryGetProperty(skirtName, out _))
                {
                    Error($"{ownerPath}.skirt_surface", $"'{skirtName}' is not a surface of {surfaceSet.QualifiedId}.");
                }
            }
        }

        void CheckCutaway(JsonElement cutEl, string cutPath, string? inheritedRoof)
        {
            string? roofId = cutEl.TryGetProperty("roof", out JsonElement crEl) && crEl.ValueKind == JsonValueKind.String
                ? crEl.GetString()
                : inheritedRoof;
            if (string.IsNullOrWhiteSpace(roofId))
            {
                Error($"{cutPath}.roof", "Cutaway binding requires \"roof\" matching an entry in area.roofs[].id (or a default \"roof\" on the parent cube_objects entry).");
            }
            else if (!declaredRoofs.Contains(roofId))
            {
                Error($"{cutPath}.roof",
                    $"Cutaway roof '{roofId}' does not match any entry in area.roofs[] (declared: {(declaredRoofs.Count == 0 ? "none" : string.Join(", ", declaredRoofs.OrderBy(x => x, StringComparer.Ordinal)))}).");
            }

            if (cutEl.TryGetProperty("story", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number && stEl.GetInt32() < 0)
            {
                Error($"{cutPath}.story", "cutaway.story must be >= 0.");
            }
        }

        int idx = 0;
        foreach (JsonElement entry in listEl.EnumerateArray())
        {
            string entryPath = $"$.cube_objects[{idx}]";
            string id = entry.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()!
                : $"cube_obj_{idx}";
            if (string.IsNullOrWhiteSpace(id))
            {
                Error($"{entryPath}.id", "cube_objects entry id must be non-empty.");
            }
            else if (!seenIds.Add(id))
            {
                Error($"{entryPath}.id", $"Duplicate cube_objects id '{id}' in area '{area.Id}'.");
            }

            if (entry.TryGetProperty("scale", out JsonElement scEl) && scEl.GetDouble() <= 0)
            {
                Error($"{entryPath}.scale", "scale must be > 0.");
            }

            if (entry.TryGetProperty("skirt_depth", out JsonElement sdEl) && sdEl.GetDouble() < 0)
            {
                Error($"{entryPath}.skirt_depth", "skirt_depth must be >= 0.");
            }

            string? parentRoof = null;
            if (entry.TryGetProperty("roof", out JsonElement parentRoofEl) && parentRoofEl.ValueKind == JsonValueKind.String)
            {
                parentRoof = parentRoofEl.GetString()!;
                if (string.IsNullOrWhiteSpace(parentRoof) || !declaredRoofs.Contains(parentRoof))
                {
                    Error($"{entryPath}.roof",
                        $"Roof '{parentRoof}' does not match any entry in area.roofs[] (declared: {(declaredRoofs.Count == 0 ? "none" : string.Join(", ", declaredRoofs.OrderBy(x => x, StringComparer.Ordinal)))}).");
                }
            }

            Definition? parentSurfaces = rules.TryReference(area, $"{entryPath}.surfaces") ?? areaDefaultSurfaces;
            Dictionary<string, string>? parentMaterials = ReadMaterialMap(entry);
            CheckMaterialsAndSkirt(entry, entryPath, parentSurfaces);

            bool hasSingle = entry.TryGetProperty("cube_object", out _);
            bool hasParts = entry.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array;
            if (hasSingle == hasParts)
            {
                Error(entryPath, "Specify either \"cube_object\" (single asset) or \"parts\" (composite building), not both or neither.");
            }
            else if (hasSingle)
            {
                if (rules.TryReference(area, $"{entryPath}.cube_object") is Definition singleAsset)
                {
                    CheckModelSurfacesAgainstPalette(
                        rules,
                        singleAsset,
                        parentSurfaces,
                        parentMaterials,
                        "materials",
                        msg => Error($"{entryPath}.cube_object", msg));
                }

                if (entry.TryGetProperty("cutaway", out JsonElement cutEl) && cutEl.ValueKind == JsonValueKind.Object)
                {
                    CheckCutaway(cutEl, $"{entryPath}.cutaway", parentRoof);
                }
            }
            else
            {
                if (entry.TryGetProperty("cutaway", out _))
                {
                    Error($"{entryPath}.cutaway", "Composite cube_objects entries with \"parts\" must declare \"cutaway\" on individual parts (set \"roof\" on the parent to share one roof ID).");
                }

                if (partsEl.GetArrayLength() == 0)
                {
                    Error($"{entryPath}.parts", "parts must contain at least one cube_object part.");
                }

                HashSet<string> partIds = new(StringComparer.Ordinal);
                int pIdx = 0;
                foreach (JsonElement partEl in partsEl.EnumerateArray())
                {
                    string partPath = $"{entryPath}.parts[{pIdx}]";
                    string partId = partEl.TryGetProperty("id", out JsonElement pIdEl) && pIdEl.ValueKind == JsonValueKind.String
                        ? pIdEl.GetString()!
                        : $"part_{pIdx}";
                    if (string.IsNullOrWhiteSpace(partId))
                    {
                        Error($"{partPath}.id", "Part id must be non-empty.");
                    }
                    else if (!partIds.Add(partId))
                    {
                        Error($"{partPath}.id", $"Duplicate part id '{partId}' inside cube_objects entry '{id}'.");
                    }

                    if (partEl.TryGetProperty("offset", out _) && partEl.TryGetProperty("offset_metres", out _))
                    {
                        Error(partPath, "Specify at most one of \"offset\" (in Tales cells) or \"offset_metres\" (in metres) on a part.");
                    }

                    if (partEl.TryGetProperty("scale", out JsonElement pScEl) && pScEl.GetDouble() <= 0)
                    {
                        Error($"{partPath}.scale", "Part scale must be > 0.");
                    }

                    if (partEl.TryGetProperty("skirt_depth", out JsonElement pSdEl) && pSdEl.GetDouble() < 0)
                    {
                        Error($"{partPath}.skirt_depth", "Part skirt_depth must be >= 0.");
                    }

                    Definition? partSurfaces = rules.TryReference(area, $"{partPath}.surfaces") ?? parentSurfaces;
                    CheckMaterialsAndSkirt(partEl, partPath, partSurfaces);

                    if (rules.TryReference(area, $"{partPath}.cube_object") is Definition partAsset)
                    {
                        IReadOnlyDictionary<string, string>? mergedMats = MergeMaterials(parentMaterials, ReadMaterialMap(partEl));
                        CheckModelSurfacesAgainstPalette(
                            rules,
                            partAsset,
                            partSurfaces,
                            mergedMats,
                            "materials",
                            msg => Error($"{partPath}.cube_object", msg));
                    }

                    if (partEl.TryGetProperty("cutaway", out JsonElement pCutEl) && pCutEl.ValueKind == JsonValueKind.Object)
                    {
                        CheckCutaway(pCutEl, $"{partPath}.cutaway", parentRoof);
                    }

                    pIdx++;
                }
            }

            idx++;
        }
    }

    /// <summary>
    /// Resolves all active <c>area.cube_objects[]</c> structures with terrain anchoring, multi-tile part offsets,
    /// cutaway metadata, and foundation skirt depths.
    /// </summary>
    public static IReadOnlyList<ResolvedCubeStructure> Resolve(
        Definition area,
        RuleSet rules,
        CampaignRunner? runner = null,
        AreaTerrain? terrain = null)
    {
        if (!area.Json.TryGetProperty("cube_objects", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array || listEl.GetArrayLength() == 0)
        {
            return [];
        }

        terrain ??= runner is not null && area.Json.TryGetProperty("terrain", out _)
            ? AreaTerrain.Of(rules, runner, area)
            : null;
        double areaCellSize = AreaCellSizeOf(area);
        Definition? areaDefaultSurfaces = DefaultSurfaceSetOf(rules, area);

        List<ResolvedCubeStructure> structures = [];
        int count = listEl.GetArrayLength();
        for (int idx = 0; idx < count; idx++)
        {
            JsonElement entry = listEl[idx];
            string entryPath = $"$.cube_objects[{idx}]";
            bool entryHasWhen = entry.TryGetProperty("when", out _);
            if (runner is not null && entryHasWhen && !runner.IsTrue(area, $"{entryPath}.when"))
            {
                continue;
            }

            string id = entry.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()!
                : $"cube_obj_{idx}";
            JsonElement posEl = entry.GetProperty("pos");
            SpatialVec3 rawPos = new(posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
            float parentYawDeg = entry.TryGetProperty("yaw", out JsonElement yawEl) ? (float)yawEl.GetDouble() : 0f;
            float parentScale = entry.TryGetProperty("scale", out JsonElement scaleEl) ? MathF.Max(0.01f, (float)scaleEl.GetDouble()) : 1f;
            bool groundSnap = entry.TryGetProperty("ground_snap", out JsonElement snapEl) && snapEl.GetBoolean();
            string groundAnchor = entry.TryGetProperty("ground_anchor", out JsonElement ancEl) && ancEl.ValueKind == JsonValueKind.String
                ? ancEl.GetString()!
                : "center";
            bool parentGroundSkirt = entry.TryGetProperty("ground_skirt", out JsonElement skirtEl) && skirtEl.GetBoolean();
            double parentSkirtDepth = entry.TryGetProperty("skirt_depth", out JsonElement sdEl) ? Math.Max(0.0, sdEl.GetDouble()) : 0.0;
            string? parentSkirtSurface = entry.TryGetProperty("skirt_surface", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.String
                ? ssEl.GetString()
                : null;
            Definition? parentSurfaces = rules.TryReference(area, $"{entryPath}.surfaces") ?? areaDefaultSurfaces;
            Dictionary<string, string>? parentMaterials = ReadMaterialMap(entry);
            string? parentRoof = entry.TryGetProperty("roof", out JsonElement prEl) && prEl.ValueKind == JsonValueKind.String ? prEl.GetString() : null;
            bool? parentSolid = entry.TryGetProperty("solid", out JsonElement psEl) && psEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? psEl.GetBoolean()
                : null;
            string? parentSurface = entry.TryGetProperty("surface", out JsonElement psfEl) && psfEl.ValueKind == JsonValueKind.String
                ? psfEl.GetString()
                : null;

            Quaternion parentRot = YawQuaternion(parentYawDeg);

            // Gather all authored part specs (including currently inactive guarded parts) so the structure's
            // shared terrain-anchoring footprint and skirt depth remain stable when part-level `when` guards toggle.
            List<PendingPart> pending = [];
            if (entry.TryGetProperty("cube_object", out _))
            {
                if (rules.TryReference(area, $"{entryPath}.cube_object") is Definition asset)
                {
                    ReadCutaway(entry, parentRoof, out string? cutRoof, out string? cutRole, out int? cutStory, out Facing? cutFacing);
                    bool defaultSolid = DefaultSolidForRole(cutRole);
                    bool solid = parentSolid ?? defaultSolid;
                    bool skirtOn = parentGroundSkirt || parentSkirtDepth > 0.0;
                    pending.Add(new PendingPart(
                        AuthoredPartIndex: 0,
                        IsConditional: entryHasWhen,
                        IsActive: true,
                        PartId: "main",
                        Asset: asset,
                        Model: rules.ModuleRules.CubeObjects.GetValueOrDefault(asset),
                        SurfaceSet: parentSurfaces,
                        Materials: parentMaterials,
                        LocalOffsetEngine: Vector3.Zero,
                        TotalYawDeg: parentYawDeg,
                        TotalScale: parentScale,
                        Solid: solid,
                        SurfaceId: parentSurface,
                        CutawayRoofId: cutRoof,
                        CutawayRole: cutRole,
                        CutawayStory: cutStory,
                        CutawayFacing: cutFacing,
                        SkirtEnabled: skirtOn,
                        SkirtDepthMetres: parentSkirtDepth,
                        SkirtSurface: parentSkirtSurface));
                }
            }
            else if (entry.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
            {
                int pCount = partsEl.GetArrayLength();
                for (int pIdx = 0; pIdx < pCount; pIdx++)
                {
                    JsonElement partEl = partsEl[pIdx];
                    string partPath = $"{entryPath}.parts[{pIdx}]";
                    bool partHasWhen = partEl.TryGetProperty("when", out _);
                    bool partActive = runner is null || !partHasWhen || runner.IsTrue(area, $"{partPath}.when");

                    if (rules.TryReference(area, $"{partPath}.cube_object") is not Definition asset)
                    {
                        continue;
                    }

                    string partId = partEl.TryGetProperty("id", out JsonElement pidEl) && pidEl.ValueKind == JsonValueKind.String
                        ? pidEl.GetString()!
                        : $"part_{pIdx}";
                    Vector3 localTales = Vector3.Zero;
                    if (partEl.TryGetProperty("offset", out JsonElement offEl) && offEl.GetArrayLength() >= 3)
                    {
                        localTales = new Vector3((float)offEl[0].GetDouble(), (float)offEl[1].GetDouble(), (float)offEl[2].GetDouble());
                    }
                    else if (partEl.TryGetProperty("offset_metres", out JsonElement offMEl) && offMEl.GetArrayLength() >= 3)
                    {
                        float inv = (float)(1.0 / Math.Max(0.001, areaCellSize));
                        localTales = new Vector3((float)offMEl[0].GetDouble() * inv, (float)offMEl[1].GetDouble() * inv, (float)offMEl[2].GetDouble() * inv);
                    }

                    // Convert local Tales (X east, Y south, Z up) -> local Engine (X, Z, Y), scaled and rotated by parent.
                    Vector3 localEngine = Vector3.Transform(
                        new Vector3(localTales.X, localTales.Z, localTales.Y) * parentScale,
                        parentRot);

                    float partYaw = partEl.TryGetProperty("yaw", out JsonElement pyEl) ? (float)pyEl.GetDouble() : 0f;
                    float partScale = partEl.TryGetProperty("scale", out JsonElement pscEl) ? MathF.Max(0.01f, (float)pscEl.GetDouble()) : 1f;
                    Definition? partSurfaces = rules.TryReference(area, $"{partPath}.surfaces") ?? parentSurfaces;
                    IReadOnlyDictionary<string, string>? partMats = MergeMaterials(parentMaterials, ReadMaterialMap(partEl));
                    ReadCutaway(partEl, parentRoof, out string? cutRoof, out string? cutRole, out int? cutStory, out Facing? cutFacing);
                    bool solid;
                    if (partEl.TryGetProperty("solid", out JsonElement pSolEl) && pSolEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        solid = pSolEl.GetBoolean();
                    }
                    else if (cutRole is "roof" or "front_wall_stub")
                    {
                        solid = false;
                    }
                    else
                    {
                        solid = parentSolid ?? true;
                    }

                    string? partSurface = partEl.TryGetProperty("surface", out JsonElement psf) && psf.ValueKind == JsonValueKind.String
                        ? psf.GetString()
                        : parentSurface;

                    bool hasExplicitSkirt = partEl.TryGetProperty("ground_skirt", out JsonElement pSkEl) && pSkEl.ValueKind is JsonValueKind.True or JsonValueKind.False;
                    bool hasExplicitSkirtDepth = partEl.TryGetProperty("skirt_depth", out JsonElement pSdEl) && pSdEl.ValueKind == JsonValueKind.Number;
                    bool isCutawayPart = cutRole is not null;
                    bool skirtEnabled = hasExplicitSkirt
                        ? pSkEl.GetBoolean()
                        : (!isCutawayPart && parentGroundSkirt);
                    double skirtDepth = hasExplicitSkirtDepth
                        ? Math.Max(0.0, pSdEl.GetDouble())
                        : (skirtEnabled ? parentSkirtDepth : 0.0);
                    if (skirtDepth > 0.0)
                    {
                        skirtEnabled = true;
                    }

                    string? skirtSurf = partEl.TryGetProperty("skirt_surface", out JsonElement pssEl) && pssEl.ValueKind == JsonValueKind.String
                        ? pssEl.GetString()
                        : parentSkirtSurface;

                    pending.Add(new PendingPart(
                        AuthoredPartIndex: pIdx,
                        IsConditional: entryHasWhen || partHasWhen,
                        IsActive: partActive,
                        PartId: partId,
                        Asset: asset,
                        Model: rules.ModuleRules.CubeObjects.GetValueOrDefault(asset),
                        SurfaceSet: partSurfaces,
                        Materials: partMats,
                        LocalOffsetEngine: localEngine,
                        TotalYawDeg: parentYawDeg + partYaw,
                        TotalScale: parentScale * partScale,
                        Solid: solid,
                        SurfaceId: partSurface,
                        CutawayRoofId: cutRoof,
                        CutawayRole: cutRole,
                        CutawayStory: cutStory,
                        CutawayFacing: cutFacing,
                        SkirtEnabled: skirtEnabled,
                        SkirtDepthMetres: skirtDepth,
                        SkirtSurface: skirtSurf));
                }
            }

            if (pending.Count == 0 || !pending.Any(p => p.IsActive))
            {
                continue;
            }

            // Compute world XZ footprint across all parts to anchor sloped terrain and size foundation skirts.
            double minWx = double.PositiveInfinity;
            double maxWx = double.NegativeInfinity;
            double minWy = double.PositiveInfinity;
            double maxWy = double.NegativeInfinity;
            foreach (PendingPart p in pending)
            {
                double cubeCells = p.Model is not null
                    ? p.Model.CellSize / Math.Max(0.001, areaCellSize) * p.TotalScale
                    : 0.0;
                Quaternion rot = YawQuaternion(p.TotalYawDeg);
                Vector3 partOriginXZ = new((float)rawPos.X + p.LocalOffsetEngine.X, 0f, (float)rawPos.Y + p.LocalOffsetEngine.Z);
                if (p.Model is not null && p.Model.Bodies.Count > 0)
                {
                    foreach (CubeObjectBodyData body in p.Model.Bodies)
                    {
                        float x0 = (float)(body.CornerX * cubeCells);
                        float x1 = (float)((body.CornerX + body.SizeX) * cubeCells);
                        float z0 = (float)(body.CornerZ * cubeCells);
                        float z1 = (float)((body.CornerZ + body.SizeZ) * cubeCells);
                        ExpandXZ(partOriginXZ + Vector3.Transform(new Vector3(x0, 0f, z0), rot), ref minWx, ref maxWx, ref minWy, ref maxWy);
                        ExpandXZ(partOriginXZ + Vector3.Transform(new Vector3(x1, 0f, z0), rot), ref minWx, ref maxWx, ref minWy, ref maxWy);
                        ExpandXZ(partOriginXZ + Vector3.Transform(new Vector3(x0, 0f, z1), rot), ref minWx, ref maxWx, ref minWy, ref maxWy);
                        ExpandXZ(partOriginXZ + Vector3.Transform(new Vector3(x1, 0f, z1), rot), ref minWx, ref maxWx, ref minWy, ref maxWy);
                    }
                }
                else
                {
                    ExpandXZ(partOriginXZ, ref minWx, ref maxWx, ref minWy, ref maxWy);
                }
            }

            if (!double.IsFinite(minWx))
            {
                minWx = maxWx = rawPos.X;
                minWy = maxWy = rawPos.Y;
            }

            double anchorZ = 0.0;
            double minFootprintZ = rawPos.Z;
            if (groundSnap && terrain is not null)
            {
                double midX = (minWx + maxWx) * 0.5;
                double midY = (minWy + maxWy) * 0.5;
                ReadOnlySpan<(double X, double Y)> samples =
                [
                    (rawPos.X, rawPos.Y),
                    (minWx, minWy),
                    (maxWx, minWy),
                    (minWx, maxWy),
                    (maxWx, maxWy),
                    (midX, minWy),
                    (midX, maxWy),
                    (minWx, midY),
                    (maxWx, midY),
                ];

                double centerH = terrain.GroundAt(rawPos.X, rawPos.Y);
                double minH = double.PositiveInfinity;
                double maxH = double.NegativeInfinity;
                double sumH = 0.0;
                for (int s = 0; s < samples.Length; s++)
                {
                    double h = terrain.GroundAt(samples[s].X, samples[s].Y);
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                    sumH += h;
                }

                anchorZ = groundAnchor switch
                {
                    "max" => maxH,
                    "min" => minH,
                    "average" => sumH / samples.Length,
                    _ => centerH,
                };
                minFootprintZ = minH;
            }

            SpatialVec3 anchoredPos = rawPos with { Z = rawPos.Z + anchorZ };
            Vector3 baseEngine = new((float)anchoredPos.X, (float)anchoredPos.Z, (float)anchoredPos.Y);

            List<ResolvedCubeStructurePart> resolvedParts = new(pending.Count);
            foreach (PendingPart p in pending)
            {
                if (!p.IsActive)
                {
                    continue;
                }
                double cubeCells = p.Model is not null
                    ? p.Model.CellSize / Math.Max(0.001, areaCellSize) * p.TotalScale
                    : 0.03125 / Math.Max(0.001, areaCellSize) * p.TotalScale;
                Vector3 partWorldOrigin = baseEngine + p.LocalOffsetEngine;
                Quaternion partRot = YawQuaternion(p.TotalYawDeg);

                int extraSkirtRows = 0;
                if (p.SkirtEnabled && cubeCells > 1e-6)
                {
                    double explicitDropCells = p.SkirtDepthMetres / Math.Max(0.001, areaCellSize);
                    double autoDropCells = 0.0;
                    if (groundSnap && terrain is not null)
                    {
                        double partBaseWorldY = partWorldOrigin.Y;
                        if (p.Model is not null && TryFindModelMinSolidCubeY(p.Model, out int minCubeY))
                        {
                            partBaseWorldY += minCubeY * cubeCells;
                        }

                        double terrainGap = Math.Max(0.0, partBaseWorldY - minFootprintZ);
                        autoDropCells = terrainGap + (DefaultSkirtEmbedMetres / Math.Max(0.001, areaCellSize));
                    }

                    double dropCells = Math.Max(explicitDropCells, autoDropCells);
                    if (dropCells > 1e-5)
                    {
                        extraSkirtRows = Math.Clamp((int)Math.Ceiling(dropCells / cubeCells), 1, MaxSkirtRows);
                    }
                }

                resolvedParts.Add(new ResolvedCubeStructurePart(
                    StructureId: id,
                    PartId: p.PartId,
                    Asset: p.Asset,
                    Model: p.Model,
                    SurfaceSet: p.SurfaceSet,
                    Materials: p.Materials,
                    WorldOriginEngine: partWorldOrigin,
                    WorldRotation: partRot,
                    TotalYawDegrees: p.TotalYawDeg,
                    TotalScale: p.TotalScale,
                    CubeSizeInCells: cubeCells,
                    Solid: p.Solid,
                    SurfaceId: p.SurfaceId,
                    CutawayRoofId: p.CutawayRoofId,
                    CutawayRole: p.CutawayRole,
                    CutawayStory: p.CutawayStory,
                    CutawayFacing: p.CutawayFacing,
                    ExtraSkirtRows: extraSkirtRows,
                    SkirtSurface: p.SkirtSurface,
                    AuthoredPartIndex: p.AuthoredPartIndex,
                    IsConditional: p.IsConditional,
                    CollisionPartId: p.IsConditional ? PartCollisionId(idx, p.AuthoredPartIndex) : 0UL));
            }

            structures.Add(new ResolvedCubeStructure(id, idx, anchoredPos, minWx, minWy, maxWx, maxWy, resolvedParts));
        }

        return structures;
    }

    /// <summary>
    /// Greedy-meshes every solid <c>area.cube_objects[]</c> part (plus its extruded foundation skirt)
    /// into Engine-axis static collision triangles so players walk cleanly through doorways while colliding with walls.
    /// </summary>
    public static void AppendCollisionParts(
        Definition area,
        RuleSet rules,
        CampaignRunner? runner,
        AreaTerrain? terrain,
        (int X, int Y)? terrainPatchCenter,
        int terrainPatchHalfExtent,
        List<SpatialVec3> vertices,
        List<SpatialTriangle> triangles,
        List<SpatialCollisionPart> parts)
    {
        if (!HasStructures(area))
        {
            return;
        }

        IReadOnlyList<ResolvedCubeStructure> structures = Resolve(area, rules, runner, terrain);
        if (structures.Count == 0)
        {
            return;
        }

        bool filterPatch = terrainPatchCenter is not null && terrainPatchHalfExtent > 0;
        double patchMinX = filterPatch ? terrainPatchCenter!.Value.X - terrainPatchHalfExtent - 4.0 : double.NegativeInfinity;
        double patchMaxX = filterPatch ? terrainPatchCenter!.Value.X + terrainPatchHalfExtent + 4.0 : double.PositiveInfinity;
        double patchMinY = filterPatch ? terrainPatchCenter!.Value.Y - terrainPatchHalfExtent - 4.0 : double.NegativeInfinity;
        double patchMaxY = filterPatch ? terrainPatchCenter!.Value.Y + terrainPatchHalfExtent + 4.0 : double.PositiveInfinity;

        foreach (ResolvedCubeStructure structure in structures)
        {
            if (filterPatch
                && (structure.MaxWorldX < patchMinX || structure.MinWorldX > patchMaxX
                    || structure.MaxWorldY < patchMinY || structure.MinWorldY > patchMaxY))
            {
                continue;
            }

            foreach (ResolvedCubeStructurePart part in structure.Parts)
            {
                if (!part.Solid || part.Model is null)
                {
                    continue;
                }

                uint vStart = (uint)vertices.Count;
                uint tStart = (uint)triangles.Count;
                AppendPartCollision(part, vertices, triangles);
                uint vCount = (uint)vertices.Count - vStart;
                uint tCount = (uint)triangles.Count - tStart;
                if (vCount > 0 && tCount > 0)
                {
                    parts.Add(new SpatialCollisionPart(vStart, vCount, tStart, tCount, part.SurfaceId, part.CollisionPartId));
                }
            }
        }
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="area"/> declares any <c>when</c>-guarded <c>area.cube_objects[]</c> entry or part.</summary>
    public static bool HasConditionalStructures(Definition? area)
    {
        if (area is null || !area.Json.TryGetProperty("cube_objects", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement entry in listEl.EnumerateArray())
        {
            if (entry.TryGetProperty("when", out _))
            {
                return true;
            }

            if (entry.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement part in partsEl.EnumerateArray())
                {
                    if (part.TryGetProperty("when", out _))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates which <c>when</c>-guarded solid <c>area.cube_objects[]</c> parts are currently active for
    /// incremental <c>ISpatialSession.ApplyCollisionResidency</c> synchronization.
    /// </summary>
    public static HashSet<(int StructureIndex, int PartIndex)> ActiveConditionalSolidPartKeys(Definition area, CampaignRunner runner)
    {
        HashSet<(int StructureIndex, int PartIndex)> active = [];
        if (!area.Json.TryGetProperty("cube_objects", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return active;
        }

        int count = listEl.GetArrayLength();
        for (int idx = 0; idx < count; idx++)
        {
            JsonElement entry = listEl[idx];
            string entryPath = $"$.cube_objects[{idx}]";
            bool entryHasWhen = entry.TryGetProperty("when", out _);
            if (entryHasWhen && !runner.IsTrue(area, $"{entryPath}.when"))
            {
                continue;
            }

            bool? parentSolid = entry.TryGetProperty("solid", out JsonElement psEl) && psEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? psEl.GetBoolean()
                : null;

            if (entry.TryGetProperty("cube_object", out _))
            {
                if (!entryHasWhen)
                {
                    continue;
                }

                ReadCutaway(entry, null, out _, out string? cutRole, out _, out _);
                bool solid = parentSolid ?? DefaultSolidForRole(cutRole);
                if (solid)
                {
                    active.Add((idx, 0));
                }
            }
            else if (entry.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
            {
                int pCount = partsEl.GetArrayLength();
                for (int pIdx = 0; pIdx < pCount; pIdx++)
                {
                    JsonElement partEl = partsEl[pIdx];
                    bool partHasWhen = partEl.TryGetProperty("when", out _);
                    if (!entryHasWhen && !partHasWhen)
                    {
                        continue;
                    }

                    if (partHasWhen && !runner.IsTrue(area, $"{entryPath}.parts[{pIdx}].when"))
                    {
                        continue;
                    }

                    ReadCutaway(partEl, null, out _, out string? cutRole, out _, out _);
                    bool solid;
                    if (partEl.TryGetProperty("solid", out JsonElement pSolEl) && pSolEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        solid = pSolEl.GetBoolean();
                    }
                    else if (cutRole is "roof" or "front_wall_stub")
                    {
                        solid = false;
                    }
                    else
                    {
                        solid = parentSolid ?? true;
                    }

                    if (solid)
                    {
                        active.Add((idx, pIdx));
                    }
                }
            }
        }

        return active;
    }

    /// <summary>
    /// Builds an incremental <see cref="SpatialCollisionResidency"/> toggling ONLY <c>when</c>-guarded
    /// solid <c>area.cube_objects[]</c> parts whose guard evaluation changed since <paramref name="previousActive"/>,
    /// avoiding a full-area <c>ReplaceCollision</c> rebuild.
    /// </summary>
    public static SpatialCollisionResidency? BuildConditionalResidencyUpdate(
        Definition area,
        RuleSet rules,
        CampaignRunner runner,
        AreaTerrain? terrain,
        (int X, int Y)? terrainPatchCenter,
        int terrainPatchHalfExtent,
        IReadOnlySet<(int StructureIndex, int PartIndex)> previousActive,
        out HashSet<(int StructureIndex, int PartIndex)> currentActive)
    {
        currentActive = ActiveConditionalSolidPartKeys(area, runner);
        if (currentActive.SetEquals(previousActive))
        {
            return null;
        }

        List<ulong> removes = [];
        foreach ((int sIdx, int pIdx) key in previousActive)
        {
            if (!currentActive.Contains(key))
            {
                removes.Add(PartCollisionId(key.sIdx, key.pIdx));
            }
        }

        HashSet<(int StructureIndex, int PartIndex)> toAdd = [];
        foreach ((int sIdx, int pIdx) key in currentActive)
        {
            if (!previousActive.Contains(key))
            {
                toAdd.Add(key);
            }
        }

        List<SpatialVec3> verts = [];
        List<SpatialTriangle> tris = [];
        List<SpatialCollisionPart> upserts = [];

        if (toAdd.Count > 0)
        {
            IReadOnlyList<ResolvedCubeStructure> structures = Resolve(area, rules, runner, terrain);
            bool filterPatch = terrainPatchCenter is not null && terrainPatchHalfExtent > 0;
            double patchMinX = filterPatch ? terrainPatchCenter!.Value.X - terrainPatchHalfExtent - 4.0 : double.NegativeInfinity;
            double patchMaxX = filterPatch ? terrainPatchCenter!.Value.X + terrainPatchHalfExtent + 4.0 : double.PositiveInfinity;
            double patchMinY = filterPatch ? terrainPatchCenter!.Value.Y - terrainPatchHalfExtent - 4.0 : double.NegativeInfinity;
            double patchMaxY = filterPatch ? terrainPatchCenter!.Value.Y + terrainPatchHalfExtent + 4.0 : double.PositiveInfinity;

            foreach (ResolvedCubeStructure structure in structures)
            {
                if (filterPatch
                    && (structure.MaxWorldX < patchMinX || structure.MinWorldX > patchMaxX
                        || structure.MaxWorldY < patchMinY || structure.MinWorldY > patchMaxY))
                {
                    continue;
                }

                foreach (ResolvedCubeStructurePart part in structure.Parts)
                {
                    if (!part.Solid || part.Model is null || part.CollisionPartId == 0UL
                        || !toAdd.Contains((structure.AuthoredIndex, part.AuthoredPartIndex)))
                    {
                        continue;
                    }

                    uint vStart = (uint)verts.Count;
                    uint tStart = (uint)tris.Count;
                    AppendPartCollision(part, verts, tris);
                    uint vCount = (uint)verts.Count - vStart;
                    uint tCount = (uint)tris.Count - tStart;
                    if (vCount > 0 && tCount > 0)
                    {
                        upserts.Add(new SpatialCollisionPart(vStart, vCount, tStart, tCount, part.SurfaceId, part.CollisionPartId));
                    }
                }
            }
        }

        return upserts.Count > 0 || removes.Count > 0
            ? new SpatialCollisionResidency(verts, tris, upserts, removes)
            : null;
    }

    /// <summary>Finds the minimum model-space cube Y coordinate of any solid cell across all bodies of <paramref name="model"/>.</summary>
    public static bool TryFindModelMinSolidCubeY(CubeObjectData model, out int minCubeY)
    {
        minCubeY = int.MaxValue;
        foreach (CubeObjectBodyData body in model.Bodies)
        {
            if (TryFindBodyMinSolidY(body, out int localMinY))
            {
                int worldCubeY = body.CornerY + localMinY;
                if (worldCubeY < minCubeY)
                {
                    minCubeY = worldCubeY;
                }
            }
        }

        return minCubeY != int.MaxValue;
    }

    /// <summary>Finds the minimum local Y coordinate (0..SizeY-1) containing any non-empty cell in <paramref name="body"/>.</summary>
    public static bool TryFindBodyMinSolidY(CubeObjectBodyData body, out int localMinY)
    {
        localMinY = int.MaxValue;
        int sx = (int)body.SizeX;
        int sy = (int)body.SizeY;
        if (sx <= 0 || sy <= 0 || body.SizeZ == 0)
        {
            return false;
        }

        int layerSize = sx * sy;
        int cursor = 0;
        foreach ((uint count, uint look) in body.Runs)
        {
            if (look == 0)
            {
                cursor += (int)count;
                continue;
            }

            // Every cell in [cursor .. cursor + count - 1] is solid; find the minimum y across the run.
            int remaining = (int)count;
            int idx = cursor;
            while (remaining > 0)
            {
                int inLayer = idx % layerSize;
                int y = inLayer / sx;
                if (y < localMinY)
                {
                    localMinY = y;
                    if (localMinY == 0)
                    {
                        return true;
                    }
                }

                // Jump to the next row (or z-slice) to stay O(runs + rows) instead of per-voxel.
                int toRowEnd = sx - (inLayer % sx);
                int step = Math.Min(remaining, toRowEnd);
                idx += step;
                remaining -= step;
            }

            cursor += (int)count;
        }

        return localMinY != int.MaxValue;
    }

    private static void AppendPartCollision(
        ResolvedCubeStructurePart part,
        List<SpatialVec3> verts,
        List<SpatialTriangle> tris)
    {
        CubeObjectData model = part.Model!;
        float cubeSize = (float)part.CubeSizeInCells;
        int modelMinCubeY = 0;
        bool hasSkirt = part.ExtraSkirtRows > 0 && TryFindModelMinSolidCubeY(model, out modelMinCubeY);
        int skirtThresholdCubeY = hasSkirt ? modelMinCubeY + 1 : int.MinValue;

        foreach (CubeObjectBodyData body in model.Bodies)
        {
            int sx = (int)body.SizeX;
            int sy = (int)body.SizeY;
            int sz = (int)body.SizeZ;
            if (sx <= 0 || sy <= 0 || sz <= 0)
            {
                continue;
            }

            bool[] occupied = ExpandOccupancy(body, out int solidCount, out int localMinY);
            if (solidCount == 0)
            {
                continue;
            }

            GreedyMeshBody(body, occupied, sx, sy, sz, cubeSize, part.WorldOriginEngine, part.WorldRotation, verts, tris);

            // Extrude matching foundation skirt collision below base-touching bodies so players cannot slip underneath on slopes.
            if (hasSkirt && (body.CornerY + localMinY) <= skirtThresholdCubeY)
            {
                AppendSkirtCollision(body, occupied, sx, sy, sz, localMinY, part.ExtraSkirtRows, cubeSize, part.WorldOriginEngine, part.WorldRotation, verts, tris);
            }
        }
    }

    private static bool[] ExpandOccupancy(CubeObjectBodyData body, out int solidCount, out int localMinY)
    {
        int sx = (int)body.SizeX;
        int sy = (int)body.SizeY;
        int sz = (int)body.SizeZ;
        int total = sx * sy * sz;
        bool[] occupied = new bool[total];
        solidCount = 0;
        localMinY = int.MaxValue;
        int layerSize = sx * sy;
        int cursor = 0;

        foreach ((uint count, uint look) in body.Runs)
        {
            int n = (int)count;
            if (look != 0)
            {
                occupied.AsSpan(cursor, n).Fill(true);
                solidCount += n;
                if (localMinY > 0)
                {
                    int idx = cursor;
                    int rem = n;
                    while (rem > 0)
                    {
                        int inLayer = idx % layerSize;
                        int y = inLayer / sx;
                        if (y < localMinY)
                        {
                            localMinY = y;
                            if (localMinY == 0)
                            {
                                break;
                            }
                        }

                        int step = Math.Min(rem, sx - (inLayer % sx));
                        idx += step;
                        rem -= step;
                    }
                }
            }

            cursor += n;
        }

        return occupied;
    }

    private static void GreedyMeshBody(
        CubeObjectBodyData body,
        bool[] occupied,
        int sx,
        int sy,
        int sz,
        float cubeSize,
        Vector3 worldOrigin,
        Quaternion worldRot,
        List<SpatialVec3> verts,
        List<SpatialTriangle> tris)
    {
        int strideY = sx;
        int strideZ = sx * sy;

        bool IsSolid(int x, int y, int z) =>
            (uint)x < (uint)sx && (uint)y < (uint)sy && (uint)z < (uint)sz
            && occupied[x + (y * strideY) + (z * strideZ)];

        SpatialVec3 Pt(int gx, int gy, int gz)
        {
            Vector3 local = new(
                (body.CornerX + gx) * cubeSize,
                (body.CornerY + gy) * cubeSize,
                (body.CornerZ + gz) * cubeSize);
            Vector3 w = worldOrigin + Vector3.Transform(local, worldRot);
            return new SpatialVec3(w.X, w.Y, w.Z);
        }

        void EmitQuad(SpatialVec3 a, SpatialVec3 b, SpatialVec3 c, SpatialVec3 d)
        {
            uint i = (uint)verts.Count;
            verts.Add(a);
            verts.Add(b);
            verts.Add(c);
            verts.Add(d);
            tris.Add(new SpatialTriangle(i, i + 1, i + 2));
            tris.Add(new SpatialTriangle(i, i + 2, i + 3));
        }

        // 1. +Y (top) and -Y (bottom) slices sweeping (x in 0..sx, z in 0..sz).
        bool[] maskXZ = new bool[sx * sz];
        for (int y = 0; y < sy; y++)
        {
            // +Y faces at py = y + 1
            bool anyPos = false;
            for (int z = 0; z < sz; z++)
            {
                int row = z * sx;
                for (int x = 0; x < sx; x++)
                {
                    bool exposed = IsSolid(x, y, z) && !IsSolid(x, y + 1, z);
                    maskXZ[row + x] = exposed;
                    anyPos |= exposed;
                }
            }

            if (anyPos)
            {
                int py = y + 1;
                GreedyMerge2D(maskXZ, sx, sz, (x0, z0, w, h) =>
                    EmitQuad(Pt(x0, py, z0), Pt(x0, py, z0 + h), Pt(x0 + w, py, z0 + h), Pt(x0 + w, py, z0)));
            }

            // -Y faces at py = y
            bool anyNeg = false;
            for (int z = 0; z < sz; z++)
            {
                int row = z * sx;
                for (int x = 0; x < sx; x++)
                {
                    bool exposed = IsSolid(x, y, z) && !IsSolid(x, y - 1, z);
                    maskXZ[row + x] = exposed;
                    anyNeg |= exposed;
                }
            }

            if (anyNeg)
            {
                int py = y;
                GreedyMerge2D(maskXZ, sx, sz, (x0, z0, w, h) =>
                    EmitQuad(Pt(x0, py, z0), Pt(x0 + w, py, z0), Pt(x0 + w, py, z0 + h), Pt(x0, py, z0 + h)));
            }
        }

        // 2. -Z (north) and +Z (south) slices sweeping (x in 0..sx, y in 0..sy).
        bool[] maskXY = new bool[sx * sy];
        for (int z = 0; z < sz; z++)
        {
            // -Z faces at pz = z
            bool anyNeg = false;
            for (int y = 0; y < sy; y++)
            {
                int row = y * sx;
                for (int x = 0; x < sx; x++)
                {
                    bool exposed = IsSolid(x, y, z) && !IsSolid(x, y, z - 1);
                    maskXY[row + x] = exposed;
                    anyNeg |= exposed;
                }
            }

            if (anyNeg)
            {
                int pz = z;
                GreedyMerge2D(maskXY, sx, sy, (x0, y0, w, h) =>
                    EmitQuad(Pt(x0, y0, pz), Pt(x0, y0 + h, pz), Pt(x0 + w, y0 + h, pz), Pt(x0 + w, y0, pz)));
            }

            // +Z faces at pz = z + 1
            bool anyPos = false;
            for (int y = 0; y < sy; y++)
            {
                int row = y * sx;
                for (int x = 0; x < sx; x++)
                {
                    bool exposed = IsSolid(x, y, z) && !IsSolid(x, y, z + 1);
                    maskXY[row + x] = exposed;
                    anyPos |= exposed;
                }
            }

            if (anyPos)
            {
                int pz = z + 1;
                GreedyMerge2D(maskXY, sx, sy, (x0, y0, w, h) =>
                    EmitQuad(Pt(x0 + w, y0, pz), Pt(x0 + w, y0 + h, pz), Pt(x0, y0 + h, pz), Pt(x0, y0, pz)));
            }
        }

        // 3. -X (west) and +X (east) slices sweeping (z in 0..sz, y in 0..sy).
        bool[] maskZY = new bool[sz * sy];
        for (int x = 0; x < sx; x++)
        {
            // -X faces at px = x
            bool anyNeg = false;
            for (int y = 0; y < sy; y++)
            {
                int row = y * sz;
                for (int z = 0; z < sz; z++)
                {
                    bool exposed = IsSolid(x, y, z) && !IsSolid(x - 1, y, z);
                    maskZY[row + z] = exposed;
                    anyNeg |= exposed;
                }
            }

            if (anyNeg)
            {
                int px = x;
                GreedyMerge2D(maskZY, sz, sy, (z0, y0, w, h) =>
                    EmitQuad(Pt(px, y0, z0 + w), Pt(px, y0 + h, z0 + w), Pt(px, y0 + h, z0), Pt(px, y0, z0)));
            }

            // +X faces at px = x + 1
            bool anyPos = false;
            for (int y = 0; y < sy; y++)
            {
                int row = y * sz;
                for (int z = 0; z < sz; z++)
                {
                    bool exposed = IsSolid(x, y, z) && !IsSolid(x + 1, y, z);
                    maskZY[row + z] = exposed;
                    anyPos |= exposed;
                }
            }

            if (anyPos)
            {
                int px = x + 1;
                GreedyMerge2D(maskZY, sz, sy, (z0, y0, w, h) =>
                    EmitQuad(Pt(px, y0, z0), Pt(px, y0 + h, z0), Pt(px, y0 + h, z0 + w), Pt(px, y0, z0 + w)));
            }
        }
    }

    private static void AppendSkirtCollision(
        CubeObjectBodyData body,
        bool[] occupied,
        int sx,
        int sy,
        int sz,
        int localMinY,
        int extraSkirtRows,
        float cubeSize,
        Vector3 worldOrigin,
        Quaternion worldRot,
        List<SpatialVec3> verts,
        List<SpatialTriangle> tris)
    {
        int strideY = sx;
        int strideZ = sx * sy;
        bool[] baseMask = new bool[sx * sz];
        bool anyBase = false;
        int yUpper = Math.Min(sy - 1, localMinY + 1);
        for (int z = 0; z < sz; z++)
        {
            for (int x = 0; x < sx; x++)
            {
                bool solid = occupied[x + (localMinY * strideY) + (z * strideZ)]
                    || (yUpper != localMinY && occupied[x + (yUpper * strideY) + (z * strideZ)]);
                baseMask[(z * sx) + x] = solid;
                anyBase |= solid;
            }
        }

        if (!anyBase)
        {
            return;
        }

        bool BaseAt(int x, int z) => (uint)x < (uint)sx && (uint)z < (uint)sz && baseMask[(z * sx) + x];

        int yTop = body.CornerY + localMinY;
        int yBot = yTop - extraSkirtRows;

        SpatialVec3 Pt(int gx, int worldCubeY, int gz)
        {
            Vector3 local = new(
                (body.CornerX + gx) * cubeSize,
                worldCubeY * cubeSize,
                (body.CornerZ + gz) * cubeSize);
            Vector3 w = worldOrigin + Vector3.Transform(local, worldRot);
            return new SpatialVec3(w.X, w.Y, w.Z);
        }

        void EmitQuad(SpatialVec3 a, SpatialVec3 b, SpatialVec3 c, SpatialVec3 d)
        {
            uint i = (uint)verts.Count;
            verts.Add(a);
            verts.Add(b);
            verts.Add(c);
            verts.Add(d);
            tris.Add(new SpatialTriangle(i, i + 1, i + 2));
            tris.Add(new SpatialTriangle(i, i + 2, i + 3));
        }

        // Merge horizontal wall runs along -Z, +Z, -X, +X across the extruded height [yBot .. yTop].
        for (int z = 0; z < sz; z++)
        {
            // -Z faces
            int x = 0;
            while (x < sx)
            {
                if (!BaseAt(x, z) || BaseAt(x, z - 1)) { x++; continue; }
                int x0 = x;
                while (x < sx && BaseAt(x, z) && !BaseAt(x, z - 1)) x++;
                EmitQuad(Pt(x0, yBot, z), Pt(x0, yTop, z), Pt(x, yTop, z), Pt(x, yBot, z));
            }

            // +Z faces
            x = 0;
            while (x < sx)
            {
                if (!BaseAt(x, z) || BaseAt(x, z + 1)) { x++; continue; }
                int x0 = x;
                while (x < sx && BaseAt(x, z) && !BaseAt(x, z + 1)) x++;
                EmitQuad(Pt(x, yBot, z + 1), Pt(x, yTop, z + 1), Pt(x0, yTop, z + 1), Pt(x0, yBot, z + 1));
            }
        }

        for (int x = 0; x < sx; x++)
        {
            // -X faces
            int z = 0;
            while (z < sz)
            {
                if (!BaseAt(x, z) || BaseAt(x - 1, z)) { z++; continue; }
                int z0 = z;
                while (z < sz && BaseAt(x, z) && !BaseAt(x - 1, z)) z++;
                EmitQuad(Pt(x, yBot, z), Pt(x, yTop, z), Pt(x, yTop, z0), Pt(x, yBot, z0));
            }

            // +X faces
            z = 0;
            while (z < sz)
            {
                if (!BaseAt(x, z) || BaseAt(x + 1, z)) { z++; continue; }
                int z0 = z;
                while (z < sz && BaseAt(x, z) && !BaseAt(x + 1, z)) z++;
                EmitQuad(Pt(x + 1, yBot, z0), Pt(x + 1, yTop, z0), Pt(x + 1, yTop, z), Pt(x + 1, yBot, z));
            }
        }
    }

    private static void GreedyMerge2D(bool[] mask, int width, int height, Action<int, int, int, int> emit)
    {
        for (int v = 0; v < height; v++)
        {
            int row = v * width;
            for (int u = 0; u < width; u++)
            {
                if (!mask[row + u])
                {
                    continue;
                }

                int w = 1;
                while (u + w < width && mask[row + u + w])
                {
                    w++;
                }

                int h = 1;
                while (v + h < height)
                {
                    int nextRow = (v + h) * width;
                    bool full = true;
                    for (int k = 0; k < w; k++)
                    {
                        if (!mask[nextRow + u + k])
                        {
                            full = false;
                            break;
                        }
                    }

                    if (!full)
                    {
                        break;
                    }

                    h++;
                }

                for (int dy = 0; dy < h; dy++)
                {
                    int r = (v + dy) * width;
                    for (int dx = 0; dx < w; dx++)
                    {
                        mask[r + u + dx] = false;
                    }
                }

                emit(u, v, w, h);
            }
        }
    }

    private static Quaternion YawQuaternion(float yawDegrees) =>
        MathF.Abs(yawDegrees) < 1e-5f
            ? Quaternion.Identity
            : Quaternion.CreateFromAxisAngle(Vector3.UnitY, -yawDegrees * (MathF.PI / 180f));

    private static bool DefaultSolidForRole(string? cutawayRole) =>
        cutawayRole is not ("roof" or "front_wall_stub");

    private static void ReadCutaway(
        JsonElement owner,
        string? inheritedRoof,
        out string? roofId,
        out string? role,
        out int? story,
        out Facing? facing)
    {
        roofId = null;
        role = null;
        story = null;
        facing = null;
        if (!owner.TryGetProperty("cutaway", out JsonElement cutEl) || cutEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        roofId = cutEl.TryGetProperty("roof", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String
            ? rEl.GetString()
            : inheritedRoof;
        role = cutEl.TryGetProperty("role", out JsonElement roleEl) && roleEl.ValueKind == JsonValueKind.String
            ? roleEl.GetString()
            : null;
        if (cutEl.TryGetProperty("story", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number)
        {
            story = stEl.GetInt32();
        }

        if (cutEl.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String
            && Facings.TryParse(fEl.GetString()!, out Facing parsed))
        {
            facing = parsed;
        }
    }

    private static Dictionary<string, string>? ReadMaterialMap(JsonElement owner)
    {
        if (!owner.TryGetProperty("materials", out JsonElement matsEl) || matsEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string> map = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in matsEl.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                map[entry.Name] = entry.Value.GetString()!;
            }
        }

        return map.Count > 0 ? map : null;
    }

    private static IReadOnlyDictionary<string, string>? MergeMaterials(
        Dictionary<string, string>? parent,
        Dictionary<string, string>? child)
    {
        if (parent is null) return child;
        if (child is null) return parent;
        Dictionary<string, string> merged = new(parent, StringComparer.Ordinal);
        foreach ((string k, string v) in child)
        {
            merged[k] = v;
        }

        return merged;
    }

    private static void ExpandXZ(Vector3 p, ref double minX, ref double maxX, ref double minY, ref double maxY)
    {
        if (p.X < minX) minX = p.X;
        if (p.X > maxX) maxX = p.X;
        if (p.Z < minY) minY = p.Z;
        if (p.Z > maxY) maxY = p.Z;
    }

    private sealed record PendingPart(
        int AuthoredPartIndex,
        bool IsConditional,
        bool IsActive,
        string PartId,
        Definition Asset,
        CubeObjectData? Model,
        Definition? SurfaceSet,
        IReadOnlyDictionary<string, string>? Materials,
        Vector3 LocalOffsetEngine,
        float TotalYawDeg,
        float TotalScale,
        bool Solid,
        string? SurfaceId,
        string? CutawayRoofId,
        string? CutawayRole,
        int? CutawayStory,
        Facing? CutawayFacing,
        bool SkirtEnabled,
        double SkirtDepthMetres,
        string? SkirtSurface);
}

/// <summary>
/// Pure-C# headless voxel occupancy sampler over active solid <c>area.cube_objects[]</c> parts
/// within a spatial window. Used by <see cref="Grids.AreaCombatProjector"/> to derive exact
/// walkability, step-up floors, wall edges, and line of sight across <c>.cubeobject</c> buildings
/// identically in live Engine sessions and headless CLI/test runs (#13375).
/// </summary>
public sealed class CubeObjectSampler
{
    private readonly List<SampledBody> _bodies;
    private readonly float _minStepCells;

    private CubeObjectSampler(List<SampledBody> bodies, float minStepCells)
    {
        _bodies = bodies;
        _minStepCells = minStepCells;
    }

    public bool HasSolidParts => _bodies.Count > 0;

    /// <summary>
    /// Builds a sampler over solid <c>area.cube_objects[]</c> parts overlapping the Tales cell rectangle
    /// [<paramref name="minWorldX"/>, <paramref name="maxWorldX"/>] x [<paramref name="minWorldY"/>, <paramref name="maxWorldY"/>].
    /// </summary>
    public static CubeObjectSampler Build(
        Definition area,
        RuleSet rules,
        CampaignRunner? runner,
        AreaTerrain? terrain,
        double minWorldX,
        double maxWorldX,
        double minWorldY,
        double maxWorldY)
    {
        IReadOnlyList<ResolvedCubeStructure> structures = CubeObjectStructures.Resolve(area, rules, runner, terrain);
        if (structures.Count == 0)
        {
            return new CubeObjectSampler([], 0.125f);
        }

        List<SampledBody> bodies = [];
        float minCube = float.PositiveInfinity;
        const double margin = 1.0;

        foreach (ResolvedCubeStructure structure in structures)
        {
            if (structure.MaxWorldX < minWorldX - margin || structure.MinWorldX > maxWorldX + margin
                || structure.MaxWorldY < minWorldY - margin || structure.MinWorldY > maxWorldY + margin)
            {
                continue;
            }

            foreach (ResolvedCubeStructurePart part in structure.Parts)
            {
                if (!part.Solid || part.Model is null || part.CubeSizeInCells <= 0.0)
                {
                    continue;
                }

                // Cutaway roofs and front-wall stubs are non-walkable overhead/decorative geometry.
                if (part.CutawayRole is "roof" or "front_wall_stub")
                {
                    continue;
                }

                float cubeSize = (float)part.CubeSizeInCells;
                if (cubeSize < minCube)
                {
                    minCube = cubeSize;
                }

                Quaternion invRot = Quaternion.Inverse(part.WorldRotation);
                float invCubeSize = 1f / cubeSize;

                foreach (CubeObjectBodyData body in part.Model.Bodies)
                {
                    int sx = (int)body.SizeX;
                    int sy = (int)body.SizeY;
                    int sz = (int)body.SizeZ;
                    if (sx <= 0 || sy <= 0 || sz <= 0)
                    {
                        continue;
                    }

                    bool[] occupied = ExpandBodyOccupancy(body, out int solidCount);
                    if (solidCount == 0)
                    {
                        continue;
                    }

                    ComputeBodyWorldAabb(body, cubeSize, part.WorldOriginEngine, part.WorldRotation, out Vector3 aabbMin, out Vector3 aabbMax);
                    if (aabbMax.X < minWorldX - margin || aabbMin.X > maxWorldX + margin
                        || aabbMax.Z < minWorldY - margin || aabbMin.Z > maxWorldY + margin)
                    {
                        continue;
                    }

                    bodies.Add(new SampledBody(
                        part.WorldOriginEngine,
                        invRot,
                        cubeSize,
                        invCubeSize,
                        body.CornerX,
                        body.CornerY,
                        body.CornerZ,
                        sx,
                        sy,
                        sz,
                        occupied,
                        aabbMin,
                        aabbMax,
                        part.SurfaceId));
                }
            }
        }

        float step = float.IsFinite(minCube) ? Math.Clamp(minCube * 0.5f, 0.03f, 0.125f) : 0.125f;
        return new CubeObjectSampler(bodies, step);
    }

    /// <summary>Returns true if the Tales world point (<paramref name="wx"/>, <paramref name="wy"/>, <paramref name="wz"/>) lies inside any solid voxel.</summary>
    public bool IsSolidAt(float wx, float wy, float wz) => TrySampleSolidAt(wx, wy, wz, out _);

    /// <summary>Returns true and the part's surface ID (if any) when the Tales world point lies inside a solid voxel.</summary>
    public bool TrySampleSolidAt(float wx, float wy, float wz, out string? surfaceId)
    {
        for (int i = 0; i < _bodies.Count; i++)
        {
            SampledBody b = _bodies[i];
            if (wx < b.AabbMin.X || wx > b.AabbMax.X
                || wz < b.AabbMin.Y || wz > b.AabbMax.Y
                || wy < b.AabbMin.Z || wy > b.AabbMax.Z)
            {
                continue;
            }

            Vector3 local = Vector3.Transform(new Vector3(wx, wz, wy) - b.WorldOriginEngine, b.InvRotation);
            int gx = (int)MathF.Floor(local.X * b.InvCubeSize) - b.CornerX;
            int gy = (int)MathF.Floor(local.Y * b.InvCubeSize) - b.CornerY;
            int gz = (int)MathF.Floor(local.Z * b.InvCubeSize) - b.CornerZ;
            if ((uint)gx < (uint)b.SizeX && (uint)gy < (uint)b.SizeY && (uint)gz < (uint)b.SizeZ
                && b.Occupied[gx + (gy * b.SizeX) + (gz * b.SizeX * b.SizeY)])
            {
                surfaceId = b.SurfaceId;
                return true;
            }
        }

        surfaceId = null;
        return false;
    }

    /// <summary>
    /// Samples all distinct walkable floor elevations in the vertical column at Tales world
    /// (<paramref name="wx"/>, <paramref name="wy"/>) starting at <paramref name="groundZ"/>:
    /// finds the ground/step-up floor (when clear) AND any upper-story slabs (2nd/3rd floors,
    /// balconies, ship decks) with at least <paramref name="bodyHeight"/> clear headroom above them (#13375 R13375-9).
    /// Results are sorted ascending by elevation in Tales cells.
    /// </summary>
    public List<(float FloorZ, string? SurfaceId)> SampleColumnLevels(
        float wx,
        float wy,
        float groundZ,
        float stepHeight,
        float bodyHeight)
    {
        List<(float FloorZ, string? SurfaceId)> levels = [];
        if (_bodies.Count == 0)
        {
            levels.Add((groundZ, null));
            return levels;
        }

        float step = Math.Max(_minStepCells, 0.04f);
        float clearOffset = Math.Max(step, Math.Min(stepHeight * 0.6f, bodyHeight * 0.25f));
        float requiredHeadroom = Math.Max(bodyHeight, step * 2f);

        bool HasClearHeadroom(float floorElevation)
        {
            float clearBottom = floorElevation + clearOffset;
            float clearTop = floorElevation + requiredHeadroom;
            for (float z = clearBottom; z <= clearTop; z += step)
            {
                if (IsSolidAt(wx, wy, z))
                {
                    return false;
                }
            }

            return true;
        }

        // 1. Ground level (including optional raised slab within stepHeight).
        float topFloor = groundZ;
        string? topSurface = null;
        bool inSlab = false;
        float probeEnd = groundZ + stepHeight;
        for (float z = groundZ; z <= probeEnd + (step * 0.5f); z += step)
        {
            if (TrySampleSolidAt(wx, wy, z, out string? hitSurface))
            {
                inSlab = true;
                topFloor = z + step;
                topSurface = hitSurface ?? topSurface;
            }
            else if (inSlab)
            {
                break;
            }
        }

        if (topFloor - groundZ <= stepHeight + step && HasClearHeadroom(topFloor))
        {
            levels.Add((topFloor, topSurface));
        }

        // 2. Scan upward through overlapping solid bodies for additional walkable stories (2nd/3rd floors, balconies, decks).
        float maxScanZ = groundZ;
        for (int i = 0; i < _bodies.Count; i++)
        {
            SampledBody b = _bodies[i];
            if (wx >= b.AabbMin.X && wx <= b.AabbMax.X && wy >= b.AabbMin.Z && wy <= b.AabbMax.Z)
            {
                if (b.AabbMax.Y > maxScanZ)
                {
                    maxScanZ = b.AabbMax.Y;
                }
            }
        }

        if (maxScanZ > groundZ + stepHeight)
        {
            float minNextZ = levels.Count > 0 ? levels[0].FloorZ + stepHeight + step : groundZ + stepHeight;
            bool wasSolid = false;
            string? lastSolidSurface = null;
            float scanEnd = maxScanZ + (step * 2f);
            for (float z = groundZ; z <= scanEnd; z += step)
            {
                bool solid = TrySampleSolidAt(wx, wy, z, out string? surf);
                if (solid)
                {
                    wasSolid = true;
                    lastSolidSurface = surf ?? lastSolidSurface;
                }
                else if (wasSolid)
                {
                    float candidateZ = z;
                    wasSolid = false;
                    if (candidateZ >= minNextZ
                        && (levels.Count == 0 || candidateZ - levels[^1].FloorZ > stepHeight + step)
                        && HasClearHeadroom(candidateZ))
                    {
                        levels.Add((candidateZ, lastSolidSurface));
                    }

                    lastSolidSurface = null;
                }
            }
        }

        return levels;
    }

    /// <summary>
    /// Samples the walkable floor level in the vertical column (<paramref name="wx"/>, <paramref name="wy"/>)
    /// closest to <paramref name="preferredZ"/> (used for multi-story pose restoration and ground queries).
    /// </summary>
    public bool SampleFloorNear(
        float wx,
        float wy,
        float groundZ,
        float preferredZ,
        float stepHeight,
        float bodyHeight,
        out float floorZ,
        out string? floorSurfaceId)
    {
        List<(float FloorZ, string? SurfaceId)> levels = SampleColumnLevels(wx, wy, groundZ, stepHeight, bodyHeight);
        if (levels.Count == 0)
        {
            floorZ = groundZ;
            floorSurfaceId = null;
            return false;
        }

        int bestIdx = 0;
        float bestDist = MathF.Abs(levels[0].FloorZ - preferredZ);
        for (int i = 1; i < levels.Count; i++)
        {
            float dist = MathF.Abs(levels[i].FloorZ - preferredZ);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }

        floorZ = levels[bestIdx].FloorZ;
        floorSurfaceId = levels[bestIdx].SurfaceId;
        return true;
    }

    /// <summary>
    /// Samples the ground-level vertical column at Tales world (<paramref name="wx"/>, <paramref name="wy"/>) above
    /// <paramref name="groundZ"/> (in Tales cells): finds any step-up floor slab within <paramref name="stepHeight"/>
    /// and checks whether headroom from the standing floor up to <paramref name="bodyHeight"/> is clear.
    /// Returns true if the column is passable, false if obstructed by a solid wall/pillar.
    /// </summary>
    public bool SampleColumn(
        float wx,
        float wy,
        float groundZ,
        float stepHeight,
        float bodyHeight,
        out float floorZ,
        out string? floorSurfaceId)
    {
        List<(float FloorZ, string? SurfaceId)> levels = SampleColumnLevels(wx, wy, groundZ, stepHeight, bodyHeight);
        if (levels.Count > 0 && levels[0].FloorZ - groundZ <= stepHeight + Math.Max(_minStepCells, 0.04f))
        {
            floorZ = levels[0].FloorZ;
            floorSurfaceId = levels[0].SurfaceId;
            return true;
        }

        floorZ = groundZ;
        floorSurfaceId = null;
        return false;
    }

    /// <summary>
    /// Returns true if the straight 3D segment between two Tales world points intersects any solid voxel.
    /// </summary>
    public bool BlocksSegment(float x0, float y0, float z0, float x1, float y1, float z1)
    {
        if (_bodies.Count == 0)
        {
            return false;
        }

        float dx = x1 - x0;
        float dy = y1 - y0;
        float dz = z1 - z0;
        float dist = MathF.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        if (dist <= 1e-5f)
        {
            return IsSolidAt(x0, y0, z0);
        }

        int steps = Math.Clamp((int)MathF.Ceiling(dist / _minStepCells), 2, 128);
        for (int s = 1; s < steps; s++)
        {
            float t = (float)s / steps;
            if (IsSolidAt(x0 + (dx * t), y0 + (dy * t), z0 + (dz * t)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool[] ExpandBodyOccupancy(CubeObjectBodyData body, out int solidCount)
    {
        int total = (int)(body.SizeX * body.SizeY * body.SizeZ);
        bool[] occupied = new bool[total];
        solidCount = 0;
        int cursor = 0;
        foreach ((uint count, uint look) in body.Runs)
        {
            int n = (int)count;
            if (look != 0)
            {
                occupied.AsSpan(cursor, n).Fill(true);
                solidCount += n;
            }

            cursor += n;
        }

        return occupied;
    }

    private static void ComputeBodyWorldAabb(
        CubeObjectBodyData body,
        float cubeSize,
        Vector3 worldOrigin,
        Quaternion worldRot,
        out Vector3 min,
        out Vector3 max)
    {
        float x0 = body.CornerX * cubeSize;
        float x1 = (body.CornerX + body.SizeX) * cubeSize;
        float y0 = body.CornerY * cubeSize;
        float y1 = (body.CornerY + body.SizeY) * cubeSize;
        float z0 = body.CornerZ * cubeSize;
        float z1 = (body.CornerZ + body.SizeZ) * cubeSize;

        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        for (int ix = 0; ix < 2; ix++)
        {
            float lx = ix == 0 ? x0 : x1;
            for (int iy = 0; iy < 2; iy++)
            {
                float ly = iy == 0 ? y0 : y1;
                for (int iz = 0; iz < 2; iz++)
                {
                    float lz = iz == 0 ? z0 : z1;
                    Vector3 w = worldOrigin + Vector3.Transform(new Vector3(lx, ly, lz), worldRot);
                    min = Vector3.Min(min, w);
                    max = Vector3.Max(max, w);
                }
            }
        }
    }

    private sealed record SampledBody(
        Vector3 WorldOriginEngine,
        Quaternion InvRotation,
        float CubeSize,
        float InvCubeSize,
        int CornerX,
        int CornerY,
        int CornerZ,
        int SizeX,
        int SizeY,
        int SizeZ,
        bool[] Occupied,
        Vector3 AabbMin,
        Vector3 AabbMax,
        string? SurfaceId);
}
