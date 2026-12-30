using System.Numerics;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>One authored material in an area's <c>place_mesh.materials</c> list.</summary>
public sealed record PlaceMeshMaterialDef(
    int Index,
    string Id,
    string? TexturePath,
    string? Color,
    float Roughness,
    string AlphaMode,
    float AlphaCutoff,
    bool Emissive,
    string? EmissiveColor,
    float EmissiveIntensity,
    bool DoubleSided,
    float UvScaleU,
    float UvScaleV,
    bool FoliageLighting = false,
    float AmbientLift = 0f,
    float GrazingFadeLow = 0f,
    float GrazingFadeHigh = 0f,
    float GrazingTexels = MeshKitDomain.DefaultGrazingTexels);

/// <summary>Material index range inside one compiled place-mesh part.</summary>
public readonly record struct CompiledPlaceMeshGroup(int MaterialIndex, uint Start, uint Count);

/// <summary>
/// One independently drawable and collidable part of a compiled <see cref="CompiledPlaceMesh"/>:
/// static geometry, a movable door part, or an event-addressable switchable face group.
/// All vertex positions, normals, and travel vectors are in Engine world axes (X east, Y up, Z south).
/// </summary>
public sealed record CompiledPlaceMeshPart(
    string Id,
    ulong CollisionPartId,
    string? DoorId,
    string? SwitchId,
    string? SurfaceId,
    bool StartsHidden,
    bool StartsEthereal,
    bool Solid,
    bool RestOpen,
    Vector3[] Positions,
    Vector3[] Normals,
    Vector2[] Uvs,
    Vector3[] Travel,
    uint[] Indices,
    IReadOnlyList<CompiledPlaceMeshGroup> Groups,
    string? CutawayRoofId = null,
    string? CutawayRole = null,
    int? CutawayStory = null,
    Facing? CutawayFacing = null)
{
    /// <summary>Returns vertex positions with door <paramref name="offsetFactor"/> applied.</summary>
    public Vector3[] DisplacedPositions(double offsetFactor)
    {
        if (Math.Abs(offsetFactor) < 1e-6)
        {
            return Positions;
        }

        float f = (float)offsetFactor;
        Vector3[] moved = new Vector3[Positions.Length];
        for (int i = 0; i < Positions.Length; i++)
        {
            moved[i] = Positions[i] + (Travel[i] * f);
        }

        return moved;
    }

    /// <summary>Average travel vector across this part's vertices, used for Engine <c>CharacterMeshInstance</c> velocity.</summary>
    public Vector3 AverageTravel()
    {
        if (Travel.Length == 0)
        {
            return Vector3.Zero;
        }

        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < Travel.Length; i++)
        {
            sum += Travel[i];
        }

        return sum / Travel.Length;
    }

    /// <summary>The longest vertex travel, which is how far this part's leading edge goes (a stretching door keeps its other edge still).</summary>
    public Vector3 LeadingTravel() => Travel.Length == 0 ? Vector3.Zero : Travel.MaxBy(travel => travel.LengthSquared());
}

/// <summary>Authored door metadata for a place mesh.</summary>
public sealed record PlaceDoorDef(
    string Id,
    int? PartIndex,
    Vector3 TravelEngine,
    int DurationMs,
    bool StartsOpen,
    bool RestOpen,
    int AutoCloseMs,
    OpeningHoursSchedule? OpeningHours = null);

/// <summary>Authored event-addressable switchable face-group metadata for a place mesh.</summary>
public sealed record PlaceSwitchDef(
    string Id,
    int? PartIndex,
    bool StartsHidden,
    bool StartsEthereal,
    string? InitialMaterial);

/// <summary>Authored cutaway binding for one binary <c>PRMESH02</c> part.</summary>
public sealed record PlaceBinaryCutawayDef(
    int PartIndex,
    string RoofId,
    string Role,
    int? Story,
    Facing? Facing,
    bool? Solid);

/// <summary>Result of packing a <see cref="CompiledPlaceMesh"/> into <c>PRMESH02</c> binary + JSON metadata bindings.</summary>
public sealed record PackedPlaceMeshBinary(
    PlaceMeshBinary Binary,
    IReadOnlyDictionary<string, int> DoorPartIndices,
    IReadOnlyDictionary<string, int> SwitchPartIndices,
    IReadOnlyList<PlaceBinaryCutawayDef> Cutaways,
    IReadOnlyList<string> Warnings);

/// <summary>A stationary light as written: in an area's <c>lights</c> or <c>place_mesh.lights</c>, or by a piece of its voxel kit.</summary>
public sealed record PlaceLightDef(
    string Id,
    SpatialVec3 PositionTales,
    string Color,
    float Intensity,
    float Range,
    bool StartsOn,
    string? WhenPath,
    string Mode,
    float Speed,
    float MinIntensity,
    LightBeam Beam)
{
    /// <summary>The definition that <see cref="WhenPath"/> is a path in; null for the area itself.</summary>
    public Definition? WhenOf { get; init; }

    /// <summary>Whether the lamp itself is gone, so that it stays dark whatever play sets it to.</summary>
    public bool Gone { get; init; }
}

/// <summary>A stationary light that is on, ready for <c>SceneLights</c> to show (Engine coordinates).</summary>
public readonly record struct AreaLight(
    string Id,
    Vector3 Position,
    string Color,
    float Intensity,
    float Range,
    string Mode = "steady",
    float Speed = 1.0f,
    float MinIntensity = 0.35f)
{
    public LightBeam Beam { get; init; } = LightBeam.Plain;

    /// <summary>The way a spot shines, in Engine axes; its length means nothing.</summary>
    public Vector3 Aim { get; init; } = -Vector3.UnitY;
}

/// <summary>Full light state snapshot (including off/dynamic lights) exposed to TypeScript <c>lights()</c>.</summary>
public sealed record AreaLightSnapshot(
    string Id,
    double X,
    double Y,
    double Z,
    string Color,
    float Intensity,
    float Range,
    string Mode,
    float Speed,
    float MinIntensity,
    LightBeam Beam,
    bool On,
    bool Dynamic);

/// <summary>Costed area transition attached to a 3D trigger volume or <c>travel</c> event.</summary>
public sealed record PlaceTravelDef(
    string AreaPath,
    string Entry,
    string? DaysExprPath,
    decimal DaysConst,
    string? Currency,
    string? CostExprPath,
    decimal CostConst,
    string? Text,
    string? InsufficientEventPath,
    string Path,
    JsonElement Json);

/// <summary>One 3D trigger volume (entrance portal, floor pressure plate, or horizontal region border).</summary>
public sealed record PlaceTriggerDef(
    string Id,
    string Kind,
    SpatialVec3? MinTales,
    SpatialVec3? MaxTales,
    Facing? BorderEdge,
    double BorderMargin,
    string? WhenPath,
    bool Once,
    string? EventPath,
    PlaceTravelDef? Travel,
    string? OnStayEventPath = null,
    int StayIntervalMs = 1000);

/// <summary>
/// Fully compiled <c>area.place_mesh</c> geometry, materials, doors, switches, stationary lights,
/// and 3D trigger volumes. Shared by <see cref="ContinuousWorld"/> (Engine spatial collision) and
/// Presentation (<c>PlaceMeshAreaRenderer</c> / <c>TerrainAreaRenderer</c> / <c>SceneLights</c>).
/// </summary>
public sealed class CompiledPlaceMesh
{
    /// <summary>Collision part ID base so place-mesh parts never collide with default sequential static IDs (1..N).</summary>
    public const ulong FirstCollisionPartId = 1_000_000UL;

    public CompiledPlaceMesh(
        double eyeHeight,
        SpatialVec3 boundsMin,
        SpatialVec3 boundsMax,
        IReadOnlyList<PlaceMeshMaterialDef> materials,
        IReadOnlyList<CompiledPlaceMeshPart> parts,
        IReadOnlyDictionary<string, PlaceDoorDef> doors,
        IReadOnlyDictionary<string, PlaceSwitchDef> switches,
        IReadOnlyList<PlaceLightDef> lights,
        IReadOnlyList<PlaceTriggerDef> triggers)
    {
        EyeHeight = eyeHeight;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        Materials = materials;
        Parts = parts;
        Doors = doors;
        Switches = switches;
        Lights = lights;
        Triggers = triggers;
    }

    public double EyeHeight { get; }

    public SpatialVec3 BoundsMin { get; }

    public SpatialVec3 BoundsMax { get; }

    public IReadOnlyList<PlaceMeshMaterialDef> Materials { get; }

    public IReadOnlyList<CompiledPlaceMeshPart> Parts { get; }

    public IReadOnlyDictionary<string, PlaceDoorDef> Doors { get; }

    public IReadOnlyDictionary<string, PlaceSwitchDef> Switches { get; }

    public IReadOnlyList<PlaceLightDef> Lights { get; }

    public IReadOnlyList<PlaceTriggerDef> Triggers { get; }

    public int ResolveMaterialIndex(string? nameOrIndex, int fallback = 0)
    {
        if (string.IsNullOrEmpty(nameOrIndex))
        {
            return Math.Clamp(fallback, 0, Math.Max(0, Materials.Count - 1));
        }

        for (int i = 0; i < Materials.Count; i++)
        {
            if (string.Equals(Materials[i].Id, nameOrIndex, StringComparison.Ordinal))
            {
                return i;
            }
        }

        if (int.TryParse(nameOrIndex, out int numeric) && numeric >= 0 && numeric < Materials.Count)
        {
            return numeric;
        }

        return Math.Clamp(fallback, 0, Math.Max(0, Materials.Count - 1));
    }

    /// <summary>Converts a binary <see cref="PlaceMeshBinary"/> into drawable/collidable parts bound to this mesh's materials, doors, and switches.</summary>
    public IReadOnlyList<CompiledPlaceMeshPart> BuildBinaryParts(
        PlaceMeshBinary bin,
        string prefix,
        Matrix4x4 xform,
        bool talesAxes,
        Dictionary<int, PlaceBinaryCutawayDef> cutawaysByPartIndex,
        ref ulong nextPartId)
    {
        Dictionary<string, int> materialById = new(StringComparer.Ordinal);
        foreach (PlaceMeshMaterialDef m in Materials)
        {
            materialById[m.Id] = m.Index;
        }

        Dictionary<string, PlaceDoorDef> doors = new(Doors, StringComparer.Ordinal);
        Dictionary<int, PlaceDoorDef> doorByIndex = [];
        foreach (PlaceDoorDef d in Doors.Values)
        {
            if (d.PartIndex is int pi)
            {
                doorByIndex[pi] = d;
            }
        }

        Dictionary<string, PlaceSwitchDef> switches = new(Switches, StringComparer.Ordinal);
        Dictionary<int, PlaceSwitchDef> switchByIndex = [];
        foreach (PlaceSwitchDef s in Switches.Values)
        {
            if (s.PartIndex is int pi)
            {
                switchByIndex[pi] = s;
            }
        }

        List<CompiledPlaceMeshPart> output = new(bin.Parts.Count);
        AppendBinaryMesh(bin, prefix, xform, talesAxes, materialById, doors, doorByIndex, switches, switchByIndex, cutawaysByPartIndex, output, ref nextPartId);
        return output;
    }

    public static bool HasPlaceMesh(Definition? area) =>
        area is not null && area.Json.TryGetProperty("place_mesh", out _);

    /// <summary>Compiles <c>area.place_mesh</c> into Engine-axis geometry and metadata.</summary>
    public static CompiledPlaceMesh Build(Definition area, RuleSet rules, CampaignRunner? runner = null)
    {
        JsonElement pm = area.Json.GetProperty("place_mesh");
        double eyeHeight = pm.TryGetProperty("eye_height", out JsonElement ehEl)
            ? ehEl.GetDouble()
            : ContinuousAreaConfig.IsContinuous(area)
                ? ContinuousAreaConfig.Read(area).EyeHeight
                : 1.5;

        List<PlaceMeshMaterialDef> materials = ReadMaterials(pm);
        if (materials.Count == 0)
        {
            materials.Add(new PlaceMeshMaterialDef(0, "default", null, "#888888", 0.95f, "opaque", 0.5f, false, null, 0f, true, 1f, 1f));
        }

        Dictionary<string, int> materialById = new(StringComparer.Ordinal);
        for (int i = 0; i < materials.Count; i++)
        {
            materialById[materials[i].Id] = i;
        }

        Dictionary<string, PlaceDoorDef> doors = ReadDoors(pm);
        Dictionary<int, PlaceDoorDef> doorByIndex = [];
        foreach (PlaceDoorDef d in doors.Values)
        {
            if (d.PartIndex is int pi)
            {
                doorByIndex[pi] = d;
            }
        }

        Dictionary<string, PlaceSwitchDef> switches = ReadSwitches(pm);
        Dictionary<int, PlaceSwitchDef> switchByIndex = [];
        foreach (PlaceSwitchDef sw in switches.Values)
        {
            if (sw.PartIndex is int pi)
            {
                switchByIndex[pi] = sw;
            }
        }

        List<PlaceLightDef> lights = ReadLights(pm);
        List<PlaceTriggerDef> triggers = ReadTriggers(pm);

        AreaTerrain? terrain = runner is not null && area.Json.TryGetProperty("terrain", out _)
            ? AreaTerrain.Of(rules, runner, area)
            : null;

        List<CompiledPlaceMeshPart> parts = [];
        ulong nextPartId = FirstCollisionPartId;

        // 1. Optional root binary PRMESH02 mesh file.
        if (pm.TryGetProperty("mesh", out JsonElement rootMeshEl) && rootMeshEl.ValueKind == JsonValueKind.String)
        {
            string meshFile = rootMeshEl.GetString()!;
            bool talesAxes = pm.TryGetProperty("axes", out JsonElement axesEl) && string.Equals(axesEl.GetString(), "tales", StringComparison.OrdinalIgnoreCase);
            Dictionary<int, PlaceBinaryCutawayDef> rootCutaways = ReadBinaryCutaways(pm);
            if (rules.ModuleRules.PlaceMeshes.TryGetValue((area, "$.place_mesh.mesh"), out PlaceMeshBinary? bin))
            {
                AppendBinaryMesh(bin, "root", Matrix4x4.Identity, talesAxes, materialById, doors, doorByIndex, switches, switchByIndex, rootCutaways, parts, ref nextPartId);
            }
        }

        // 2. Optional root inline parts (Tales axes).
        if (pm.TryGetProperty("parts", out JsonElement rootPartsEl))
        {
            int idx = 0;
            foreach (JsonElement partEl in rootPartsEl.EnumerateArray())
            {
                AppendInlinePart(partEl, $"part_{idx}", Matrix4x4.Identity, materialById, materials, doors, switches, parts, ref nextPartId);
                idx++;
            }
        }

        // 3. Optional placed 3D objects (for outdoor terrain buildings/bridges/docks or modular interiors).
        if (pm.TryGetProperty("objects", out JsonElement objectsEl))
        {
            int objIndex = 0;
            foreach (JsonElement objEl in objectsEl.EnumerateArray())
            {
                string objId = objEl.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()! : $"obj_{objIndex}";
                SpatialVec3 posTales = objEl.TryGetProperty("pos", out JsonElement posEl)
                    ? new SpatialVec3(posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble())
                    : new SpatialVec3(0, 0, 0);
                if (terrain is not null && objEl.TryGetProperty("ground_snap", out JsonElement snapEl) && snapEl.GetBoolean())
                {
                    posTales = posTales with { Z = posTales.Z + terrain.GroundAt(posTales.X, posTales.Y) };
                }

                float yawDeg = objEl.TryGetProperty("yaw", out JsonElement yawEl) ? (float)yawEl.GetDouble() : 0f;
                float pitchDeg = objEl.TryGetProperty("pitch", out JsonElement pitchEl) ? (float)pitchEl.GetDouble() : 0f;
                float rollDeg = objEl.TryGetProperty("roll", out JsonElement rollEl) ? (float)rollEl.GetDouble() : 0f;
                float scale = objEl.TryGetProperty("scale", out JsonElement scaleEl) ? (float)scaleEl.GetDouble() : 1f;

                // Tales clockwise yaw around +Y in Engine axes is -yaw radians around +Y.
                Matrix4x4 xform = Matrix4x4.CreateScale(scale)
                    * Matrix4x4.CreateFromYawPitchRoll(-yawDeg * (MathF.PI / 180f), pitchDeg * (MathF.PI / 180f), rollDeg * (MathF.PI / 180f))
                    * Matrix4x4.CreateTranslation((float)posTales.X, (float)posTales.Z, (float)posTales.Y);

                if (objEl.TryGetProperty("mesh", out JsonElement objMeshEl) && objMeshEl.ValueKind == JsonValueKind.String)
                {
                    bool talesAxes = objEl.TryGetProperty("axes", out JsonElement axesEl) && string.Equals(axesEl.GetString(), "tales", StringComparison.OrdinalIgnoreCase);
                    Dictionary<int, PlaceBinaryCutawayDef> objCutaways = ReadBinaryCutaways(objEl);
                    if (rules.ModuleRules.PlaceMeshes.TryGetValue((area, $"$.place_mesh.objects[{objIndex}].mesh"), out PlaceMeshBinary? bin))
                    {
                        AppendBinaryMesh(bin, objId, xform, talesAxes, materialById, doors, doorByIndex, switches, switchByIndex, objCutaways, parts, ref nextPartId);
                    }
                }

                if (objEl.TryGetProperty("parts", out JsonElement objPartsEl))
                {
                    int pIdx = 0;
                    foreach (JsonElement partEl in objPartsEl.EnumerateArray())
                    {
                        AppendInlinePart(partEl, $"{objId}_part_{pIdx}", xform, materialById, materials, doors, switches, parts, ref nextPartId);
                        pIdx++;
                    }
                }

                objIndex++;
            }
        }

        (SpatialVec3 bMin, SpatialVec3 bMax) = ComputeBounds(area, parts);
        return new CompiledPlaceMesh(eyeHeight, bMin, bMax, materials, parts, doors, switches, lights, triggers);
    }

    /// <summary>Appends all currently solid parts of this place mesh into a static collision builder.</summary>
    public void AppendCollisionParts(
        PlaceMeshAreaState? areaState,
        List<SpatialVec3> vertices,
        List<SpatialTriangle> triangles,
        List<SpatialCollisionPart> parts)
    {
        foreach (CompiledPlaceMeshPart part in Parts)
        {
            if (!IsPartSolid(part, areaState))
            {
                continue;
            }

            double offsetFactor = DoorOffsetFactor(part, areaState);
            Vector3[] positions = part.DisplacedPositions(offsetFactor);
            EmitCollisionPart(part, positions, vertices, triangles, parts);
        }
    }

    /// <summary>Computes the current door offset multiplier in [0, 1] for <paramref name="part"/>.</summary>
    public double DoorOffsetFactor(CompiledPlaceMeshPart part, PlaceMeshAreaState? areaState)
    {
        if (part.DoorId is null)
        {
            return 0.0;
        }

        double openProgress;
        if (areaState is not null && areaState.Doors.TryGetValue(part.DoorId, out PlaceDoorState? live))
        {
            openProgress = live.Progress;
        }
        else if (Doors.TryGetValue(part.DoorId, out PlaceDoorDef? def))
        {
            openProgress = def.StartsOpen ? 1.0 : 0.0;
        }
        else
        {
            openProgress = 0.0;
        }

        // RestOpen (PRMESH02 convention): travel carries open -> closed, so offsetFactor = 1 - openProgress.
        // RestClosed (inline JSON convention): travel carries closed -> open, so offsetFactor = openProgress.
        return part.RestOpen ? 1.0 - openProgress : openProgress;
    }

    public bool IsPartHidden(
        CompiledPlaceMeshPart part,
        PlaceMeshAreaState? areaState,
        IReadOnlySet<string>? activeCutawayRoofs = null,
        double cameraYawDegrees = 0.0,
        int partyStory = 0)
    {
        if (part.SwitchId is not null)
        {
            if (areaState is not null && areaState.Switches.TryGetValue(part.SwitchId, out PlaceSwitchState? live) && live.Hidden is bool h)
            {
                return h;
            }

            if (Switches.TryGetValue(part.SwitchId, out PlaceSwitchDef? def))
            {
                return def.StartsHidden || part.StartsHidden;
            }
        }

        if (part.CutawayRoofId is not null)
        {
            return IsPartCutawayHidden(part, activeCutawayRoofs, cameraYawDegrees, partyStory);
        }

        return part.StartsHidden;
    }

    /// <summary>
    /// Evaluates whether a cutaway-tagged <see cref="CompiledPlaceMeshPart"/> should be visually hidden given
    /// the set of currently active <c>area.roofs[]</c> IDs, active camera yaw (degrees, 0 looking north/-Z),
    /// and party story index.
    /// </summary>
    public static bool IsPartCutawayHidden(
        CompiledPlaceMeshPart part,
        IReadOnlySet<string>? activeCutawayRoofs,
        double cameraYawDegrees,
        int partyStory = 0) =>
        IsCutawayHidden(
            part.CutawayRoofId,
            part.CutawayRole,
            part.CutawayStory,
            part.CutawayFacing,
            part.StartsHidden,
            activeCutawayRoofs,
            cameraYawDegrees,
            partyStory);

    /// <summary>
    /// Shared cutaway visibility rule used by both <see cref="CompiledPlaceMeshPart"/> and
    /// <see cref="CubeObjectStructures"/> parts bound to <c>area.roofs[]</c>.
    /// </summary>
    public static bool IsCutawayHidden(
        string? cutawayRoofId,
        string? cutawayRole,
        int? cutawayStory,
        Facing? cutawayFacing,
        bool startsHidden,
        IReadOnlySet<string>? activeCutawayRoofs,
        double cameraYawDegrees,
        int partyStory = 0)
    {
        if (cutawayRoofId is null)
        {
            return startsHidden;
        }

        bool roofActive = activeCutawayRoofs is not null && activeCutawayRoofs.Contains(cutawayRoofId);
        return cutawayRole switch
        {
            "roof" => roofActive,
            "upper_story" => roofActive && partyStory < (cutawayStory ?? 1),
            "front_wall" => roofActive && IsFacingTowardCamera(cutawayFacing, cameraYawDegrees),
            "front_wall_stub" => !(roofActive && IsFacingTowardCamera(cutawayFacing, cameraYawDegrees)),
            _ => startsHidden,
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> when a wall whose outward normal is <paramref name="facing"/> faces toward
    /// a camera with azimuth <paramref name="cameraYawDegrees"/> (Engine convention: yaw 0 looks north -Z,
    /// camera sits to the south +Z; positive yaw turns clockwise toward east +X).
    /// </summary>
    public static bool IsFacingTowardCamera(Facing? facing, double cameraYawDegrees)
    {
        if (facing is null)
        {
            return true;
        }

        double yawRad = cameraYawDegrees * (Math.PI / 180.0);
        // Camera forward XZ = (sin(yaw), -cos(yaw)), so vector from target toward camera = (-sin(yaw), +cos(yaw)).
        double toCamX = -Math.Sin(yawRad);
        double toCamZ = Math.Cos(yawRad);
        (double nx, double nz) = facing.Value switch
        {
            Facing.North => (0.0, -1.0),
            Facing.South => (0.0, 1.0),
            Facing.East => (1.0, 0.0),
            Facing.West => (-1.0, 0.0),
            _ => (0.0, 0.0),
        };
        return (nx * toCamX) + (nz * toCamZ) > 0.05;
    }

    public bool IsPartSolid(CompiledPlaceMeshPart part, PlaceMeshAreaState? areaState)
    {
        if (!part.Solid)
        {
            return false;
        }

        if (part.SwitchId is not null)
        {
            if (areaState is not null && areaState.Switches.TryGetValue(part.SwitchId, out PlaceSwitchState? live) && live.Ethereal is bool eth)
            {
                return !eth;
            }

            if (Switches.TryGetValue(part.SwitchId, out PlaceSwitchDef? def))
            {
                return !def.StartsEthereal && !part.StartsEthereal;
            }
        }

        return !part.StartsEthereal;
    }

    public int? SwitchMaterialOverride(CompiledPlaceMeshPart part, PlaceMeshAreaState? areaState)
    {
        if (part.SwitchId is null)
        {
            return null;
        }

        string? matName = null;
        if (areaState is not null && areaState.Switches.TryGetValue(part.SwitchId, out PlaceSwitchState? live) && live.Material is not null)
        {
            matName = live.Material;
        }
        else if (Switches.TryGetValue(part.SwitchId, out PlaceSwitchDef? def))
        {
            matName = def.InitialMaterial;
        }

        return matName is null ? null : ResolveMaterialIndex(matName);
    }

    internal static void EmitCollisionPart(
        CompiledPlaceMeshPart part,
        Vector3[] positions,
        List<SpatialVec3> vertices,
        List<SpatialTriangle> triangles,
        List<SpatialCollisionPart> parts)
    {
        if (positions.Length == 0 || part.Indices.Length < 3)
        {
            return;
        }

        uint vStart = (uint)vertices.Count;
        uint tStart = (uint)triangles.Count;
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 v = positions[i];
            vertices.Add(new SpatialVec3(v.X, v.Y, v.Z));
        }

        for (int i = 0; i + 2 < part.Indices.Length; i += 3)
        {
            triangles.Add(new SpatialTriangle(
                vStart + part.Indices[i],
                vStart + part.Indices[i + 1],
                vStart + part.Indices[i + 2]));
        }

        uint vCount = (uint)vertices.Count - vStart;
        uint tCount = (uint)triangles.Count - tStart;
        if (vCount > 0 && tCount > 0)
        {
            parts.Add(new SpatialCollisionPart(vStart, vCount, tStart, tCount, part.SurfaceId, part.CollisionPartId));
        }
    }

    private static List<PlaceMeshMaterialDef> ReadMaterials(JsonElement pm)
    {
        List<PlaceMeshMaterialDef> list = [];
        if (!pm.TryGetProperty("materials", out JsonElement matsEl))
        {
            return list;
        }

        int i = 0;
        foreach (JsonElement m in matsEl.EnumerateArray())
        {
            string id = m.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()! : $"mat_{i}";
            string? texPath = m.TryGetProperty("texture", out _) ? $"$.place_mesh.materials[{i}].texture" : null;
            string? color = m.TryGetProperty("color", out JsonElement cEl) ? cEl.GetString() : null;
            float roughness = m.TryGetProperty("roughness", out JsonElement rEl) ? (float)rEl.GetDouble() : 1.0f;
            string alphaMode = m.TryGetProperty("alpha_mode", out JsonElement aEl) ? aEl.GetString()! : "opaque";
            float alphaCutoff = m.TryGetProperty("alpha_cutoff", out JsonElement acEl) ? (float)acEl.GetDouble() : 0.5f;
            bool emissive = m.TryGetProperty("emissive", out JsonElement emEl) && emEl.GetBoolean();
            string? emissiveColor = m.TryGetProperty("emissive_color", out JsonElement ecEl) ? ecEl.GetString() : null;
            float emissiveIntensity = m.TryGetProperty("emissive_intensity", out JsonElement eiEl)
                ? (float)eiEl.GetDouble()
                : (emissive || emissiveColor is not null ? 1.0f : 0f);
            bool foliageLighting = m.TryGetProperty("foliage_lighting", out JsonElement flEl) && flEl.GetBoolean();
            bool doubleSided = m.TryGetProperty("double_sided", out JsonElement dsEl) ? dsEl.GetBoolean() : true;
            float ambientLift = m.TryGetProperty("ambient_lift", out JsonElement alEl)
                ? Math.Clamp((float)alEl.GetDouble(), 0f, 1f)
                : (foliageLighting ? 0.28f : 0f);
            (float grazingLo, float grazingHi, float grazingTexels) = MeshKitDomain.ReadGrazingDissolve(m, foliageLighting);
            float uvU = 1f;
            float uvV = 1f;
            if (m.TryGetProperty("uv_scale", out JsonElement uvEl) && uvEl.GetArrayLength() >= 2)
            {
                uvU = (float)uvEl[0].GetDouble();
                uvV = (float)uvEl[1].GetDouble();
            }

            list.Add(new PlaceMeshMaterialDef(
                i, id, texPath, color, roughness, alphaMode, alphaCutoff,
                emissive || emissiveColor is not null, emissiveColor, emissiveIntensity, doubleSided, uvU, uvV,
                foliageLighting, ambientLift, grazingLo, grazingHi, grazingTexels));
            i++;
        }

        return list;
    }

    private static Dictionary<string, PlaceDoorDef> ReadDoors(JsonElement pm)
    {
        Dictionary<string, PlaceDoorDef> dict = new(StringComparer.Ordinal);
        if (!pm.TryGetProperty("doors", out JsonElement doorsEl))
        {
            return dict;
        }

        int doorIdx = 0;
        foreach (JsonElement d in doorsEl.EnumerateArray())
        {
            string id = d.GetProperty("id").GetString()!;
            int? partIndex = d.TryGetProperty("part_index", out JsonElement piEl) ? piEl.GetInt32() : null;
            Vector3 travelEngine = Vector3.Zero;
            if (d.TryGetProperty("travel", out JsonElement tEl) && tEl.GetArrayLength() >= 3)
            {
                // Authored travel in Tales (X east, Y south, Z up) -> Engine (X, Z, Y).
                travelEngine = new Vector3((float)tEl[0].GetDouble(), (float)tEl[2].GetDouble(), (float)tEl[1].GetDouble());
            }

            int durationMs = d.TryGetProperty("duration_ms", out JsonElement durEl) ? Math.Max(0, durEl.GetInt32()) : 500;
            bool startsOpen = d.TryGetProperty("starts_open", out JsonElement soEl) && soEl.GetBoolean();
            bool restOpen = d.TryGetProperty("rest_state", out JsonElement rsEl)
                ? string.Equals(rsEl.GetString(), "open", StringComparison.OrdinalIgnoreCase)
                : partIndex is not null;
            int autoCloseMs = d.TryGetProperty("auto_close_ms", out JsonElement acEl) ? Math.Max(0, acEl.GetInt32()) : 0;
            OpeningHoursSchedule? openingHours = OpeningHoursSchedule.TryRead(d, $"$.place_mesh.doors[{doorIdx}]");
            dict[id] = new PlaceDoorDef(id, partIndex, travelEngine, durationMs, startsOpen, restOpen, autoCloseMs, openingHours);
            doorIdx++;
        }

        return dict;
    }

    private static Dictionary<string, PlaceSwitchDef> ReadSwitches(JsonElement pm)
    {
        Dictionary<string, PlaceSwitchDef> dict = new(StringComparer.Ordinal);
        if (!pm.TryGetProperty("switches", out JsonElement swEl))
        {
            return dict;
        }

        foreach (JsonElement s in swEl.EnumerateArray())
        {
            string id = s.GetProperty("id").GetString()!;
            int? partIndex = s.TryGetProperty("part_index", out JsonElement piEl) ? piEl.GetInt32() : null;
            bool startsHidden = s.TryGetProperty("starts_hidden", out JsonElement shEl) && shEl.GetBoolean();
            bool startsEthereal = s.TryGetProperty("starts_ethereal", out JsonElement seEl) && seEl.GetBoolean();
            string? initialMat = s.TryGetProperty("material", out JsonElement mEl) ? mEl.GetString() : null;
            dict[id] = new PlaceSwitchDef(id, partIndex, startsHidden, startsEthereal, initialMat);
        }

        return dict;
    }

    public static List<PlaceLightDef> ReadTopLevelLights(Definition area) =>
        ReadLightList(area.Json, "$.lights");

    private static List<PlaceLightDef> ReadLights(JsonElement pm) =>
        ReadLightList(pm, "$.place_mesh.lights");

    private static List<PlaceLightDef> ReadLightList(JsonElement container, string pathPrefix)
    {
        List<PlaceLightDef> list = [];
        if (!container.TryGetProperty("lights", out JsonElement lightsEl) || lightsEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        int i = 0;
        foreach (JsonElement l in lightsEl.EnumerateArray())
        {
            string id = l.GetProperty("id").GetString()!;
            JsonElement posEl = l.GetProperty("pos");
            SpatialVec3 pos = new(posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
            string color = l.TryGetProperty("color", out JsonElement cEl) ? cEl.GetString()! : "#ffddaa";
            float intensity = l.TryGetProperty("intensity", out JsonElement inEl) ? (float)inEl.GetDouble() : 2.0f;
            float range = l.TryGetProperty("range", out JsonElement rgEl) ? (float)rgEl.GetDouble() : 10.0f;
            bool startsOn = !l.TryGetProperty("starts_on", out JsonElement onEl) || onEl.GetBoolean();
            string? whenPath = l.TryGetProperty("when", out _) ? $"{pathPrefix}[{i}].when" : null;
            string mode = l.TryGetProperty("mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String
                ? modeEl.GetString()!
                : "steady";
            float speed = l.TryGetProperty("speed", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.Number
                ? (float)spEl.GetDouble()
                : 1.0f;
            float minIntensity = l.TryGetProperty("min_intensity", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number
                ? (float)minEl.GetDouble()
                : 0.35f;
            list.Add(new PlaceLightDef(id, pos, color, intensity, range, startsOn, whenPath, mode, speed, minIntensity, LightBeam.Read(l)));
            i++;
        }

        return list;
    }

    private static List<PlaceTriggerDef> ReadTriggers(JsonElement pm)
    {
        List<PlaceTriggerDef> list = [];
        if (!pm.TryGetProperty("triggers", out JsonElement triggersEl))
        {
            return list;
        }

        int i = 0;
        foreach (JsonElement t in triggersEl.EnumerateArray())
        {
            string id = t.GetProperty("id").GetString()!;
            string kind = t.GetProperty("kind").GetString()!;
            SpatialVec3? min = t.TryGetProperty("min", out JsonElement minEl)
                ? new SpatialVec3(minEl[0].GetDouble(), minEl[1].GetDouble(), minEl[2].GetDouble())
                : null;
            SpatialVec3? max = t.TryGetProperty("max", out JsonElement maxEl)
                ? new SpatialVec3(maxEl[0].GetDouble(), maxEl[1].GetDouble(), maxEl[2].GetDouble())
                : null;
            Facing? edge = null;
            if (t.TryGetProperty("edge", out JsonElement edgeEl) && Facings.TryParse(edgeEl.GetString()!, out Facing parsed))
            {
                edge = parsed;
            }

            double margin = t.TryGetProperty("margin", out JsonElement marginEl) ? marginEl.GetDouble() : 0.5;
            string? whenPath = t.TryGetProperty("when", out _) ? $"$.place_mesh.triggers[{i}].when" : null;
            bool once = t.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
            string? eventPath = t.TryGetProperty("event", out _) ? $"$.place_mesh.triggers[{i}].event" : null;

            PlaceTravelDef? travel = null;
            if (t.TryGetProperty("travel", out JsonElement trEl))
            {
                string trBase = $"$.place_mesh.triggers[{i}].travel";
                string? daysExpr = null;
                decimal daysConst = 0;
                if (trEl.TryGetProperty("days", out JsonElement dEl))
                {
                    if (dEl.ValueKind == JsonValueKind.Number)
                    {
                        daysConst = dEl.GetDecimal();
                    }
                    else
                    {
                        daysExpr = $"{trBase}.days";
                    }
                }

                string? costExpr = null;
                decimal costConst = 0;
                if (trEl.TryGetProperty("cost", out JsonElement cEl))
                {
                    if (cEl.ValueKind == JsonValueKind.Number)
                    {
                        costConst = cEl.GetDecimal();
                    }
                    else
                    {
                        costExpr = $"{trBase}.cost";
                    }
                }

                travel = new PlaceTravelDef(
                    AreaPath: $"{trBase}.area",
                    Entry: trEl.GetProperty("entry").GetString()!,
                    DaysExprPath: daysExpr,
                    DaysConst: daysConst,
                    Currency: trEl.TryGetProperty("currency", out JsonElement curEl) ? curEl.GetString() : null,
                    CostExprPath: costExpr,
                    CostConst: costConst,
                    Text: trEl.TryGetProperty("text", out JsonElement txEl) ? txEl.GetString() : null,
                    InsufficientEventPath: trEl.TryGetProperty("insufficient_event", out _) ? $"{trBase}.insufficient_event" : null,
                    Path: trBase,
                    Json: trEl.Clone());
            }

            string? onStayPath = t.TryGetProperty("on_stay", out _) ? $"$.place_mesh.triggers[{i}].on_stay" : null;
            int stayIntervalMs = t.TryGetProperty("stay_interval_ms", out JsonElement stayMsEl) ? Math.Max(1, stayMsEl.GetInt32()) : 1000;
            list.Add(new PlaceTriggerDef(id, kind, min, max, edge, margin, whenPath, once, eventPath, travel, onStayPath, stayIntervalMs));
            i++;
        }

        return list;
    }

    private static Dictionary<int, PlaceBinaryCutawayDef> ReadBinaryCutaways(JsonElement owner)
    {
        Dictionary<int, PlaceBinaryCutawayDef> dict = [];
        if (!owner.TryGetProperty("cutaways", out JsonElement cutawaysEl) || cutawaysEl.ValueKind != JsonValueKind.Array)
        {
            return dict;
        }

        foreach (JsonElement cutEl in cutawaysEl.EnumerateArray())
        {
            int partIndex = cutEl.GetProperty("part_index").GetInt32();
            string roofId = cutEl.GetProperty("roof").GetString()!;
            string role = cutEl.GetProperty("role").GetString()!;
            int? story = cutEl.TryGetProperty("story", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number
                ? stEl.GetInt32()
                : null;
            Facing? facing = cutEl.TryGetProperty("facing", out JsonElement fEl)
                && fEl.ValueKind == JsonValueKind.String
                && Facings.TryParse(fEl.GetString()!, out Facing parsed)
                ? parsed
                : null;
            bool? solid = cutEl.TryGetProperty("solid", out JsonElement sEl)
                && (sEl.ValueKind == JsonValueKind.True || sEl.ValueKind == JsonValueKind.False)
                ? sEl.GetBoolean()
                : null;
            dict[partIndex] = new PlaceBinaryCutawayDef(partIndex, roofId, role, story, facing, solid);
        }

        return dict;
    }

    private static void AppendBinaryMesh(
        PlaceMeshBinary bin,
        string prefix,
        Matrix4x4 xform,
        bool talesAxes,
        Dictionary<string, int> materialById,
        Dictionary<string, PlaceDoorDef> doors,
        Dictionary<int, PlaceDoorDef> doorByIndex,
        Dictionary<string, PlaceSwitchDef> switches,
        Dictionary<int, PlaceSwitchDef> switchByIndex,
        Dictionary<int, PlaceBinaryCutawayDef> cutawaysByPartIndex,
        List<CompiledPlaceMeshPart> output,
        ref ulong nextPartId)
    {
        bool hasTransform = xform != Matrix4x4.Identity;
        Matrix4x4.Invert(xform, out Matrix4x4 inv);
        Matrix4x4 normalMatrix = Matrix4x4.Transpose(inv);

        ReadOnlySpan<Vector3> allPos = bin.Positions.Span;
        ReadOnlySpan<Vector3> allNorm = bin.Normals.Span;
        ReadOnlySpan<Vector2> allUv = bin.Uvs.Span;
        ReadOnlySpan<Vector3> allTravel = bin.Travel.Span;
        ReadOnlySpan<uint> allIdx = bin.Indices.Span;

        for (int p = 0; p < bin.Parts.Count; p++)
        {
            PlaceMeshBinaryPart bp = bin.Parts[p];
            Vector3[] positions = new Vector3[bp.VertexCount];
            Vector3[] normals = new Vector3[bp.VertexCount];
            Vector2[] uvs = new Vector2[bp.VertexCount];
            Vector3[] travel = new Vector3[bp.VertexCount];

            for (int v = 0; v < bp.VertexCount; v++)
            {
                Vector3 rawPos = allPos[bp.VertexStart + v];
                Vector3 rawNorm = allNorm[bp.VertexStart + v];
                Vector3 rawTrv = allTravel[bp.VertexStart + v];
                if (talesAxes)
                {
                    rawPos = new Vector3(rawPos.X, rawPos.Z, rawPos.Y);
                    rawNorm = new Vector3(rawNorm.X, rawNorm.Z, rawNorm.Y);
                    rawTrv = new Vector3(rawTrv.X, rawTrv.Z, rawTrv.Y);
                }

                positions[v] = hasTransform ? Vector3.Transform(rawPos, xform) : rawPos;
                Vector3 n = hasTransform ? Vector3.TransformNormal(rawNorm, normalMatrix) : rawNorm;
                normals[v] = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitY;
                uvs[v] = allUv[bp.VertexStart + v];
                travel[v] = hasTransform ? Vector3.TransformNormal(rawTrv, xform) : rawTrv;
            }

            uint[] indices = allIdx.Slice(bp.IndexStart, bp.IndexCount).ToArray();
            List<CompiledPlaceMeshGroup> groups = new(bp.Groups.Count);
            foreach (PlaceMeshBinaryGroup g in bp.Groups)
            {
                groups.Add(new CompiledPlaceMeshGroup(g.Material, (uint)g.Start, (uint)g.Count));
            }

            string? doorId = null;
            bool restOpen = true;
            if (bp.Door is int dIdx)
            {
                if (doorByIndex.TryGetValue(dIdx, out PlaceDoorDef? dDef))
                {
                    doorId = dDef.Id;
                    restOpen = dDef.RestOpen;
                }
                else
                {
                    doorId = $"door_{dIdx}";
                }
            }

            string? switchId = null;
            bool startsEthereal = false;
            if (bp.Switch is int sIdx)
            {
                if (switchByIndex.TryGetValue(sIdx, out PlaceSwitchDef? sDef))
                {
                    switchId = sDef.Id;
                    startsEthereal = sDef.StartsEthereal;
                }
                else
                {
                    switchId = $"switch_{sIdx}";
                }
            }

            cutawaysByPartIndex.TryGetValue(p, out PlaceBinaryCutawayDef? cutaway);

            output.Add(new CompiledPlaceMeshPart(
                Id: $"{prefix}_p{p}",
                CollisionPartId: nextPartId++,
                DoorId: doorId,
                SwitchId: switchId,
                SurfaceId: null,
                StartsHidden: bp.StartsHidden,
                StartsEthereal: startsEthereal,
                Solid: cutaway?.Solid ?? bp.Solid,
                RestOpen: restOpen,
                Positions: positions,
                Normals: normals,
                Uvs: uvs,
                Travel: travel,
                Indices: indices,
                Groups: groups,
                CutawayRoofId: cutaway?.RoofId,
                CutawayRole: cutaway?.Role,
                CutawayStory: cutaway?.Story,
                CutawayFacing: cutaway?.Facing));
        }
    }

    private static void AppendInlinePart(
        JsonElement partEl,
        string defaultId,
        Matrix4x4 xform,
        Dictionary<string, int> materialById,
        List<PlaceMeshMaterialDef> materials,
        Dictionary<string, PlaceDoorDef> doors,
        Dictionary<string, PlaceSwitchDef> switches,
        List<CompiledPlaceMeshPart> output,
        ref ulong nextPartId)
    {
        string id = partEl.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()! : defaultId;
        string? doorId = partEl.TryGetProperty("door", out JsonElement dEl) ? dEl.GetString() : null;
        string? switchId = partEl.TryGetProperty("switch", out JsonElement sEl) ? sEl.GetString() : null;
        string? surfaceId = partEl.TryGetProperty("surface", out JsonElement sfEl) ? sfEl.GetString() : null;
        string? cutawayRoofId = null;
        string? cutawayRole = null;
        int? cutawayStory = null;
        Facing? cutawayFacing = null;
        if (partEl.TryGetProperty("cutaway", out JsonElement cutEl) && cutEl.ValueKind == JsonValueKind.Object)
        {
            cutawayRoofId = cutEl.TryGetProperty("roof", out JsonElement crEl) ? crEl.GetString() : null;
            cutawayRole = cutEl.TryGetProperty("role", out JsonElement roleEl) ? roleEl.GetString() : null;
            if (cutEl.TryGetProperty("story", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number)
            {
                cutawayStory = stEl.GetInt32();
            }

            if (cutEl.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String
                && Facings.TryParse(fEl.GetString()!, out Facing parsedFacing))
            {
                cutawayFacing = parsedFacing;
            }
        }

        bool startsHidden = (partEl.TryGetProperty("starts_hidden", out JsonElement shEl) && shEl.GetBoolean())
            || string.Equals(cutawayRole, "front_wall_stub", StringComparison.Ordinal);
        bool startsEthereal = partEl.TryGetProperty("starts_ethereal", out JsonElement seEl) && seEl.GetBoolean();
        bool solid = partEl.TryGetProperty("solid", out JsonElement solEl)
            ? solEl.GetBoolean()
            : !string.Equals(cutawayRole, "front_wall_stub", StringComparison.Ordinal);

        int defaultMat = ResolveMat(partEl, "material", materialById, materials.Count, 0);

        PlaceDoorDef? doorDef = doorId is not null && doors.TryGetValue(doorId, out PlaceDoorDef? dd) ? dd : null;
        bool restOpen = doorDef?.RestOpen ?? false;
        Vector3 defaultTravel = doorDef?.TravelEngine ?? Vector3.Zero;

        if (switchId is not null && switches.TryGetValue(switchId, out PlaceSwitchDef? sd))
        {
            startsHidden |= sd.StartsHidden;
            startsEthereal |= sd.StartsEthereal;
        }

        List<Vector3> positions = [];
        List<Vector3> normals = [];
        List<Vector2> uvs = [];
        List<Vector3> travel = [];
        List<uint> indices = [];
        List<CompiledPlaceMeshGroup> groups = [];

        // Raw indexed vertices/indices.
        if (partEl.TryGetProperty("vertices", out JsonElement vertsEl) && partEl.TryGetProperty("indices", out JsonElement idxEl))
        {
            int count = vertsEl.GetArrayLength();
            bool hasNormals = partEl.TryGetProperty("normals", out JsonElement normsEl) && normsEl.GetArrayLength() == count;
            bool hasUvs = partEl.TryGetProperty("uvs", out JsonElement uvsEl) && uvsEl.GetArrayLength() == count;
            bool hasTravel = partEl.TryGetProperty("travel", out JsonElement trvEl) && trvEl.GetArrayLength() == count;

            for (int i = 0; i < count; i++)
            {
                JsonElement v = vertsEl[i];
                // Tales (X east, Y south, Z up) -> Engine (X, Z, Y)
                positions.Add(new Vector3((float)v[0].GetDouble(), (float)v[2].GetDouble(), (float)v[1].GetDouble()));
                if (hasNormals)
                {
                    JsonElement n = normsEl[i];
                    normals.Add(Vector3.Normalize(new Vector3((float)n[0].GetDouble(), (float)n[2].GetDouble(), (float)n[1].GetDouble())));
                }
                else
                {
                    normals.Add(Vector3.UnitY);
                }

                uvs.Add(hasUvs ? new Vector2((float)uvsEl[i][0].GetDouble(), (float)uvsEl[i][1].GetDouble()) : Vector2.Zero);
                travel.Add(hasTravel
                    ? new Vector3((float)trvEl[i][0].GetDouble(), (float)trvEl[i][2].GetDouble(), (float)trvEl[i][1].GetDouble())
                    : defaultTravel);
            }

            foreach (JsonElement idxVal in idxEl.EnumerateArray())
            {
                indices.Add(idxVal.GetUInt32());
            }

            if (partEl.TryGetProperty("groups", out JsonElement groupsEl))
            {
                foreach (JsonElement g in groupsEl.EnumerateArray())
                {
                    int matIdx = ResolveMat(g, "material", materialById, materials.Count, defaultMat);
                    groups.Add(new CompiledPlaceMeshGroup(matIdx, g.GetProperty("start").GetUInt32(), g.GetProperty("count").GetUInt32()));
                }
            }
            else if (indices.Count > 0)
            {
                groups.Add(new CompiledPlaceMeshGroup(defaultMat, 0u, (uint)indices.Count));
            }
        }

        // High-level boxes, ramps, quads (group triangles by material).
        Dictionary<int, List<(Vector3 P, Vector3 N, Vector2 Uv, Vector3 T)>> byMat = [];

        void AddTri(int mat, Vector3 a, Vector3 b, Vector3 c, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector3? explicitNormal = null)
        {
            Vector3 n = explicitNormal ?? ComputeNormal(a, b, c);
            if (!byMat.TryGetValue(mat, out var list))
            {
                list = [];
                byMat[mat] = list;
            }

            PlaceMeshMaterialDef mDef = materials[mat];
            Vector2 s = new(mDef.UvScaleU, mDef.UvScaleV);
            list.Add((a, n, uvA * s, defaultTravel));
            list.Add((b, n, uvB * s, defaultTravel));
            list.Add((c, n, uvC * s, defaultTravel));
        }

        void AddQuad(int mat, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 uvD)
        {
            Vector3 n = ComputeNormal(a, b, c);
            AddTri(mat, a, b, c, uvA, uvB, uvC, n);
            AddTri(mat, a, c, d, uvA, uvC, uvD, n);
        }

        if (partEl.TryGetProperty("boxes", out JsonElement boxesEl))
        {
            foreach (JsonElement boxEl in boxesEl.EnumerateArray())
            {
                int mat = ResolveMat(boxEl, "material", materialById, materials.Count, defaultMat);
                JsonElement minEl = boxEl.GetProperty("min");
                JsonElement maxEl = boxEl.GetProperty("max");
                float x0 = (float)minEl[0].GetDouble(), x1 = (float)maxEl[0].GetDouble();
                float z0 = (float)minEl[1].GetDouble(), z1 = (float)maxEl[1].GetDouble();
                float y0 = (float)minEl[2].GetDouble(), y1 = (float)maxEl[2].GetDouble();
                float dx = MathF.Max(0.01f, x1 - x0);
                float dy = MathF.Max(0.01f, y1 - y0);
                float dz = MathF.Max(0.01f, z1 - z0);
                if (boxEl.TryGetProperty("uv_scale", out JsonElement buv) && buv.GetArrayLength() >= 2)
                {
                    dx *= (float)buv[0].GetDouble();
                    dy *= (float)buv[1].GetDouble();
                    dz *= (float)buv[0].GetDouble();
                }

                // Top (+Y)
                AddQuad(mat, new(x0, y1, z0), new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(0, 0), new(0, dz), new(dx, dz), new(dx, 0));
                // Bottom (-Y)
                AddQuad(mat, new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1), new(0, 0), new(dx, 0), new(dx, dz), new(0, dz));
                // North (-Z)
                AddQuad(mat, new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0), new(x1, y0, z0), new(0, 0), new(0, dy), new(dx, dy), new(dx, 0));
                // South (+Z)
                AddQuad(mat, new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1), new(x0, y0, z1), new(0, 0), new(0, dy), new(dx, dy), new(dx, 0));
                // West (-X)
                AddQuad(mat, new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0), new(x0, y0, z0), new(0, 0), new(0, dy), new(dz, dy), new(dz, 0));
                // East (+X)
                AddQuad(mat, new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1), new(0, 0), new(0, dy), new(dz, dy), new(dz, 0));
            }
        }

        if (partEl.TryGetProperty("ramps", out JsonElement rampsEl))
        {
            foreach (JsonElement rampEl in rampsEl.EnumerateArray())
            {
                int mat = ResolveMat(rampEl, "material", materialById, materials.Count, defaultMat);
                JsonElement minEl = rampEl.GetProperty("min");
                JsonElement maxEl = rampEl.GetProperty("max");
                Facings.TryParse(rampEl.GetProperty("rise_toward").GetString()!, out Facing rise);
                float x0 = (float)minEl[0].GetDouble(), x1 = (float)maxEl[0].GetDouble();
                float z0 = (float)minEl[1].GetDouble(), z1 = (float)maxEl[1].GetDouble();
                float y0 = (float)minEl[2].GetDouble(), y1 = (float)maxEl[2].GetDouble();
                Vector3 nw0 = new(x0, y0, z0), ne0 = new(x1, y0, z0), sw0 = new(x0, y0, z1), se0 = new(x1, y0, z1);
                Vector3 nw1 = new(x0, y1, z0), ne1 = new(x1, y1, z0), sw1 = new(x0, y1, z1), se1 = new(x1, y1, z1);
                Vector2 u00 = new(0, 0), u01 = new(0, 1), u11 = new(1, 1), u10 = new(1, 0);

                AddQuad(mat, nw0, ne0, se0, sw0, u00, u10, u11, u01);
                switch (rise)
                {
                    case Facing.East:
                        AddQuad(mat, nw0, sw0, se1, ne1, u00, u01, u11, u10);
                        AddQuad(mat, ne0, ne1, se1, se0, u00, u01, u11, u10);
                        AddTri(mat, nw0, ne1, ne0, u00, u11, u10);
                        AddTri(mat, se0, se1, sw0, u00, u01, u10);
                        break;
                    case Facing.West:
                        AddQuad(mat, nw1, sw1, se0, ne0, u00, u01, u11, u10);
                        AddQuad(mat, sw0, sw1, nw1, nw0, u00, u01, u11, u10);
                        AddTri(mat, nw0, nw1, ne0, u00, u01, u10);
                        AddTri(mat, se0, sw1, sw0, u00, u11, u10);
                        break;
                    case Facing.South:
                        AddQuad(mat, nw0, sw1, se1, ne0, u00, u01, u11, u10);
                        AddQuad(mat, se0, se1, sw1, sw0, u00, u01, u11, u10);
                        AddTri(mat, sw0, sw1, nw0, u00, u01, u10);
                        AddTri(mat, ne0, se1, se0, u00, u11, u10);
                        break;
                    default:
                        AddQuad(mat, nw1, sw0, se0, ne1, u00, u01, u11, u10);
                        AddQuad(mat, nw0, nw1, ne1, ne0, u00, u01, u11, u10);
                        AddTri(mat, sw0, nw1, nw0, u00, u11, u10);
                        AddTri(mat, ne0, ne1, se0, u00, u01, u10);
                        break;
                }
            }
        }

        if (partEl.TryGetProperty("quads", out JsonElement quadsEl))
        {
            foreach (JsonElement quadEl in quadsEl.EnumerateArray())
            {
                int mat = ResolveMat(quadEl, "material", materialById, materials.Count, defaultMat);
                JsonElement c = quadEl.GetProperty("corners");
                Vector3 a = new((float)c[0][0].GetDouble(), (float)c[0][2].GetDouble(), (float)c[0][1].GetDouble());
                Vector3 b = new((float)c[1][0].GetDouble(), (float)c[1][2].GetDouble(), (float)c[1][1].GetDouble());
                Vector3 c3 = new((float)c[2][0].GetDouble(), (float)c[2][2].GetDouble(), (float)c[2][1].GetDouble());
                Vector3 d = new((float)c[3][0].GetDouble(), (float)c[3][2].GetDouble(), (float)c[3][1].GetDouble());
                Vector2 ua = new(0, 0), ub = new(1, 0), uc = new(1, 1), ud = new(0, 1);
                if (quadEl.TryGetProperty("uvs", out JsonElement qUvs) && qUvs.GetArrayLength() >= 4)
                {
                    ua = new((float)qUvs[0][0].GetDouble(), (float)qUvs[0][1].GetDouble());
                    ub = new((float)qUvs[1][0].GetDouble(), (float)qUvs[1][1].GetDouble());
                    uc = new((float)qUvs[2][0].GetDouble(), (float)qUvs[2][1].GetDouble());
                    ud = new((float)qUvs[3][0].GetDouble(), (float)qUvs[3][1].GetDouble());
                }

                AddQuad(mat, a, b, c3, d, ua, ub, uc, ud);
            }
        }

        foreach ((int mat, var verts) in byMat.OrderBy(kv => kv.Key))
        {
            uint groupStart = (uint)indices.Count;
            foreach (var item in verts)
            {
                uint vIdx = (uint)positions.Count;
                positions.Add(item.P);
                normals.Add(item.N);
                uvs.Add(item.Uv);
                travel.Add(item.T);
                indices.Add(vIdx);
            }

            groups.Add(new CompiledPlaceMeshGroup(mat, groupStart, (uint)verts.Count));
        }

        if (positions.Count == 0 || indices.Count == 0)
        {
            return;
        }

        Vector3[] posArr = positions.ToArray();
        Vector3[] normArr = normals.ToArray();
        Vector3[] trvArr = travel.ToArray();
        if (xform != Matrix4x4.Identity)
        {
            Matrix4x4.Invert(xform, out Matrix4x4 inv);
            Matrix4x4 normalMatrix = Matrix4x4.Transpose(inv);
            for (int i = 0; i < posArr.Length; i++)
            {
                posArr[i] = Vector3.Transform(posArr[i], xform);
                Vector3 n = Vector3.TransformNormal(normArr[i], normalMatrix);
                normArr[i] = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitY;
                trvArr[i] = Vector3.TransformNormal(trvArr[i], xform);
            }
        }

        output.Add(new CompiledPlaceMeshPart(
            Id: id,
            CollisionPartId: nextPartId++,
            DoorId: doorId,
            SwitchId: switchId,
            SurfaceId: surfaceId,
            StartsHidden: startsHidden,
            StartsEthereal: startsEthereal,
            Solid: solid,
            RestOpen: restOpen,
            Positions: posArr,
            Normals: normArr,
            Uvs: uvs.ToArray(),
            Travel: trvArr,
            Indices: indices.ToArray(),
            Groups: groups,
            CutawayRoofId: cutawayRoofId,
            CutawayRole: cutawayRole,
            CutawayStory: cutawayStory,
            CutawayFacing: cutawayFacing));
    }

    private static int ResolveMat(JsonElement obj, string prop, Dictionary<string, int> byId, int count, int fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el))
        {
            return fallback;
        }

        if (el.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(el.GetInt32(), 0, Math.Max(0, count - 1));
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString()!;
            if (byId.TryGetValue(s, out int idx))
            {
                return idx;
            }

            if (int.TryParse(s, out int parsed))
            {
                return Math.Clamp(parsed, 0, Math.Max(0, count - 1));
            }
        }

        return fallback;
    }

    private static Vector3 ComputeNormal(Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 cross = Vector3.Cross(b - a, c - a);
        return cross.LengthSquared() > 1e-8f ? Vector3.Normalize(cross) : Vector3.UnitY;
    }

    private static (SpatialVec3 Min, SpatialVec3 Max) ComputeBounds(Definition area, List<CompiledPlaceMeshPart> parts)
    {
        if (ContinuousAreaConfig.IsContinuous(area))
        {
            ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(area);
            return (cfg.BoundsMin, cfg.BoundsMax);
        }

        if (parts.Count == 0)
        {
            return (new SpatialVec3(0, 0, 0), new SpatialVec3(32, 32, 16));
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (CompiledPlaceMeshPart part in parts)
        {
            foreach (Vector3 v in part.Positions)
            {
                // Engine (X, Y up, Z south) -> Tales (X, Y=Z, Z=Y)
                if (v.X < minX) minX = v.X;
                if (v.X > maxX) maxX = v.X;
                if (v.Z < minY) minY = v.Z;
                if (v.Z > maxY) maxY = v.Z;
                if (v.Y < minZ) minZ = v.Y;
                if (v.Y > maxZ) maxZ = v.Y;
            }
        }

        return (new SpatialVec3(minX, minY, minZ), new SpatialVec3(maxX, maxY, maxZ));
    }

    /// <summary>
    /// Packs all compiled parts of this place mesh (already in Engine axes) into a compact
    /// <c>PRMESH02</c> binary document along with the door, switch, and cutaway <c>part_index</c>
    /// bindings needed by <c>place_mesh</c> JSON.
    /// </summary>
    public PackedPlaceMeshBinary PackToBinary() => PackSubsetToBinary(Parts);

    /// <summary>
    /// Packs a subset of compiled parts (for example one spatial streaming sector) into a
    /// compact <c>PRMESH02</c> binary document with local 0-based <c>part_index</c> cutaway bindings.
    /// </summary>
    public PackedPlaceMeshBinary PackSubsetToBinary(IReadOnlyList<CompiledPlaceMeshPart> subset)
    {
        List<Vector3> positions = [];
        List<Vector3> normals = [];
        List<Vector2> uvs = [];
        List<Vector3> travel = [];
        List<uint> indices = [];
        List<PlaceMeshBinaryPart> binaryParts = [];
        Dictionary<string, int> doorPartIndices = new(StringComparer.Ordinal);
        Dictionary<string, int> switchPartIndices = new(StringComparer.Ordinal);
        List<PlaceBinaryCutawayDef> cutaways = [];
        List<string> warnings = [];

        // Preserve any explicit door/switch part_index assignments first.
        HashSet<int> usedDoorIndices = [];
        foreach (PlaceDoorDef d in Doors.Values)
        {
            if (d.PartIndex is int pi && pi >= 0)
            {
                doorPartIndices[d.Id] = pi;
                usedDoorIndices.Add(pi);
            }
        }

        int nextDoorIndex = 0;
        int AllocDoorIndex(string doorId)
        {
            if (doorPartIndices.TryGetValue(doorId, out int existing))
            {
                return existing;
            }

            while (usedDoorIndices.Contains(nextDoorIndex))
            {
                nextDoorIndex++;
            }

            int assigned = nextDoorIndex++;
            doorPartIndices[doorId] = assigned;
            usedDoorIndices.Add(assigned);
            return assigned;
        }

        HashSet<int> usedSwitchIndices = [];
        foreach (PlaceSwitchDef sw in Switches.Values)
        {
            if (sw.PartIndex is int pi && pi >= 0)
            {
                switchPartIndices[sw.Id] = pi;
                usedSwitchIndices.Add(pi);
            }
        }

        int nextSwitchIndex = 0;
        int AllocSwitchIndex(string switchId)
        {
            if (switchPartIndices.TryGetValue(switchId, out int existing))
            {
                return existing;
            }

            while (usedSwitchIndices.Contains(nextSwitchIndex))
            {
                nextSwitchIndex++;
            }

            int assigned = nextSwitchIndex++;
            switchPartIndices[switchId] = assigned;
            usedSwitchIndices.Add(assigned);
            return assigned;
        }

        foreach (CompiledPlaceMeshPart part in subset)
        {
            if (part.Positions.Length == 0 || part.Indices.Length == 0)
            {
                continue;
            }

            if (part.SurfaceId is not null)
            {
                warnings.Add($"Part '{part.Id}' declares surface '{part.SurfaceId}', which PRMESH02 does not encode; keep surface parts inline if continuous surface rules are required.");
            }

            int partIdx = binaryParts.Count;
            int vStart = positions.Count;
            int iStart = indices.Count;
            positions.AddRange(part.Positions);
            normals.AddRange(part.Normals);
            uvs.AddRange(part.Uvs);
            travel.AddRange(part.Travel);
            indices.AddRange(part.Indices);

            PlaceMeshBinaryGroup[] groups = new PlaceMeshBinaryGroup[part.Groups.Count];
            for (int g = 0; g < part.Groups.Count; g++)
            {
                CompiledPlaceMeshGroup cg = part.Groups[g];
                groups[g] = new PlaceMeshBinaryGroup(cg.MaterialIndex, (int)cg.Start, (int)cg.Count);
            }

            int? doorIdx = part.DoorId is not null ? AllocDoorIndex(part.DoorId) : null;
            int? switchIdx = part.SwitchId is not null ? AllocSwitchIndex(part.SwitchId) : null;
            bool effectiveSolid = part.Solid && (switchIdx is not null || !part.StartsEthereal);

            binaryParts.Add(new PlaceMeshBinaryPart(
                Door: doorIdx,
                Switch: switchIdx,
                StartsHidden: part.StartsHidden,
                VertexStart: vStart,
                VertexCount: part.Positions.Length,
                IndexStart: iStart,
                IndexCount: part.Indices.Length,
                Groups: groups,
                Solid: effectiveSolid));

            if (part.CutawayRoofId is not null && part.CutawayRole is not null)
            {
                cutaways.Add(new PlaceBinaryCutawayDef(
                    PartIndex: partIdx,
                    RoofId: part.CutawayRoofId,
                    Role: part.CutawayRole,
                    Story: part.CutawayStory,
                    Facing: part.CutawayFacing,
                    Solid: effectiveSolid ? null : false));
            }
        }

        PlaceMeshBinary binary = new(
            positions.ToArray(),
            normals.ToArray(),
            uvs.ToArray(),
            travel.ToArray(),
            indices.ToArray(),
            binaryParts.ToArray());

        return new PackedPlaceMeshBinary(binary, doorPartIndices, switchPartIndices, cutaways, warnings);
    }
}
