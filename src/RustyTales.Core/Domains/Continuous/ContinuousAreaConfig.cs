using System.Runtime.CompilerServices;
using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Flight tuning and guard for a continuous 3D area.</summary>
public sealed record ContinuousFlightConfig(
    string? WhenPath,
    double Speed,
    double Acceleration,
    double Drag,
    double Ceiling);

/// <summary>Falling-height threshold and landing event hook for a continuous 3D area.</summary>
public sealed record ContinuousFallConfig(
    double SafeHeight,
    string? EventPath,
    string? HeightVar);

/// <summary>Conditional speed multiplier override on a continuous surface rule.</summary>
public sealed record ContinuousSurfaceSpeedOverride(
    string WhenPath,
    double Scale);

/// <summary>Surface rule classifying ground/fluid/hazard/slippery terrain with movement multipliers, optional guards, and enter/stay hooks.</summary>
public sealed record ContinuousSurfaceRule(
    string Id,
    string Kind,
    double SpeedScale,
    double JumpScale,
    string? OnEnterEventPath,
    SpatialVec3? Min,
    SpatialVec3? Max,
    string? OnStayEventPath = null,
    int StayIntervalMs = 1000,
    string? WhenPath = null,
    string? PassableWhenPath = null,
    IReadOnlyList<ContinuousSurfaceSpeedOverride>? SpeedScaleWhen = null,
    string? Refusal = null);

/// <summary>Inline solid axis-aligned 3D box in a continuous area's geometry block.</summary>
public sealed record ContinuousBox(
    SpatialVec3 Min,
    SpatialVec3 Max,
    string? SurfaceId,
    string? Color);

/// <summary>Inline sloped 3D wedge ramp in a continuous area's geometry block.</summary>
public sealed record ContinuousRamp(
    SpatialVec3 Min,
    SpatialVec3 Max,
    Facing RiseToward,
    string? SurfaceId,
    string? Color);

/// <summary>Inline 3D collision &amp; preview geometry declared under <c>area.continuous.geometry</c>.</summary>
public sealed record ContinuousGeometry(
    double? FloorZ,
    string? FloorSurfaceId,
    IReadOnlyList<ContinuousBox> Boxes,
    IReadOnlyList<ContinuousRamp> Ramps);

/// <summary>Reticle targeting parameters for 3D world-space interaction in a continuous area.</summary>
public sealed record ContinuousReticleConfig(
    double Reach = 3.5,
    double ConeAngle = 40.0,
    double ElevationTolerance = 50.0,
    double ScanRadius = 12.0)
{
    public static ContinuousReticleConfig Default { get; } = new();
}

/// <summary>Compiled continuous 3D area configuration read from <c>area.continuous</c>.</summary>
public sealed record ContinuousAreaConfig(
    SpatialVec3 BoundsMin,
    SpatialVec3 BoundsMax,
    double EyeHeight,
    double BodyRadius,
    double BodyHeight,
    double WalkSpeed,
    double StrafeSpeed,
    double TurnSpeed,
    double PitchSpeed,
    double PitchMin,
    double PitchMax,
    double MaxSlopeDegrees,
    double StepHeight,
    double JumpSpeed,
    double Gravity,
    double AirControl,
    bool Indoor,
    ContinuousFlightConfig? Flight,
    ContinuousFallConfig? Fall,
    IReadOnlyList<ContinuousSurfaceRule> Surfaces,
    ContinuousGeometry? Geometry,
    ContinuousReticleConfig? Reticle = null,
    string Controls = "standard",
    double? Fov = null,
    double SprintScale = 1.6,
    double SprintSpeed = 0.0,
    string? PrimaryAction = null,
    IReadOnlyList<string>? HotbarItems = null,
    double? GroundAcceleration = null,
    double? GroundBraking = null,
    double? GroundFriction = null,
    IReadOnlyList<string>? HotbarSlots = null,
    string? FpsViewmodel = null,
    double StepDistance = 1.0,
    string StepMode = "distance",
    bool PushLooseObjects = true)
{
    public double BodyCenterHeight => BodyHeight * 0.5;

    public double EffectiveSprintScale => SprintSpeed > 0 && WalkSpeed > 0
        ? SprintSpeed / WalkSpeed
        : Math.Max(1.0, SprintScale);

    public static string ResolveFpsViewmodel(Definition area, Definition campaign)
    {
        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("fps_viewmodel", out JsonElement aEl)
            && aEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(aEl.GetString()))
        {
            return aEl.GetString()!;
        }

        if (campaign.Json.TryGetProperty("camera", out JsonElement cam)
            && cam.TryGetProperty("fps_viewmodel", out JsonElement cEl)
            && cEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(cEl.GetString()))
        {
            return cEl.GetString()!;
        }

        return "sprite";
    }

    public static bool UseRiggedFpsViewmodel(Definition area, Definition campaign)
    {
        string mode = ResolveFpsViewmodel(area, campaign);
        return string.Equals(mode, "rigged_body", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "headless_figure", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveControls(Definition area, Definition campaign)
    {
        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("controls", out JsonElement cEl)
            && cEl.ValueKind == JsonValueKind.String)
        {
            return cEl.GetString()!;
        }

        if (campaign.Json.TryGetProperty("camera", out JsonElement cam)
            && cam.TryGetProperty("controls", out JsonElement camCtrl)
            && camCtrl.ValueKind == JsonValueKind.String)
        {
            return camCtrl.GetString()!;
        }

        return "standard";
    }

    public static double ResolveFov(Definition area, Definition campaign)
    {
        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("fov", out JsonElement fovEl)
            && fovEl.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(fovEl.GetDouble(), 30.0, 130.0);
        }

        if (campaign.Json.TryGetProperty("camera", out JsonElement cam)
            && cam.TryGetProperty("fov", out JsonElement camFov)
            && camFov.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(camFov.GetDouble(), 30.0, 130.0);
        }

        return string.Equals(ResolveControls(area, campaign), "fps", StringComparison.Ordinal) ? 90.0 : 70.0;
    }

    public static double ResolveMouseSensitivity(Definition campaign) =>
        campaign.Json.TryGetProperty("camera", out JsonElement cam)
        && cam.TryGetProperty("mouse_sensitivity", out JsonElement sens)
        && sens.ValueKind == JsonValueKind.Number
            ? Math.Clamp(sens.GetDouble(), 0.02, 2.0)
            : 0.18;

    public static bool ResolveInvertY(Definition campaign) =>
        campaign.Json.TryGetProperty("camera", out JsonElement cam)
        && cam.TryGetProperty("invert_y", out JsonElement inv)
        && inv.ValueKind == JsonValueKind.True;

    public static string ResolveMovementMode(Definition area, Definition campaign)
    {
        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("movement_mode", out JsonElement modeEl)
            && modeEl.ValueKind == JsonValueKind.String)
        {
            return modeEl.GetString()!;
        }

        if (campaign.Json.TryGetProperty("camera", out JsonElement cam)
            && cam.TryGetProperty("movement_mode", out JsonElement camMode)
            && camMode.ValueKind == JsonValueKind.String)
        {
            return camMode.GetString()!;
        }

        return "free";
    }

    public static double ResolveStepStride(Definition area, Definition campaign)
    {
        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("step_stride", out JsonElement strideEl)
            && strideEl.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(strideEl.GetDouble(), 0.25, 16.0);
        }

        if (campaign.Json.TryGetProperty("camera", out JsonElement cam)
            && cam.TryGetProperty("step_stride", out JsonElement camStride)
            && camStride.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(camStride.GetDouble(), 0.25, 16.0);
        }

        return 2.0;
    }

    public static double ResolveTurnStepDegrees(Definition area, Definition campaign)
    {
        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.TryGetProperty("turn_step_degrees", out JsonElement turnEl)
            && turnEl.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(turnEl.GetDouble(), 5.0, 90.0);
        }

        if (campaign.Json.TryGetProperty("camera", out JsonElement cam)
            && cam.TryGetProperty("turn_step_degrees", out JsonElement camTurn)
            && camTurn.ValueKind == JsonValueKind.Number)
        {
            return Math.Clamp(camTurn.GetDouble(), 5.0, 90.0);
        }

        return 22.5;
    }

    /// <summary>
    /// The voxels to a cell's width of the area's own voxels when they stand in its collision session, so its walls and
    /// props are left out of the collision mesh; 0 when the mesh stands for them.
    /// </summary>
    public int VoxelWalls { get; init; }

    /// <summary>Whether a kit dresses those voxels, so that bodies meet them without its relief.</summary>
    public bool DressedWalls { get; init; }

    public SpatialSessionOptions ToSessionOptions() => new(
        ChunkSize: 32f,
        VoxelSize: VoxelWalls > 0 ? 1f / VoxelWalls : 0.25f,
        Radius: (float)BodyRadius,
        Height: (float)BodyHeight,
        MaxSlopeDegrees: (float)MaxSlopeDegrees,
        StepHeight: (float)StepHeight,
        WalkSpeed: (float)WalkSpeed,
        StrafeSpeed: (float)StrafeSpeed,
        JumpSpeed: (float)JumpSpeed,
        Gravity: (float)Gravity,
        AirControl: (float)AirControl,
        MaxSpeed: (float)Math.Max(WalkSpeed, StrafeSpeed) * 1.25f,
        GroundAcceleration: GroundAcceleration is double ga ? (float)ga : null,
        GroundBraking: GroundBraking is double gb ? (float)gb : null,
        GroundFriction: GroundFriction is double gf ? (float)gf : null,
        WalkedApart: DressedWalls);

    /// <summary>Returns integer grid dimensions covering a continuous area's horizontal bounds.</summary>
    public static (int Width, int Height) GridExtentOf(JsonElement continuous)
    {
        if (continuous.TryGetProperty("bounds", out JsonElement bounds)
            && bounds.TryGetProperty("max", out JsonElement maxEl)
            && maxEl.ValueKind == JsonValueKind.Array
            && maxEl.GetArrayLength() >= 2)
        {
            int w = Math.Max(1, (int)Math.Ceiling(maxEl[0].GetDouble()));
            int h = Math.Max(1, (int)Math.Ceiling(maxEl[1].GetDouble()));
            return (w, h);
        }

        return (32, 32);
    }

    public static bool IsContinuous(Definition? area) =>
        area is not null && area.Json.TryGetProperty("continuous", out _);

    private static readonly ConditionalWeakTable<Definition, ContinuousAreaConfig> Configs = [];

    /// <summary><c>area.continuous</c> as a typed configuration, read once for as long as the area's definition lives.</summary>
    public static ContinuousAreaConfig Read(Definition area) => Configs.GetValue(area, Parse);

    private static ContinuousAreaConfig Parse(Definition area)
    {
        JsonElement cont = area.Json.GetProperty("continuous");
        (SpatialVec3 min, SpatialVec3 max) = ReadBounds(area, cont);
        double eyeHeight = DoubleOr(cont, "eye_height", 1.5);
        double bodyRadius = DoubleOr(cont, "body_radius", 0.4);
        double bodyHeight = DoubleOr(cont, "body_height", 1.8);
        double walkSpeed = DoubleOr(cont, "walk_speed", 5.0);
        double strafeSpeed = DoubleOr(cont, "strafe_speed", 4.5);
        double turnSpeed = DoubleOr(cont, "turn_speed", 120.0);
        double pitchSpeed = DoubleOr(cont, "pitch_speed", 90.0);
        double pitchMin = DoubleOr(cont, "pitch_min", -70.0);
        double pitchMax = DoubleOr(cont, "pitch_max", 70.0);
        double maxSlope = DoubleOr(cont, "max_slope", 45.0);
        double stepHeight = DoubleOr(cont, "step_height", 0.5);
        double jumpSpeed = DoubleOr(cont, "jump_speed", 6.5);
        double gravity = DoubleOr(cont, "gravity", 18.0);
        double airControl = DoubleOr(cont, "air_control", 0.35);
        bool indoor = cont.TryGetProperty("indoor", out JsonElement indoorEl) && indoorEl.GetBoolean();

        ContinuousFlightConfig? flight = null;
        if (cont.TryGetProperty("flight", out JsonElement flightEl))
        {
            flight = new ContinuousFlightConfig(
                WhenPath: flightEl.TryGetProperty("when", out _) ? "$.continuous.flight.when" : null,
                Speed: DoubleOr(flightEl, "speed", 6.0),
                Acceleration: DoubleOr(flightEl, "acceleration", 24.0),
                Drag: DoubleOr(flightEl, "drag", 8.0),
                Ceiling: DoubleOr(flightEl, "ceiling", 16.0));
        }

        ContinuousFallConfig? fall = null;
        if (cont.TryGetProperty("fall", out JsonElement fallEl))
        {
            fall = new ContinuousFallConfig(
                SafeHeight: DoubleOr(fallEl, "safe_height", 3.0),
                EventPath: fallEl.TryGetProperty("event", out _) ? "$.continuous.fall.event" : null,
                HeightVar: fallEl.TryGetProperty("height_var", out JsonElement hv) ? hv.GetString() : null);
        }

        List<ContinuousSurfaceRule> surfaces = [];
        if (cont.TryGetProperty("surfaces", out JsonElement surfacesEl))
        {
            int idx = 0;
            foreach (JsonElement sEl in surfacesEl.EnumerateArray())
            {
                List<ContinuousSurfaceSpeedOverride>? speedOverrides = null;
                if (sEl.TryGetProperty("speed_scale_when", out JsonElement sswEl) && sswEl.ValueKind == JsonValueKind.Array)
                {
                    speedOverrides = [];
                    int ovIdx = 0;
                    foreach (JsonElement ovEl in sswEl.EnumerateArray())
                    {
                        speedOverrides.Add(new ContinuousSurfaceSpeedOverride(
                            WhenPath: $"$.continuous.surfaces[{idx}].speed_scale_when[{ovIdx}].when",
                            Scale: ovEl.GetProperty("scale").GetDouble()));
                        ovIdx++;
                    }
                }

                surfaces.Add(new ContinuousSurfaceRule(
                    Id: sEl.GetProperty("id").GetString()!,
                    Kind: sEl.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "ground",
                    SpeedScale: DoubleOr(sEl, "speed_scale", 1.0),
                    JumpScale: DoubleOr(sEl, "jump_scale", 1.0),
                    OnEnterEventPath: sEl.TryGetProperty("on_enter", out _) ? $"$.continuous.surfaces[{idx}].on_enter" : null,
                    Min: sEl.TryGetProperty("min", out JsonElement sMin) ? ReadVec3(sMin) : null,
                    Max: sEl.TryGetProperty("max", out JsonElement sMax) ? ReadVec3(sMax) : null,
                    OnStayEventPath: sEl.TryGetProperty("on_stay", out _) ? $"$.continuous.surfaces[{idx}].on_stay" : null,
                    StayIntervalMs: sEl.TryGetProperty("stay_interval_ms", out JsonElement stayEl) ? Math.Max(1, stayEl.GetInt32()) : 1000,
                    WhenPath: sEl.TryGetProperty("when", out _) ? $"$.continuous.surfaces[{idx}].when" : null,
                    PassableWhenPath: sEl.TryGetProperty("passable_when", out _) ? $"$.continuous.surfaces[{idx}].passable_when" : null,
                    SpeedScaleWhen: speedOverrides,
                    Refusal: sEl.TryGetProperty("refusal", out JsonElement refEl) && refEl.ValueKind == JsonValueKind.String ? refEl.GetString() : null));
                idx++;
            }
        }

        ContinuousGeometry? geometry = null;
        if (cont.TryGetProperty("geometry", out JsonElement geoEl))
        {
            double? floorZ = geoEl.TryGetProperty("floor_z", out JsonElement fzEl) ? fzEl.GetDouble() : null;
            string? floorSurface = geoEl.TryGetProperty("floor_surface", out JsonElement fsEl) ? fsEl.GetString() : null;
            List<ContinuousBox> boxes = [];
            if (geoEl.TryGetProperty("boxes", out JsonElement boxesEl))
            {
                foreach (JsonElement bEl in boxesEl.EnumerateArray())
                {
                    boxes.Add(new ContinuousBox(
                        ReadVec3(bEl.GetProperty("min")),
                        ReadVec3(bEl.GetProperty("max")),
                        bEl.TryGetProperty("surface", out JsonElement s) ? s.GetString() : null,
                        bEl.TryGetProperty("color", out JsonElement c) ? c.GetString() : null));
                }
            }

            List<ContinuousRamp> ramps = [];
            if (geoEl.TryGetProperty("ramps", out JsonElement rampsEl))
            {
                foreach (JsonElement rEl in rampsEl.EnumerateArray())
                {
                    Facings.TryParse(rEl.GetProperty("rise_toward").GetString()!, out Facing rise);
                    ramps.Add(new ContinuousRamp(
                        ReadVec3(rEl.GetProperty("min")),
                        ReadVec3(rEl.GetProperty("max")),
                        rise,
                        rEl.TryGetProperty("surface", out JsonElement s) ? s.GetString() : null,
                        rEl.TryGetProperty("color", out JsonElement c) ? c.GetString() : null));
                }
            }

            geometry = new ContinuousGeometry(floorZ, floorSurface, boxes, ramps);
        }

        ContinuousReticleConfig reticle = ContinuousReticleConfig.Default;
        if (cont.TryGetProperty("reticle", out JsonElement retEl))
        {
            reticle = new ContinuousReticleConfig(
                Reach: DoubleOr(retEl, "reach", 3.5),
                ConeAngle: DoubleOr(retEl, "cone_angle", 40.0),
                ElevationTolerance: DoubleOr(retEl, "elevation_tolerance", 50.0),
                ScanRadius: DoubleOr(retEl, "scan_radius", 12.0));
        }

        string controls = cont.TryGetProperty("controls", out JsonElement ctrlEl) && ctrlEl.ValueKind == JsonValueKind.String
            ? ctrlEl.GetString()!
            : "standard";
        double? fov = cont.TryGetProperty("fov", out JsonElement fovEl) && fovEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp(fovEl.GetDouble(), 30.0, 130.0)
            : null;
        double sprintScale = DoubleOr(cont, "sprint_scale", 1.6);
        double sprintSpeed = DoubleOr(cont, "sprint_speed", 0.0);
        string? primaryAction = cont.TryGetProperty("primary_action", out JsonElement paEl) && paEl.ValueKind == JsonValueKind.String
            ? paEl.GetString()
            : null;
        List<string>? hotbar = null;
        if (cont.TryGetProperty("hotbar_items", out JsonElement hbEl) && hbEl.ValueKind == JsonValueKind.Array)
        {
            hotbar = [];
            foreach (JsonElement entry in hbEl.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                {
                    hotbar.Add(entry.GetString()!);
                }
            }
        }

        List<string>? hotbarSlots = null;
        if (cont.TryGetProperty("hotbar_slots", out JsonElement hbsEl) && hbsEl.ValueKind == JsonValueKind.Array)
        {
            hotbarSlots = [];
            foreach (JsonElement entry in hbsEl.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                {
                    hotbarSlots.Add(entry.GetString()!);
                }
            }
        }

        double? groundAccel = cont.TryGetProperty("ground_acceleration", out JsonElement gaEl) && gaEl.ValueKind == JsonValueKind.Number && gaEl.GetDouble() > 0
            ? gaEl.GetDouble()
            : null;
        double? groundBraking = cont.TryGetProperty("ground_braking", out JsonElement gbEl) && gbEl.ValueKind == JsonValueKind.Number && gbEl.GetDouble() > 0
            ? gbEl.GetDouble()
            : null;
        double? groundFriction = cont.TryGetProperty("ground_friction", out JsonElement gfEl) && gfEl.ValueKind == JsonValueKind.Number && gfEl.GetDouble() >= 0
            ? gfEl.GetDouble()
            : null;

        string? fpsViewmodel = cont.TryGetProperty("fps_viewmodel", out JsonElement fvmEl) && fvmEl.ValueKind == JsonValueKind.String
            ? fvmEl.GetString()
            : null;
        double rawStepDistance = DoubleOr(cont, "step_distance", 1.0);
        double stepDistance = rawStepDistance > 0 && double.IsFinite(rawStepDistance) ? rawStepDistance : 1.0;
        string stepMode = cont.TryGetProperty("step_mode", out JsonElement smEl) && smEl.ValueKind == JsonValueKind.String
            ? smEl.GetString()!
            : "distance";
        bool pushLooseObjects = !cont.TryGetProperty("push_objects", out JsonElement pushEl) || pushEl.GetBoolean();

        return new ContinuousAreaConfig(
            min, max, eyeHeight, bodyRadius, bodyHeight,
            walkSpeed, strafeSpeed, turnSpeed, pitchSpeed, pitchMin, pitchMax,
            maxSlope, stepHeight, jumpSpeed, gravity, airControl, indoor,
            flight, fall, surfaces, geometry, reticle,
            controls, fov, sprintScale, sprintSpeed, primaryAction, hotbar,
            groundAccel, groundBraking, groundFriction, hotbarSlots, fpsViewmodel,
            stepDistance, stepMode, pushLooseObjects);
    }

    /// <summary>Resolves a continuous arrival <see cref="WorldPose"/> from an area's named entry.</summary>
    public WorldPose EntryPose(Definition area, JsonElement entry)
    {
        WorldPoint point;
        if (entry.TryGetProperty("pos", out JsonElement posEl))
        {
            point = new WorldPoint(area.QualifiedId, posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
        }
        else
        {
            JsonElement at = entry.GetProperty("at");
            point = CellPoint(area, at[0].GetInt32(), at[1].GetInt32());
        }

        double yaw;
        if (entry.TryGetProperty("yaw", out JsonElement yawEl))
        {
            yaw = NormalizeYaw(yawEl.GetDouble());
        }
        else
        {
            Facings.TryParse(entry.GetProperty("facing").GetString()!, out Facing facing);
            yaw = (int)facing * 90.0;
        }

        double pitch = entry.TryGetProperty("pitch", out JsonElement pitchEl)
            ? Math.Clamp(pitchEl.GetDouble(), PitchMin, PitchMax)
            : 0.0;

        return new WorldPose(point, yaw, pitch);
    }

    /// <summary>The middle of a cell, at the height of its floor.</summary>
    public WorldPoint CellPoint(Definition area, int cellX, int cellY)
    {
        double x = cellX + 0.5;
        double y = cellY + 0.5;
        double z = 0.0;
        if (Geometry?.FloorZ is double floor)
        {
            z = floor;
        }
        else if (area.Json.TryGetProperty("voxels", out _)
            && area.Json.TryGetProperty("map", out JsonElement mapEl)
            && mapEl.ValueKind == JsonValueKind.Array
            && AreaMap.Parse(mapEl.EnumerateArray().Select(r => r.GetString()!).ToList(), []) is AreaMap map)
        {
            z = AreaVoxels.Read(area, "", map.Width, map.Height).GroundAt((float)x, (float)y);
        }

        return new WorldPoint(area.QualifiedId, x, y, z);
    }

    /// <summary>Classifies the surface at a ground point (in Tales axes: X east, Y south, Z up) and/or collision part surface ID.</summary>
    public ContinuousSurfaceRule? ClassifySurface(
        double x,
        double y,
        double z,
        string? hitSurfaceId,
        Func<ContinuousSurfaceRule, bool>? matches = null)
    {
        for (int i = 0; i < Surfaces.Count; i++)
        {
            ContinuousSurfaceRule rule = Surfaces[i];
            if (matches is not null && !matches(rule))
            {
                continue;
            }

            if (rule.Min is SpatialVec3 min && rule.Max is SpatialVec3 max
                && x >= min.X && x <= max.X
                && y >= min.Y && y <= max.Y
                && z >= min.Z && z <= max.Z)
            {
                return rule;
            }
        }

        if (!string.IsNullOrEmpty(hitSurfaceId))
        {
            for (int i = 0; i < Surfaces.Count; i++)
            {
                ContinuousSurfaceRule rule = Surfaces[i];
                if (matches is not null && !matches(rule))
                {
                    continue;
                }

                if (string.Equals(rule.Id, hitSurfaceId, StringComparison.Ordinal))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    /// <summary>Above this terrain cell count, <see cref="BuildCollisionMesh"/> emits a local streaming patch centered on the party instead of meshing the entire continent.</summary>
    public const int MaxFullTerrainCollisionCells = 65_536;

    /// <summary>Default half-extent (in terrain cells) of a streamed local terrain collision patch (192x192 cells = ~73k triangles).</summary>
    public const int DefaultTerrainPatchHalfExtent = 96;

    /// <summary>Builds static 3D Engine-axis collision triangles (X east, Y up, Z south) for this continuous area.</summary>
    public SpatialCollisionMesh BuildCollisionMesh(
        Definition area,
        RuleSet rules,
        CampaignRunner? runner = null,
        (int X, int Y)? terrainPatchCenter = null,
        int terrainPatchHalfExtent = DefaultTerrainPatchHalfExtent)
    {
        List<SpatialVec3> vertices = [];
        List<SpatialTriangle> triangles = [];
        List<SpatialCollisionPart> parts = [];

        void AddPartWithId(string? surfaceId, ulong partId, Action<List<SpatialVec3>, List<SpatialTriangle>> emit)
        {
            uint vStart = (uint)vertices.Count;
            uint tStart = (uint)triangles.Count;
            emit(vertices, triangles);
            uint vCount = (uint)vertices.Count - vStart;
            uint tCount = (uint)triangles.Count - tStart;
            if (vCount > 0 && tCount > 0)
            {
                parts.Add(new SpatialCollisionPart(vStart, vCount, tStart, tCount, surfaceId, partId));
            }
        }

        void AddPart(string? surfaceId, Action<List<SpatialVec3>, List<SpatialTriangle>> emit) =>
            AddPartWithId(surfaceId, 0, emit);

        // 1. Optional Terrain heightfield ground mesh when paired with renderer: "terrain".
        AreaTerrain? terrain = null;
        if (runner is not null && area.Json.TryGetProperty("terrain", out _))
        {
            terrain = AreaTerrain.Of(rules, runner, area);
            AddPart("terrain", (verts, tris) => EmitTerrainGrid(verts, tris, terrain, terrainPatchCenter, terrainPatchHalfExtent));
        }

        // 2. Optional PlaceMesh multi-part geometry (static, doors, switches, placed buildings/bridges).
        bool hasPlaceMeshGeometry = false;
        if (CompiledPlaceMesh.HasPlaceMesh(area))
        {
            CompiledPlaceMesh placeMesh = runner is not null
                ? runner.Continuous.PlaceMeshOf(area)
                : CompiledPlaceMesh.Build(area, rules);
            PlaceMeshAreaState? areaState = runner is not null
                ? PlaceMeshDomain.Find(runner.State.Domains)?.FindArea(area.QualifiedId)
                : null;
            if (placeMesh.Parts.Count > 0)
            {
                hasPlaceMeshGeometry = true;
                placeMesh.AppendCollisionParts(areaState, vertices, triangles, parts);
            }
        }

        // 2a. Optional placed static / cutaway .cubeobject buildings and structures (exact greedy-meshed voxel collision).
        if (CubeObjectStructures.HasStructures(area))
        {
            CubeObjectStructures.AppendCollisionParts(area, rules, runner, terrain, terrainPatchCenter, terrainPatchHalfExtent, vertices, triangles, parts);
        }

        // 2b. Voxels and/or edge-wall map architecture collision (walls, floors, ceilings, slopes, diagonals, risers, and dynamic door blockers).
        bool hasMapOrVoxelGeometry = false;
        string? rendererKind = area.Json.TryGetProperty("renderer", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String
            ? rEl.GetString()
            : null;
        bool wantsMapOrVoxels = area.Json.TryGetProperty("voxels", out _)
            || rendererKind is "voxels" or "edge_walls"
            || (Geometry is null && !string.Equals(rendererKind, "continuous", StringComparison.Ordinal));
        if (!hasPlaceMeshGeometry
            && !area.Json.TryGetProperty("terrain", out _)
            && area.Json.TryGetProperty("map", out _)
            && wantsMapOrVoxels)
        {
            hasMapOrVoxelGeometry = EmitMapAndVoxelsCollision(area, rules, runner, AddPartWithId);
        }

        // 3. Inline geometry: flat floor plane, solid axis-aligned boxes, and sloped wedge ramps.
        ContinuousGeometry? geo = Geometry;
        bool hasFloor = geo?.FloorZ is not null
            || (geo is null && !area.Json.TryGetProperty("terrain", out _) && !hasPlaceMeshGeometry && !hasMapOrVoxelGeometry);
        if (hasFloor)
        {
            double fz = geo?.FloorZ ?? 0.0;
            AddPart(geo?.FloorSurfaceId, (verts, tris) =>
            {
                // Upward-facing quad at Engine Y = fz across Tales [BoundsMin.X..BoundsMax.X] x [BoundsMin.Y..BoundsMax.Y].
                EmitQuad(
                    verts, tris,
                    new SpatialVec3(BoundsMin.X, fz, BoundsMin.Y),
                    new SpatialVec3(BoundsMin.X, fz, BoundsMax.Y),
                    new SpatialVec3(BoundsMax.X, fz, BoundsMax.Y),
                    new SpatialVec3(BoundsMax.X, fz, BoundsMin.Y));
            });
        }

        if (geo is not null)
        {
            foreach (ContinuousBox box in geo.Boxes)
            {
                AddPart(box.SurfaceId, (verts, tris) => EmitBox(verts, tris, box));
            }

            foreach (ContinuousRamp ramp in geo.Ramps)
            {
                AddPart(ramp.SurfaceId, (verts, tris) => EmitRamp(verts, tris, ramp));
            }
        }

        return Joined(vertices, triangles, parts);
    }

    /// <summary>
    /// The same mesh with the parts nothing asks for by ID joined into one a surface. The Engine tries every part's
    /// bounds for each sight line and step, and searches a part's own triangles as a tree, so a few large parts are
    /// far cheaper to meet than one a cell.
    /// </summary>
    private static SpatialCollisionMesh Joined(List<SpatialVec3> vertices, List<SpatialTriangle> triangles, List<SpatialCollisionPart> parts)
    {
        List<SpatialVec3> joinedVertices = new(vertices.Count);
        List<SpatialTriangle> joinedTriangles = new(triangles.Count);
        List<SpatialCollisionPart> joined = [];
        foreach (IGrouping<(ulong PartId, string? SurfaceId), SpatialCollisionPart> group in parts.GroupBy(part => (part.PartId, part.SurfaceId)))
        {
            uint firstVertex = (uint)joinedVertices.Count;
            uint firstTriangle = (uint)joinedTriangles.Count;
            foreach (SpatialCollisionPart part in group)
            {
                uint moved = unchecked((uint)joinedVertices.Count - part.VertexStart);
                joinedVertices.AddRange(vertices.GetRange((int)part.VertexStart, (int)part.VertexCount));
                for (int i = 0; i < part.TriangleCount; i++)
                {
                    SpatialTriangle t = triangles[(int)part.TriangleStart + i];
                    joinedTriangles.Add(new SpatialTriangle(unchecked(t.A + moved), unchecked(t.B + moved), unchecked(t.C + moved)));
                }
            }

            joined.Add(new SpatialCollisionPart(
                firstVertex,
                (uint)joinedVertices.Count - firstVertex,
                firstTriangle,
                (uint)joinedTriangles.Count - firstTriangle,
                group.Key.SurfaceId,
                group.Key.PartId));
        }

        return new SpatialCollisionMesh(joinedVertices, joinedTriangles, joined);
    }

    public static double NormalizeYaw(double yaw)
    {
        double normalized = yaw % 360.0;
        return normalized < 0 ? normalized + 360.0 : normalized;
    }

    public static Facing NearestFacing(double yaw)
    {
        double normalized = NormalizeYaw(yaw);
        int sector = (int)Math.Floor((normalized + 45.0) / 90.0) % 4;
        return (Facing)sector;
    }

    private static void EmitTerrainGrid(
        List<SpatialVec3> verts,
        List<SpatialTriangle> tris,
        AreaTerrain terrain,
        (int X, int Y)? patchCenter,
        int patchHalfExtent)
    {
        int minX = 0;
        int minY = 0;
        int maxX = terrain.Width;
        int maxY = terrain.Height;
        if ((long)terrain.Width * terrain.Height > MaxFullTerrainCollisionCells && patchHalfExtent > 0)
        {
            (int cx, int cy) = patchCenter ?? (terrain.Width / 2, terrain.Height / 2);
            minX = Math.Clamp(cx - patchHalfExtent, 0, Math.Max(0, terrain.Width - 1));
            minY = Math.Clamp(cy - patchHalfExtent, 0, Math.Max(0, terrain.Height - 1));
            maxX = Math.Clamp(cx + patchHalfExtent, minX + 1, terrain.Width);
            maxY = Math.Clamp(cy + patchHalfExtent, minY + 1, terrain.Height);
        }

        int w = maxX - minX;
        int h = maxY - minY;
        uint baseIdx = (uint)verts.Count;
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                double height = terrain.GroundAt(x, y);
                verts.Add(new SpatialVec3(x, height, y));
            }
        }

        int stride = w + 1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                uint tl = baseIdx + (uint)((y * stride) + x);
                uint tr = tl + 1;
                uint bl = tl + (uint)stride;
                uint br = bl + 1;
                tris.Add(new SpatialTriangle(tl, bl, br));
                tris.Add(new SpatialTriangle(tl, br, tr));
            }
        }
    }

    private static void EmitBox(List<SpatialVec3> verts, List<SpatialTriangle> tris, ContinuousBox box)
    {
        // Tales (X, Y, Z) -> Engine (X, Y=Z, Z=Y)
        double x0 = box.Min.X, x1 = box.Max.X;
        double y0 = box.Min.Z, y1 = box.Max.Z; // Engine vertical height
        double z0 = box.Min.Y, z1 = box.Max.Y; // Engine depth (Tales south)

        // Top (+Y)
        EmitQuad(verts, tris, new(x0, y1, z0), new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0));
        // Bottom (-Y)
        EmitQuad(verts, tris, new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));
        // North (-Z)
        EmitQuad(verts, tris, new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0), new(x1, y0, z0));
        // South (+Z)
        EmitQuad(verts, tris, new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1), new(x0, y0, z1));
        // West (-X)
        EmitQuad(verts, tris, new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0), new(x0, y0, z0));
        // East (+X)
        EmitQuad(verts, tris, new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1));
    }

    private static void EmitRamp(List<SpatialVec3> verts, List<SpatialTriangle> tris, ContinuousRamp ramp)
    {
        double x0 = ramp.Min.X, x1 = ramp.Max.X;
        double y0 = ramp.Min.Z, y1 = ramp.Max.Z;
        double z0 = ramp.Min.Y, z1 = ramp.Max.Y;

        // Four ground corners + two elevated corners on the high side.
        SpatialVec3 nw0 = new(x0, y0, z0), ne0 = new(x1, y0, z0), sw0 = new(x0, y0, z1), se0 = new(x1, y0, z1);
        SpatialVec3 nw1 = new(x0, y1, z0), ne1 = new(x1, y1, z0), sw1 = new(x0, y1, z1), se1 = new(x1, y1, z1);

        // Bottom (-Y)
        EmitQuad(verts, tris, nw0, ne0, se0, sw0);

        switch (ramp.RiseToward)
        {
            case Facing.East:
                // Sloped top rising toward +X
                EmitQuad(verts, tris, nw0, sw0, se1, ne1);
                // High east back wall (+X)
                EmitQuad(verts, tris, ne0, ne1, se1, se0);
                // North side triangle (-Z)
                EmitTri(verts, tris, nw0, ne1, ne0);
                // South side triangle (+Z)
                EmitTri(verts, tris, se0, se1, sw0);
                break;
            case Facing.West:
                // Sloped top rising toward -X
                EmitQuad(verts, tris, nw1, sw1, se0, ne0);
                // High west back wall (-X)
                EmitQuad(verts, tris, sw0, sw1, nw1, nw0);
                // North side triangle (-Z)
                EmitTri(verts, tris, nw0, nw1, ne0);
                // South side triangle (+Z)
                EmitTri(verts, tris, se0, sw1, sw0);
                break;
            case Facing.South:
                // Sloped top rising toward +Z
                EmitQuad(verts, tris, nw0, sw1, se1, ne0);
                // High south back wall (+Z)
                EmitQuad(verts, tris, se0, se1, sw1, sw0);
                // West side triangle (-X)
                EmitTri(verts, tris, sw0, sw1, nw0);
                // East side triangle (+X)
                EmitTri(verts, tris, ne0, se1, se0);
                break;
            default: // Facing.North
                // Sloped top rising toward -Z
                EmitQuad(verts, tris, nw1, sw0, se0, ne1);
                // High north back wall (-Z)
                EmitQuad(verts, tris, nw0, nw1, ne1, ne0);
                // West side triangle (-X)
                EmitTri(verts, tris, sw0, nw1, nw0);
                // East side triangle (+X)
                EmitTri(verts, tris, ne0, ne1, se0);
                break;
        }
    }

    private static void EmitQuad(List<SpatialVec3> verts, List<SpatialTriangle> tris, SpatialVec3 a, SpatialVec3 b, SpatialVec3 c, SpatialVec3 d)
    {
        uint i = (uint)verts.Count;
        verts.Add(a);
        verts.Add(b);
        verts.Add(c);
        verts.Add(d);
        tris.Add(new SpatialTriangle(i, i + 1, i + 2));
        tris.Add(new SpatialTriangle(i, i + 2, i + 3));
    }

    private static void EmitTri(List<SpatialVec3> verts, List<SpatialTriangle> tris, SpatialVec3 a, SpatialVec3 b, SpatialVec3 c)
    {
        uint i = (uint)verts.Count;
        verts.Add(a);
        verts.Add(b);
        verts.Add(c);
        tris.Add(new SpatialTriangle(i, i + 1, i + 2));
    }

    /// <summary>Stable non-zero collision part ID for one canonical <c>area.map</c> door edge (used by incremental <see cref="ISpatialSession.ApplyCollisionResidency"/> updates, #11874).</summary>
    public static ulong MapDoorPartId(AreaEdge edge)
    {
        AreaEdge c = edge.Canonical;
        return 0x4000_0000UL
            | ((ulong)(uint)(c.Y & 0xFFFF) << 18)
            | ((ulong)(uint)(c.X & 0x3FFF) << 4)
            | (ulong)(uint)((int)c.Facing & 0xF);
    }

    /// <summary>
    /// Builds an incremental <see cref="SpatialCollisionResidency"/> toggling ONLY map doors whose
    /// opened state changed between <paramref name="previousOpened"/> and the runner's current <c>OpenedDoors</c>,
    /// avoiding a full-area <c>ReplaceCollision</c> rebuild hitch (#11874).
    /// </summary>
    public SpatialCollisionResidency? BuildMapDoorResidencyUpdate(
        Definition area,
        RuleSet rules,
        CampaignRunner runner,
        IReadOnlySet<string> previousOpened,
        out HashSet<string> currentOpened)
    {
        string prefix = $"{area.QualifiedId}|";
        HashSet<string> openedNow = runner.State.OpenedDoors
            .Where(k => k.Contains(prefix, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        currentOpened = openedNow;
        if (openedNow.SetEquals(previousOpened))
        {
            return null;
        }

        if (!area.Json.TryGetProperty("map", out JsonElement mapEl) || mapEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        AreaMap? map = runner.Grid.Map(area);
        if (map is null)
        {
            return null;
        }

        AreaVoxels? voxels = null;
        if (area.Json.TryGetProperty("voxels", out _)
            && VoxelAreaResolver.SurfaceSetOf(rules, area) is not null)
        {
            voxels = AreaVoxels.Read(rules, area, map.Width, map.Height);
        }

        double defaultCeil = voxels is not null ? 1.0 : 2.0;
        double halfWall = voxels is not null
            ? Math.Clamp(((double)voxels.WallThickness / voxels.Resolution) * 0.5, 0.03, 0.25)
            : 0.08;
        double minFloor = 0.0;
        double maxCeil = Math.Max(defaultCeil, BodyHeight + 1.0);
        if (voxels is not null)
        {
            for (int y = 0; y < map.Height; y++)
            {
                for (int x = 0; x < map.Width; x++)
                {
                    VoxelProfile p = voxels.At(x, y);
                    double fz = (double)p.Floor / voxels.Resolution;
                    double cz = (double)p.Ceiling / voxels.Resolution;
                    if (fz < minFloor) minFloor = fz;
                    if (cz > maxCeil) maxCeil = cz;
                }
            }
        }

        List<SpatialVec3> verts = [];
        List<SpatialTriangle> tris = [];
        List<SpatialCollisionPart> upserts = [];
        List<ulong> removes = [];

        void CheckDoorEdge(int cx, int cy, Facing dir, Edge edge)
        {
            AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
            string edgeKey = runner.State.EdgeKey(area, canonical);
            bool isDoor = edge == Edge.Door || (edge == Edge.Secret && runner.State.FoundSecrets.Contains(edgeKey));
            if (!isDoor)
            {
                return;
            }

            bool wasOpen = previousOpened.Contains(edgeKey);
            bool isOpen = openedNow.Contains(edgeKey) || runner.State.Features.BrokenDoors.Contains(edgeKey);
            if (wasOpen == isOpen)
            {
                return;
            }

            ulong partId = MapDoorPartId(canonical);
            if (isOpen)
            {
                removes.Add(partId);
            }
            else
            {
                double cellFloor = voxels is not null ? (double)voxels.At(cx, cy).Floor / voxels.Resolution : 0.0;
                double cellCeil = voxels is not null ? (double)voxels.At(cx, cy).Ceiling / voxels.Resolution : defaultCeil;
                double doorTop = voxels is not null
                    ? Math.Min(cellCeil, cellFloor + ((double)voxels.DoorHeight / voxels.Resolution))
                    : cellCeil;
                (double x0, double x1, double y0, double y1) = EdgeColliderBounds(cx, cy, dir, halfWall);
                uint vStart = (uint)verts.Count;
                uint tStart = (uint)tris.Count;
                string? surf = voxels?.DoorSurface;
                EmitBox(verts, tris, new ContinuousBox(
                    new SpatialVec3(x0, y0, minFloor - 0.5),
                    new SpatialVec3(x1, y1, doorTop),
                    surf, null));
                upserts.Add(new SpatialCollisionPart(vStart, (uint)verts.Count - vStart, tStart, (uint)tris.Count - tStart, surf, partId));
            }
        }

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                if (y == 0) CheckDoorEdge(x, y, Facing.North, map.EdgeOf(x, y, Facing.North));
                if (x == 0) CheckDoorEdge(x, y, Facing.West, map.EdgeOf(x, y, Facing.West));
                CheckDoorEdge(x, y, Facing.South, map.EdgeOf(x, y, Facing.South));
                CheckDoorEdge(x, y, Facing.East, map.EdgeOf(x, y, Facing.East));
            }
        }

        return upserts.Count > 0 || removes.Count > 0
            ? new SpatialCollisionResidency(verts, tris, upserts, removes)
            : null;
    }

    private static (double X0, double X1, double Y0, double Y1) EdgeColliderBounds(int cx, int cy, Facing dir, double halfWall) => dir switch
    {
        Facing.North => (cx, cx + 1, cy - halfWall, cy + halfWall),
        Facing.South => (cx, cx + 1, cy + 1 - halfWall, cy + 1 + halfWall),
        Facing.West => (cx - halfWall, cx + halfWall, cy, cy + 1),
        _ => (cx + 1 - halfWall, cx + 1 + halfWall, cy, cy + 1),
    };

    private bool EmitMapAndVoxelsCollision(
        Definition area,
        RuleSet rules,
        CampaignRunner? runner,
        Action<string?, ulong, Action<List<SpatialVec3>, List<SpatialTriangle>>> addPartWithId)
    {
        void addPart(string? surfaceId, Action<List<SpatialVec3>, List<SpatialTriangle>> emit) =>
            addPartWithId(surfaceId, 0, emit);
        if (!area.Json.TryGetProperty("map", out JsonElement mapEl) || mapEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        List<string> mapRows = mapEl.EnumerateArray().Select(r => r.GetString()!).ToList();
        AreaMap? map = AreaMap.Parse(mapRows, []);
        if (map is null)
        {
            return false;
        }

        AreaVoxels? voxels = null;
        if (area.Json.TryGetProperty("voxels", out _)
            && VoxelAreaResolver.SurfaceSetOf(rules, area) is not null)
        {
            voxels = AreaVoxels.Read(rules, area, map.Width, map.Height);
        }

        bool sky = area.Json.TryGetProperty("sky", out _)
            || (area.Json.TryGetProperty("lighting", out JsonElement lightEl)
                && lightEl.ValueKind == JsonValueKind.String
                && string.Equals(lightEl.GetString(), "sky", StringComparison.OrdinalIgnoreCase));

        double defaultCeil = voxels is not null ? 1.0 : 2.0;
        double halfWall = voxels is not null
            ? Math.Clamp(((double)voxels.WallThickness / voxels.Resolution) * 0.5, 0.03, 0.25)
            : 0.08;
        double minFloor = 0.0;
        double maxCeil = Math.Max(defaultCeil, BodyHeight + 1.0);
        if (voxels is not null)
        {
            for (int y = 0; y < map.Height; y++)
            {
                for (int x = 0; x < map.Width; x++)
                {
                    VoxelProfile p = voxels.At(x, y);
                    double fz = (double)p.Floor / voxels.Resolution;
                    double cz = (double)p.Ceiling / voxels.Resolution;
                    if (fz < minFloor) minFloor = fz;
                    if (cz > maxCeil) maxCeil = cz;
                }
            }
        }

        // Per-cell floor, ceiling, solid, slope, diagonal, and step risers.
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                VoxelProfile? p = voxels?.At(x, y);
                double fz = p is not null ? (double)p.Floor / voxels!.Resolution : 0.0;
                double cz = p is not null ? (double)p.Ceiling / voxels!.Resolution : defaultCeil;
                string? floorSurface = p?.FloorSurface;
                string? wallSurface = p?.WallSurface;

                if (p is { Shape: VoxelShape.Solid } && VoxelWalls > 0)
                {
                    continue;
                }

                if (p is { Shape: VoxelShape.Solid })
                {
                    addPart(wallSurface, (v, t) => EmitBox(v, t, new ContinuousBox(
                        new SpatialVec3(x, y, minFloor - 0.5),
                        new SpatialVec3(x + 1, y + 1, Math.Max(cz, maxCeil)),
                        wallSurface, null)));
                    continue;
                }

                if (p is { Shape: VoxelShape.Slope } && p.Rise > 0)
                {
                    double riseZ = (double)p.Rise / voxels!.Resolution;
                    addPart(floorSurface, (v, t) => EmitRamp(v, t, new ContinuousRamp(
                        new SpatialVec3(x, y, fz),
                        new SpatialVec3(x + 1, y + 1, fz + riseZ),
                        p.Rises,
                        floorSurface, null)));
                    if (fz > minFloor - 0.01)
                    {
                        addPart(wallSurface, (v, t) => EmitBox(v, t, new ContinuousBox(
                            new SpatialVec3(x, y, minFloor - 0.5),
                            new SpatialVec3(x + 1, y + 1, fz),
                            wallSurface, null)));
                    }
                }
                else
                {
                    // Flat floor quad (upward normal +Y in Engine axes).
                    addPart(floorSurface, (v, t) => EmitQuad(v, t,
                        new SpatialVec3(x, fz, y),
                        new SpatialVec3(x, fz, y + 1),
                        new SpatialVec3(x + 1, fz, y + 1),
                        new SpatialVec3(x + 1, fz, y)));
                }

                // Ceiling quad (downward normal -Y in Engine axes) when indoors with headroom for the continuous capsule.
                bool cellSky = voxels is not null ? voxels.IsSkyAt(x, y, sky) : sky;
                if (!cellSky && cz >= fz + BodyHeight + 0.05)
                {
                    addPart(p?.CeilingSurface, (v, t) => EmitQuad(v, t,
                        new SpatialVec3(x, cz, y),
                        new SpatialVec3(x + 1, cz, y),
                        new SpatialVec3(x + 1, cz, y + 1),
                        new SpatialVec3(x, cz, y + 1)));
                }

                // Diagonal solid half-cell prism.
                if (p is { Shape: VoxelShape.Diagonal } && VoxelWalls == 0)
                {
                    EmitDiagonalSolid(x, y, fz, cz, p.Open, wallSurface, addPart);
                }

                // Step risers between this cell and lower neighboring cells across non-wall edges.
                if (voxels is not null && p is not null && p.Shape != VoxelShape.Slope)
                {
                    (Facing Dir, int Dx, int Dy)[] dirs =
                    [
                        (Facing.North, 0, -1),
                        (Facing.East, 1, 0),
                        (Facing.South, 0, 1),
                        (Facing.West, -1, 0),
                    ];
                    foreach ((Facing dir, int dx, int dy) in dirs)
                    {
                        int nx = x + dx;
                        int ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= map.Width || ny >= map.Height) continue;
                        VoxelProfile nb = voxels.At(nx, ny);
                        if (nb.Shape == VoxelShape.Solid) continue;
                        double nfz = (double)nb.Floor / voxels.Resolution;
                        if (fz > nfz + 1e-4)
                        {
                            double top = fz;
                            double bot = nfz;
                            addPart(wallSurface, (v, t) =>
                            {
                                switch (dir)
                                {
                                    case Facing.North:
                                        EmitQuad(v, t, new SpatialVec3(x, bot, y), new SpatialVec3(x, top, y), new SpatialVec3(x + 1, top, y), new SpatialVec3(x + 1, bot, y));
                                        break;
                                    case Facing.South:
                                        EmitQuad(v, t, new SpatialVec3(x + 1, bot, y + 1), new SpatialVec3(x + 1, top, y + 1), new SpatialVec3(x, top, y + 1), new SpatialVec3(x, bot, y + 1));
                                        break;
                                    case Facing.West:
                                        EmitQuad(v, t, new SpatialVec3(x, bot, y + 1), new SpatialVec3(x, top, y + 1), new SpatialVec3(x, top, y), new SpatialVec3(x, bot, y));
                                        break;
                                    default:
                                        EmitQuad(v, t, new SpatialVec3(x + 1, bot, y), new SpatialVec3(x + 1, top, y), new SpatialVec3(x + 1, top, y + 1), new SpatialVec3(x + 1, bot, y + 1));
                                        break;
                                }
                            });
                        }
                    }
                }
            }
        }

        // Edge walls and dynamic door blockers (emitted once per unique grid edge).
        bool IsDoorOpen(int cx, int cy, Facing dir)
        {
            if (runner is null)
            {
                return false;
            }

            string key = runner.State.EdgeKey(area, new AreaEdge(cx, cy, dir));
            return runner.State.OpenedDoors.Contains(key);
        }

        bool IsSecretFound(int cx, int cy, Facing dir)
        {
            if (runner is null)
            {
                return false;
            }

            string key = runner.State.EdgeKey(area, new AreaEdge(cx, cy, dir));
            return runner.State.FoundSecrets.Contains(key);
        }

        bool IsIllusionFound(int cx, int cy, Facing dir)
        {
            if (runner is null)
            {
                return false;
            }

            string key = runner.State.EdgeKey(area, new AreaEdge(cx, cy, dir));
            return runner.State.FoundIllusions.Contains(key);
        }

        void EmitEdge(int cx, int cy, Facing dir, Edge edge)
        {
            if (edge is Edge.Open or Edge.OneWayNorth or Edge.OneWaySouth or Edge.OneWayEast or Edge.OneWayWest)
            {
                return;
            }

            if (edge == Edge.Illusory && IsIllusionFound(cx, cy, dir))
            {
                return;
            }

            bool isDoor = edge == Edge.Door || (edge == Edge.Secret && IsSecretFound(cx, cy, dir));
            bool openDoor = isDoor && IsDoorOpen(cx, cy, dir);

            double cellFloor = voxels is not null ? (double)voxels.At(cx, cy).Floor / voxels.Resolution : 0.0;
            double cellCeil = voxels is not null ? (double)voxels.At(cx, cy).Ceiling / voxels.Resolution : defaultCeil;
            double doorTop = voxels is not null
                ? Math.Min(cellCeil, cellFloor + ((double)voxels.DoorHeight / voxels.Resolution))
                : cellCeil;

            (double x0, double x1, double y0, double y1) = EdgeColliderBounds(cx, cy, dir, halfWall);
            string? surf = isDoor ? voxels?.DoorSurface : voxels?.At(cx, cy).WallSurface;
            if (isDoor)
            {
                // Always keep doorway lintel as a static part so toggling the door slab never rebuilds static walls (#11874).
                if (VoxelWalls == 0 && doorTop < cellCeil - 0.05 && doorTop >= cellFloor + BodyHeight + 0.05)
                {
                    addPart(voxels?.At(cx, cy).WallSurface, (v, t) => EmitBox(v, t, new ContinuousBox(
                        new SpatialVec3(x0, y0, doorTop),
                        new SpatialVec3(x1, y1, maxCeil),
                        voxels?.At(cx, cy).WallSurface, null)));
                }

                if (!openDoor)
                {
                    ulong doorPartId = MapDoorPartId(new AreaEdge(cx, cy, dir));
                    addPartWithId(surf, doorPartId, (v, t) => EmitBox(v, t, new ContinuousBox(
                        new SpatialVec3(x0, y0, minFloor - 0.5),
                        new SpatialVec3(x1, y1, doorTop),
                        surf, null)));
                }
            }
            else if (VoxelWalls == 0)
            {
                addPart(surf, (v, t) => EmitBox(v, t, new ContinuousBox(
                    new SpatialVec3(x0, y0, minFloor - 0.5),
                    new SpatialVec3(x1, y1, maxCeil),
                    surf, null)));
            }
        }

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                if (y == 0) EmitEdge(x, y, Facing.North, map.EdgeOf(x, y, Facing.North));
                if (x == 0) EmitEdge(x, y, Facing.West, map.EdgeOf(x, y, Facing.West));
                EmitEdge(x, y, Facing.South, map.EdgeOf(x, y, Facing.South));
                EmitEdge(x, y, Facing.East, map.EdgeOf(x, y, Facing.East));
            }
        }

        // Solid static .glb mesh props from voxels.meshes / voxels.props (blocks movement, shots, and sight; distinct from pickups).
        if (voxels is not null && voxels.Meshes.Count > 0)
        {
            foreach (VoxelPlacedMesh mesh in voxels.Meshes)
            {
                if (!mesh.Solid)
                {
                    continue;
                }

                double cx;
                double cy;
                double baseZ;
                if (mesh.Pos is { } p)
                {
                    cx = p.X + mesh.Offset.X;
                    cy = p.Y + mesh.Offset.Y;
                    baseZ = p.Z + mesh.Offset.Z;
                }
                else
                {
                    int cellX = mesh.CellX!.Value;
                    int cellY = mesh.CellY!.Value;
                    cx = cellX + 0.5 + mesh.Offset.X;
                    cy = cellY + 0.5 + mesh.Offset.Y;
                    double anchorZ = mesh.Hangs
                        ? (double)voxels.At(cellX, cellY).Ceiling / Math.Max(1, voxels.Resolution)
                        : voxels.GroundAt((float)cx, (float)cy);
                    baseZ = anchorZ + mesh.Offset.Z;
                }

                double scale = Math.Max(0.01, mesh.Scale);
                (double rawW, double rawD, double rawH) = mesh.Collider is { W: > 0, D: > 0, H: > 0 }
                    ? mesh.Collider
                    : PropSet.DefaultMeshCollider;
                double hx = rawW * scale * 0.5;
                double hy = rawD * scale * 0.5;
                double h = rawH * scale;
                double y0 = mesh.Hangs ? baseZ - h : baseZ;
                double y1 = mesh.Hangs ? baseZ : baseZ + h;
                double yawRad = mesh.YawDegrees * Math.PI / 180.0;
                double cos = Math.Cos(yawRad);
                double sin = Math.Sin(yawRad);

                // Clockwise yaw in Tales XZ plane (X east, Z south): (lx, lz) -> (lx*cos - lz*sin, lx*sin + lz*cos).
                SpatialVec3 Corner(double lx, double lz, double ey) => new(
                    cx + (lx * cos) - (lz * sin),
                    ey,
                    cy + (lx * sin) + (lz * cos));

                addPart(null, (v, t) =>
                {
                    SpatialVec3 b0 = Corner(-hx, -hy, y0);
                    SpatialVec3 b1 = Corner(hx, -hy, y0);
                    SpatialVec3 b2 = Corner(hx, hy, y0);
                    SpatialVec3 b3 = Corner(-hx, hy, y0);
                    SpatialVec3 t0 = Corner(-hx, -hy, y1);
                    SpatialVec3 t1 = Corner(hx, -hy, y1);
                    SpatialVec3 t2 = Corner(hx, hy, y1);
                    SpatialVec3 t3 = Corner(-hx, hy, y1);
                    // Top (+Y), Bottom (-Y), and 4 side faces.
                    EmitQuad(v, t, t0, t3, t2, t1);
                    EmitQuad(v, t, b0, b1, b2, b3);
                    EmitQuad(v, t, b0, t0, t1, b1);
                    EmitQuad(v, t, b1, t1, t2, b2);
                    EmitQuad(v, t, b2, t2, t3, b3);
                    EmitQuad(v, t, b3, t3, t0, b0);
                });
            }
        }

        return true;
    }

    private static void EmitDiagonalSolid(
        int x,
        int y,
        double fz,
        double cz,
        VoxelCorner openCorner,
        string? surfaceId,
        Action<string?, Action<List<SpatialVec3>, List<SpatialTriangle>>> addPart)
    {
        // Cell corners in Engine XZ (X east, Z south):
        // NW = (x, y), NE = (x+1, y), SE = (x+1, y+1), SW = (x, y+1).
        (double ax, double az, double bx, double bz, double cx, double cz2) = openCorner switch
        {
            VoxelCorner.NorthEast => (x, y, x, y + 1, x + 1, y + 1),       // SW half solid
            VoxelCorner.SouthWest => (x, y, x + 1, y, x + 1, y + 1),       // NE half solid
            VoxelCorner.NorthWest => (x + 1, y, x + 1, y + 1, x, y + 1),   // SE half solid
            _ => (x, y, x + 1, y, x, y + 1),                               // NW half solid
        };
        addPart(surfaceId, (v, t) =>
        {
            SpatialVec3 a0 = new(ax, fz, az), b0 = new(bx, fz, bz), c0 = new(cx, fz, cz2);
            SpatialVec3 a1 = new(ax, cz, az), b1 = new(bx, cz, bz), c1 = new(cx, cz, cz2);
            // Emit double-sided vertical prism walls so collision blocks from any approach angle.
            EmitQuad(v, t, a0, a1, b1, b0);
            EmitQuad(v, t, b0, b1, a1, a0);
            EmitQuad(v, t, b0, b1, c1, c0);
            EmitQuad(v, t, c0, c1, b1, b0);
            EmitQuad(v, t, c0, c1, a1, a0);
            EmitQuad(v, t, a0, a1, c1, c0);
        });
    }

    private static (SpatialVec3 Min, SpatialVec3 Max) ReadBounds(Definition area, JsonElement cont)
    {
        if (cont.TryGetProperty("bounds", out JsonElement bounds))
        {
            return (ReadVec3(bounds.GetProperty("min")), ReadVec3(bounds.GetProperty("max")));
        }

        if (area.Json.TryGetProperty("terrain", out JsonElement terrain) && terrain.TryGetProperty("size", out JsonElement tSize))
        {
            return (new SpatialVec3(0, 0, -16), new SpatialVec3(tSize[0].GetDouble(), tSize[1].GetDouble(), 64));
        }

        if (area.Json.TryGetProperty("map", out JsonElement mapEl) && mapEl.ValueKind == JsonValueKind.Array)
        {
            List<string> rows = mapEl.EnumerateArray().Select(r => r.GetString()!).ToList();
            if (AreaMap.Parse(rows, []) is AreaMap parsedMap)
            {
                return (new SpatialVec3(0, 0, -10), new SpatialVec3(parsedMap.Width, parsedMap.Height, 32));
            }
        }

        return (new SpatialVec3(0, 0, -10), new SpatialVec3(32, 32, 32));
    }

    private static SpatialVec3 ReadVec3(JsonElement arr) =>
        new(arr[0].GetDouble(), arr[1].GetDouble(), arr[2].GetDouble());

    private static double DoubleOr(JsonElement obj, string name, double fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? el.GetDouble() : fallback;
}
