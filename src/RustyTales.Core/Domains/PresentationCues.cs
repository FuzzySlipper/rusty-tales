using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The named presentation cues a script asks for, on top of <c>play_sound</c>, <c>spawn_fx</c>,
/// <c>set_light</c> and <c>tween_object</c>: an area's atmosphere and sky (<c>set_atmosphere</c>),
/// saved decal stamps (<c>set_decal</c>), a camera cue (<c>camera_cue</c>) and map cell changes
/// (<c>change_cells</c>). Each is checked against what's loaded when it applies; what it changes is
/// saved game state or a fact, so headless <c>tales play</c> records it and the Game draws it.
/// Registered by <see cref="RpgScriptsDomain"/>.
/// </summary>
public static class PresentationCues
{
    private static readonly ObjectKind Atmosphere = DefinitionTypes.AreaAtmosphereFieldKind;

    private static FieldKind AtmosphereField(string name) => Atmosphere.Fields.Single(field => field.Name == name).Kind;

    public static DefinitionType SetAtmosphereOp { get; } = new(
        "set_atmosphere",
        "Overrides an area's atmosphere at runtime: each of fog, bloom, wind and precipitation given replaces the authored block (same fields as area.atmosphere), sky replaces area.sky's colours, and tint/ambient apply per-area atmospheric lighting (separate from spell set_lighting overrides). Saved with the game; presentation eases into it over transition seconds.",
        [
            new("fog", AtmosphereField("fog"), false, "Replacement distance fog (as area.atmosphere.fog)."),
            new("bloom", AtmosphereField("bloom"), false, "Replacement bloom (as area.atmosphere.bloom)."),
            new("wind", AtmosphereField("wind"), false, "Replacement wind (as area.atmosphere.wind)."),
            new("precipitation", AtmosphereField("precipitation"), false, "Replacement weather particles (as area.atmosphere.precipitation); drops 0 stops them."),
            new("sky", new ObjectKind(
            [
                new("color", new TextKind(), false, "Zenith colour (#rgb or #rrggbb)."),
                new("horizon", new TextKind(), false, "Horizon colour (#rgb or #rrggbb)."),
            ]), false, "Replacement sky colours, for an area that declares sky."),
            new("tint", new TextKind(), false, "Per-area atmospheric lighting tint (#rgb or #rrggbb), kept separate from spell set_lighting overrides."),
            new("ambient", new NumberKind(), false, "Per-area atmospheric ambient light level (0..1), kept separate from spell set_lighting overrides."),
            new("transition", new NumberKind(), false, "Seconds presentation takes to ease fog, bloom and sky colours into the new values (>= 0; default 0, at once)."),
            new("clear", new ListKind(new EnumKind(["fog", "bloom", "wind", "precipitation", "sky", "tint", "ambient"])), false, "Sub-blocks to drop from the override, going back to the authored ones."),
            new("reset", new BooleanKind(), false, "If true, removes the whole override: the area's authored atmosphere and sky apply again, at once."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "set_atmosphere", "fog": { "mode": "exponential", "color": "#3a2a40", "density": 0.3 }, "precipitation": { "drops": 600, "shape": "streak" }, "sky": { "color": "#1a1024", "horizon": "#5a3050" }, "tint": "#2a2040", "ambient": 0.45, "transition": 4 }""");

    public static DefinitionType SetDecalOp { get; } = new(
        "set_decal",
        "Places, moves or removes a saved stamp of an fx definition's decals (only its decals: not its particles, sprites or lights) on a cell of an area. Saved with the game. Multiple distinct decal images can coexist in the same area.",
        [
            new("id", new TextKind(), true, "Decal ID, unique within the area; setting it again moves or replaces the stamp."),
            new("fx", new ReferenceKind("fx"), false, "The fx definition (module:id) whose decals to stamp; it must declare decals. Required unless remove is true."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Cell [x, y] (defaults to the party's cell)."),
            new("rotation", new NumberKind(), false, "Extra yaw in degrees added to each decal's own rotation (default 0)."),
            new("remove", new BooleanKind(), false, "If true, removes the stamp."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "set_decal", "id": "scorch_1", "fx": "art:fx_scorch", "at": [4, 6], "rotation": 30 }""");

    public static DefinitionType CameraCueOp { get; } = new(
        "camera_cue",
        "Plays a one-shot camera cue in the current view: \"shake\" jolts the camera and settles over duration seconds. Presentation only; recorded as a camera_cue fact.",
        [
            new("cue", new EnumKind(["shake"]), true, "The cue to play."),
            new("strength", new NumberKind(), false, "Peak strength in world units (> 0, at most 1; default 0.15)."),
            new("duration", new NumberKind(), false, "Seconds it lasts (> 0, at most 5; default 0.4)."),
        ],
        """{ "op": "camera_cue", "cue": "shake", "strength": 0.2, "duration": 0.5 }""");

    public static DefinitionType ChangeCellsOp { get; } = new(
        "change_cells",
        "Changes an area's map the way an area trigger does, from a script: rewrite edges (set_walls), tilemap cells (set_tiles), or open, close or toggle cells. Works where the area's map supports it (edge-wall, voxel and tilemap areas); saved with the game.",
        [
            new("set_walls", new ListKind(FeaturesDomain.EdgeRewriteFieldKind), false, "Map edges to rewrite (by named edge/door ID or [x, y] + facing)."),
            new("set_tiles", new ListKind(FeaturesDomain.TileRewriteFieldKind), false, "Tilemap cells to change or restore (in this op's area: an entry's own area field isn't taken here)."),
            new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Cells [x, y] to open."),
            new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Cells [x, y] to close."),
            new("toggle_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Cells [x, y] to toggle."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "change_cells", "set_walls": [{ "at": [3, 4], "facing": "east", "edge": "open" }], "open_cells": [[5, 5]] }""");

    public static DefinitionType SetFigurePartsOp { get; } = new(
        "set_figure_parts",
        "Hides or restores named parts or skeleton joints on a rigged_glb or parahuman figure at runtime (for example modular robot damage, dismemberment, or stealth/visor swaps). Saved with the game.",
        [
            new("target", new TextKind(), false, "Target figure: \"leader\" / \"party\" (active leader, default), \"character:<character id>\", or \"body:<id>\" / tactical body ID."),
            new("hide", new ListKind(new TextKind()), false, "Part, slot, or joint names to collapse/hide (for example [\"right_arm\", \"head\"])."),
            new("show", new ListKind(new TextKind()), false, "Part, slot, or joint names to restore/unhide."),
            new("reset", new BooleanKind(), false, "If true, clears every runtime hidden part override on the target first."),
            new("area", new ReferenceKind("area"), false, "Optional area for tactical body targets (defaults to the current area)."),
        ],
        """{ "op": "set_figure_parts", "target": "body:bot_1", "hide": ["right_arm"] }""");

    public static DefinitionType SetFigureClipsOp { get; } = new(
        "set_figure_clips",
        "Overrides animation clip names played by a rigged_glb or parahuman figure at runtime (for example substituting \"walk\" -> \"limp\" or \"crawl\", or stance-specific idle/attack clips). Saved with the game.",
        [
            new("target", new TextKind(), false, "Target figure: \"leader\" / \"party\" (active leader, default), \"character:<character id>\", or \"body:<id>\" / tactical body ID."),
            new("clips", new MapKind(new TextKind(), new TextKind()), false, "Map of logical animation names to replacement clip names (for example { \"walk\": \"limp\" })."),
            new("clear", new ListKind(new TextKind()), false, "Logical animation names whose runtime override should be removed."),
            new("reset", new BooleanKind(), false, "If true, clears all runtime clip overrides on the target first."),
            new("area", new ReferenceKind("area"), false, "Optional area for tactical body targets (defaults to the current area)."),
        ],
        """{ "op": "set_figure_clips", "target": "leader", "clips": { "walk": "limp" } }""");

    public static DefinitionType RagdollFigureOp { get; } = new(
        "ragdoll_figure",
        "Transitions a rigged_glb or parahuman figure into a physics ragdoll (\"limp\" for death/knockout or \"active\" for motorized hit reactions/stumbles), updates blend/drive/wind, delivers a world-space hit impulse, or disables it (\"off\"). Saved with the game.",
        [
            new("target", new TextKind(), false, "Target figure: \"leader\" / \"party\" (active leader, default), \"character:<character id>\", or \"body:<id>\" / tactical body ID."),
            new("mode", new EnumKind(["limp", "active", "off"]), false, "Ragdoll mode: \"limp\" (default: full physics collapse), \"active\" (motor-driven toward animation clips/IK), or \"off\" (ends ragdoll and returns to normal animation)."),
            new("blend", new NumberKind(), false, "Ragdoll blend weight over animated clips (0..1; default 1)."),
            new("stiffness", new NumberKind(), false, "In \"active\" mode: spring motor stiffness in N*m/rad (>= 0; default 120)."),
            new("damping", new NumberKind(), false, "In \"active\" mode: spring motor damping in N*m*s/rad (>= 0; default 18)."),
            new("max_torque", new NumberKind(), false, "In \"active\" mode: per-axis torque limit in N*m (>= 0; default 45)."),
            new("root", new EnumKind(["simulated", "kinematic"]), false, "In \"active\" mode: whether root bones simulate freely (\"simulated\", default) or follow the animated pose kinematically (\"kinematic\")."),
            new("preset", new EnumKind(["humanoid", "auto"]), false, "Optional automatic ragdoll preset override (\"humanoid\" or \"auto\")."),
            new("impulse", new ObjectKind(
            [
                new("bone", new TextKind(), false, "Optional bone/joint name to strike (defaults to root/chest bone)."),
                new("pos", new ListKind(new NumberKind(), 3), false, "Optional world impact point [x, y, z] in Tales coordinates (east, south, up)."),
                new("vector", new ListKind(new NumberKind(), 3), true, "Impulse vector [vx, vy, vz] in N*s (Tales coordinates: east, south, up)."),
            ]), false, "Optional one-shot world-space impulse applied to the ragdoll."),
            new("wind", new ObjectKind(
            [
                new("vector", new ListKind(new NumberKind(), 3), true, "Air velocity [wx, wy, wz] in m/s (Tales coordinates: east, south, up)."),
                new("drag", new NumberKind(), false, "Aerodynamic drag coefficient (>= 0; default 0.5)."),
            ]), false, "Optional persistent wind acting on the ragdoll's simulated bones."),
            new("area", new ReferenceKind("area"), false, "Optional area for tactical body targets (defaults to the current area)."),
        ],
        """{ "op": "ragdoll_figure", "target": "body:raider_1", "mode": "limp", "impulse": { "bone": "chest", "vector": [0, -18, 6] } }""");

    public static DefinitionType SeverFigurePartOp { get; } = new(
        "sever_figure_part",
        "Cuts a bone and its descendants off a rigged_glb or parahuman figure and spawns them into the physics world as a tumbling severed piece (for dismemberment, robot limb detachment, or shattered armor). Saved with the game.",
        [
            new("target", new TextKind(), false, "Target figure: \"leader\" / \"party\" (active leader, default), \"character:<character id>\", or \"body:<id>\" / tactical body ID."),
            new("bone", new TextKind(), true, "Skeleton joint or logical part name to sever (for example \"head\", \"right_arm\", \"mixamorig:RightForeArm\")."),
            new("velocity", new ListKind(new NumberKind(), 3), false, "Added initial linear velocity [vx, vy, vz] in m/s (Tales coordinates: east, south, up; default [0, 0, 2.5])."),
            new("angular_velocity", new ListKind(new NumberKind(), 3), false, "Added initial angular velocity [wx, wy, wz] in rad/s (default [2, 4, 1])."),
            new("length", new NumberKind(), false, "Collider capsule length in metres (> 0; default 0.35)."),
            new("radius", new NumberKind(), false, "Collider capsule radius in metres (> 0; default 0.09)."),
            new("mass", new NumberKind(), false, "Severed part mass in kg (> 0; default 3.5)."),
            new("area", new ReferenceKind("area"), false, "Optional area for tactical body targets (defaults to the current area)."),
        ],
        """{ "op": "sever_figure_part", "target": "body:bot_1", "bone": "right_arm", "velocity": [3, -2, 3.5] }""");

    public static DefinitionType CarveVoxelsOp { get; } = new(
        "carve_voxels",
        "Carves a spherical sub-voxel crater out of walls/pillars in a voxels area (protecting floor and outer map perimeter voxels by default) and optionally paints a scorch surface rim. Persisted in saves and applied incrementally to VoxelAreaRenderer without a full-area rebuild.",
        [
            new("pos", new ObjectKind(
            [
                new("x", new NumberKind(), true, "World X coordinate (east, in cells)."),
                new("y", new NumberKind(), true, "World Y coordinate (south, in cells)."),
                new("z", new NumberKind(), false, "World Z coordinate (up, in cells; defaults to 0.6)."),
            ]), true, "3D impact center { x, y, z } in world cell coordinates."),
            new("radius_voxels", new NumberKind(), true, "Carving sphere radius in sub-voxels (> 0, at most 16)."),
            new("min_z_voxel", new IntegerKind(), false, "Optional minimum vertical voxel Y coordinate to carve (voxels below are preserved)."),
            new("preserve_floor", new BooleanKind(), false, "When true (default), floor voxels at or below each cell's floor height are never carved."),
            new("preserve_perimeter", new BooleanKind(), false, "When true (default), outer map perimeter wall voxels are never carved so the area stays watertight."),
            new("scorch_surface", new TextKind(), false, "Optional surface ID from the area's voxels.surfaces set painted onto surviving rim voxels bordering the crater."),
            new("scorch_share", new NumberKind(), false, "How much of the rim is scorched, above 0 up to 1: in ragged patches, between which what the walls are made of shows. Defaults to 1. Not with \"smooth\"."),
            new("smooth", new BooleanKind(), false, "When true, applies a smooth signed-density sphere brush (for dual_contouring / marching_cubes surfaces) instead of clearing discrete cubes, and applies scorch_surface as a density paint brush."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "carve_voxels", "pos": { "x": 3.5, "y": 2.1, "z": 1.0 }, "radius_voxels": 2.5, "preserve_floor": true, "preserve_perimeter": true }""");

    public static DefinitionType SculptVoxelsOp { get; } = new(
        "sculpt_voxels",
        "Applies a signed-density sculpting brush (sphere or box: add, subtract, smooth, or paint) to a voxels area — ideal for dual_contouring and marching_cubes surfaces — or resets saved runtime density brushes. Coordinates are in Tales world cells (x east, y south, z up). Persisted in saves and applied incrementally.",
        [
            new("shape", new EnumKind(AreaVoxels.DensityBrushShapes), false, "Brush shape: \"sphere\" (default when pos is given) or \"box\" (default when min/max are given)."),
            new("operation", new EnumKind(AreaVoxels.DensityBrushOperations), false, "Signed-density operation: \"add\" (union), \"subtract\" (carve), \"smooth\" (blend densities toward neighbours), or \"paint\" (re-surface existing solid voxels). Required unless only resetting."),
            new("pos", new ObjectKind(
            [
                new("x", new NumberKind(), true, "World X coordinate (east, in cells)."),
                new("y", new NumberKind(), true, "World Y coordinate (south, in cells)."),
                new("z", new NumberKind(), false, "World Z coordinate (up, in cells; defaults to 0.6)."),
            ]), false, "For sphere: center { x, y, z } in Tales world cells."),
            new("radius", new NumberKind(), false, "For sphere: radius in world cells (> 0, at most 8)."),
            new("min", new ListKind(new NumberKind(), 3), false, "For box: minimum corner [x, y, z] in Tales world cells (east, south, up)."),
            new("max", new ListKind(new NumberKind(), 3), false, "For box: maximum corner [x, y, z] in Tales world cells (east, south, up)."),
            new("surface", new TextKind(), false, "Surface ID from the area's voxels.surfaces set (required for \"add\" and \"paint\")."),
            new("strength", new NumberKind(), false, "Brush strength (> 0 and <= 1; defaults to 1)."),
            new("preserve_floor", new BooleanKind(), false, "When true on a \"subtract\" brush, keeps the carved volume above the floor at the brush's footprint."),
            new("reset", new BooleanKind(), false, "If true, clears all saved runtime density brushes in the area first."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "sculpt_voxels", "shape": "sphere", "operation": "subtract", "pos": { "x": 3.5, "y": 2.1, "z": 0.9 }, "radius": 0.45, "preserve_floor": true }""");

    public static DefinitionType SetVoxelsOp { get; } = new(
        "set_voxels",
        "Directly clears, places, or repaints individual sub-voxel coordinates [vx, vy, vz] (east, up, south) in a voxels area, or resets all runtime sub-voxel edits. Saved with the game and applied incrementally.",
        [
            new("edits", new ListKind(new ObjectKind(
            [
                new("at", new ListKind(new IntegerKind(), 3), true, "Sub-voxel coordinate [vx, vy, vz] (east, up, south)."),
                new("surface", new TextKind(), false, "Surface ID from the area's voxels.surfaces set to paint/place (ignored when clear is true)."),
                new("clear", new BooleanKind(), false, "If true, clears/carves the voxel at this coordinate."),
            ])), false, "List of sub-voxel edits to apply."),
            new("reset", new BooleanKind(), false, "If true, clears all saved sub-voxel overrides in the area first."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "set_voxels", "edits": [{ "at": [12, 6, 8], "clear": true }] }""");

    public static DefinitionType PushVoxelsOp { get; } = new(
        "push_voxels",
        "Wakes and applies a directional world-space impulse to overlapping .cubeobject furniture bodies and voxel rubble within radius of pos (for kicking chairs/crates out of doorways or high-pressure hose jets). Coordinates and impulse are in Tales world space [east, south, up].",
        [
            new("pos", new ListKind(new NumberKind(), 3), true, "Impulse center [x, y, z] in Tales world units (east, south, up)."),
            new("radius", new NumberKind(), false, "Effect radius in world units (> 0; defaults to 1.5)."),
            new("impulse", new ListKind(new NumberKind(), 3), true, "Linear impulse vector [ix, iy, iz] in N*s (Tales coordinates: east, south, up)."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "push_voxels", "pos": [4.5, 3.2, 0.5], "radius": 1.2, "impulse": [18, 0, 4] }""");

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptOperation(new ScriptOperation(SetAtmosphereOp, ApplySetAtmosphere));
        domain.ScriptOperation(new ScriptOperation(SetDecalOp, ApplySetDecal));
        domain.ScriptOperation(new ScriptOperation(CameraCueOp, ApplyCameraCue));
        domain.ScriptOperation(new ScriptOperation(ChangeCellsOp, ApplyChangeCells));
        domain.ScriptOperation(new ScriptOperation(SetFigurePartsOp, ApplySetFigureParts));
        domain.ScriptOperation(new ScriptOperation(SetFigureClipsOp, ApplySetFigureClips));
        domain.ScriptOperation(new ScriptOperation(RagdollFigureOp, ApplyRagdollFigure));
        domain.ScriptOperation(new ScriptOperation(SeverFigurePartOp, ApplySeverFigurePart));
        domain.ScriptOperation(new ScriptOperation(CarveVoxelsOp, ApplyCarveVoxels));
        domain.ScriptOperation(new ScriptOperation(SculptVoxelsOp, ApplySculptVoxels));
        domain.ScriptOperation(new ScriptOperation(SetVoxelsOp, ApplySetVoxels));
        domain.ScriptOperation(new ScriptOperation(PushVoxelsOp, ApplyPushVoxels));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.SetAreaPresentation, ApplySetAreaPresentation));
        domain.ScriptOperation(new ScriptOperation(SurfaceSounds.StrikeOp, ApplyStrike));
    }

    private static void ApplyStrike(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        (StrikeFact? strike, string? problem) = SurfaceSounds.StrikeOf(campaign.Rules, campaign.Campaign.Area, json);
        campaign.Emit(strike ?? throw new ScriptValueException(problem!));
    }

    private static void ApplySetAreaPresentation(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        string? problem = ApplyAreaPresentationOverride(campaign.Rules, campaign.Campaign, area, json);
        if (problem is not null)
        {
            throw new ScriptValueException(problem);
        }
    }

    /// <summary>
    /// Applies a <c>set_area_presentation</c> payload to <paramref name="area"/>'s runtime override state,
    /// returning an error string if any referenced asset/area or value is invalid (leaving state unchanged on error).
    /// </summary>
    internal static string? ApplyAreaPresentationOverride(
        RustyTales.Core.Rules.RuleSet rules,
        CampaignState state,
        Definition area,
        JsonElement json,
        Definition? owner = null,
        string? opPath = null)
    {
        FeatureState features = state.Features;
        if (json.OptionalBoolean("reset") == true)
        {
            if (CheckPartyFitsInResultingMap(rules, state, area, resultingMapAreaId: null) is string resetProblem)
            {
                return resetProblem;
            }

            features.AreaPresentationOverrides.Remove(area.QualifiedId);
            features.PresentationRevision++;
            return null;
        }

        string? wallSetId = null;
        bool hasWallSet = json.TryGetProperty("wall_set", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.String;
        if (hasWallSet)
        {
            Definition? wsDef = owner is not null && opPath is not null
                ? rules.TryReference(owner, $"{opPath}.wall_set")
                : rules.Find(DefinitionTypes.Asset, wsEl.GetString()!, out _);
            if (wsDef is null)
            {
                return $"set_area_presentation wall_set '{wsEl.GetString()}' was not found.";
            }

            if (Media.Problem("wall_set", wsDef) is string wsProblem)
            {
                return $"set_area_presentation wall_set '{wsDef.QualifiedId}': {wsProblem}";
            }

            wallSetId = wsDef.QualifiedId;
        }

        string? wallStyle = null;
        bool hasWallStyle = json.TryGetProperty("wall_style", out JsonElement styleEl) && styleEl.ValueKind == JsonValueKind.String;
        if (hasWallStyle)
        {
            wallStyle = styleEl.GetString()!;
            if (wallStyle is not ("slab" or "sprite_quads"))
            {
                return $"set_area_presentation wall_style must be 'slab' or 'sprite_quads', not '{wallStyle}'.";
            }
        }

        Dictionary<string, string>? wallSlots = null;
        bool hasWallSlots = json.TryGetProperty("wall_slots", out JsonElement slotsEl) && slotsEl.ValueKind == JsonValueKind.Object;
        if (hasWallSlots)
        {
            wallSlots = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty prop in slotsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    return $"set_area_presentation wall_slots.{prop.Name} must be text.";
                }

                wallSlots[prop.Name] = prop.Value.GetString()!;
            }
        }

        string? view2dSheetId = null;
        bool hasView2dSheet = json.TryGetProperty("view_2d_sheet", out JsonElement sheetEl) && sheetEl.ValueKind == JsonValueKind.String;
        if (hasView2dSheet)
        {
            Definition? sheetDef = owner is not null && opPath is not null
                ? rules.TryReference(owner, $"{opPath}.view_2d_sheet")
                : rules.Find(DefinitionTypes.Asset, sheetEl.GetString()!, out _);
            if (sheetDef is null)
            {
                return $"set_area_presentation view_2d_sheet '{sheetEl.GetString()}' was not found.";
            }

            if (Media.Problem("tileset", sheetDef) is string sheetProblem)
            {
                return $"set_area_presentation view_2d_sheet '{sheetDef.QualifiedId}': {sheetProblem}";
            }

            view2dSheetId = sheetDef.QualifiedId;
        }

        string? view2dFallbackId = null;
        bool hasView2dFallback = json.TryGetProperty("view_2d_fallback", out JsonElement fbEl) && fbEl.ValueKind == JsonValueKind.String;
        if (hasView2dFallback)
        {
            Definition? fbDef = owner is not null && opPath is not null
                ? rules.TryReference(owner, $"{opPath}.view_2d_fallback")
                : rules.Find(DefinitionTypes.Asset, fbEl.GetString()!, out _);
            if (fbDef is null)
            {
                return $"set_area_presentation view_2d_fallback '{fbEl.GetString()}' was not found.";
            }

            if (Media.Problem("picture", fbDef) is string fbProblem)
            {
                return $"set_area_presentation view_2d_fallback '{fbDef.QualifiedId}': {fbProblem}";
            }

            view2dFallbackId = fbDef.QualifiedId;
        }

        int? view2dFallbackFrame = null;
        bool hasView2dFallbackFrame = json.TryGetProperty("view_2d_fallback_frame", out JsonElement fbfEl) && fbfEl.ValueKind == JsonValueKind.Number;
        if (hasView2dFallbackFrame)
        {
            if (!fbfEl.TryGetInt32(out int frame) || frame < 0)
            {
                return "set_area_presentation view_2d_fallback_frame must be a non-negative integer.";
            }

            view2dFallbackFrame = frame;
        }

        string? mapAreaId = null;
        bool hasMapArea = json.TryGetProperty("map_area", out JsonElement mapEl) && mapEl.ValueKind == JsonValueKind.String;
        if (hasMapArea)
        {
            Definition? mapDef = owner is not null && opPath is not null
                ? rules.TryReference(owner, $"{opPath}.map_area")
                : rules.Find(DefinitionTypes.Area, mapEl.GetString()!, out _);
            if (mapDef is null)
            {
                return $"set_area_presentation map_area '{mapEl.GetString()}' was not found.";
            }

            mapAreaId = mapDef.QualifiedId;
        }

        AreaPresentationOverride entry = features.AreaPresentationOverrides.TryGetValue(area.QualifiedId, out AreaPresentationOverride? existing)
            ? existing.Copy()
            : new AreaPresentationOverride();

        if (json.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in clearEl.EnumerateArray())
            {
                switch (item.GetString())
                {
                    case "wall_set": entry.WallSetId = null; break;
                    case "wall_style": entry.WallStyle = null; break;
                    case "wall_slots": entry.WallSlots = null; break;
                    case "view_2d_sheet": entry.View2dSheetId = null; break;
                    case "view_2d_fallback": entry.View2dFallbackId = null; break;
                    case "view_2d_fallback_frame": entry.View2dFallbackFrame = null; break;
                    case "map_area": entry.MapAreaId = null; break;
                }
            }
        }

        if (hasWallSet) entry.WallSetId = wallSetId;
        if (hasWallStyle) entry.WallStyle = wallStyle;
        if (hasWallSlots) entry.WallSlots = wallSlots!.Count > 0 ? wallSlots : null;
        if (hasView2dSheet) entry.View2dSheetId = view2dSheetId;
        if (hasView2dFallback) entry.View2dFallbackId = view2dFallbackId;
        if (hasView2dFallbackFrame) entry.View2dFallbackFrame = view2dFallbackFrame;
        if (hasMapArea) entry.MapAreaId = mapAreaId;

        if (CheckPartyFitsInResultingMap(rules, state, area, entry.MapAreaId) is string mapProblem)
        {
            return mapProblem;
        }

        if (entry.IsEmpty)
        {
            features.AreaPresentationOverrides.Remove(area.QualifiedId);
        }
        else
        {
            features.AreaPresentationOverrides[area.QualifiedId] = entry;
        }

        features.PresentationRevision++;
        return null;
    }

    private static string? CheckPartyFitsInResultingMap(
        RustyTales.Core.Rules.RuleSet rules,
        CampaignState state,
        Definition area,
        string? resultingMapAreaId)
    {
        if (state.Area != area)
        {
            return null;
        }

        Definition resultingMapArea = resultingMapAreaId is string id
            && rules.Find(DefinitionTypes.Area, id, out _) is Definition swapped
            && (swapped.Json.TryGetProperty("map", out _) || rules.AreaTilemaps.ContainsKey(swapped))
                ? swapped
                : area;
        if (!resultingMapArea.Json.TryGetProperty("map", out _) && !rules.AreaTilemaps.ContainsKey(resultingMapArea))
        {
            return null;
        }

        AreaMap map = AutoTiler.MapOf(rules, resultingMapArea);
        if (!map.Contains(state.X, state.Y))
        {
            return $"set_area_presentation cannot switch '{area.QualifiedId}' to map '{resultingMapArea.QualifiedId}' ({map.Width}x{map.Height}) while the party stands at [{state.X}, {state.Y}].";
        }

        return null;
    }

    private static void ApplySetAtmosphere(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        FeatureState features = campaign.Campaign.Features;
        if (json.OptionalBoolean("reset") == true)
        {
            features.PresentationRevision++;
            features.AtmosphereOverrides.Remove(area.QualifiedId);
            return;
        }

        // Check every value before changing anything, so a refused cue leaves the saved override as it was.
        if (json.TryGetProperty("fog", out JsonElement fog) && fog.TryGetProperty("color", out JsonElement fogColor)
            && !string.Equals(fogColor.GetString(), "horizon", StringComparison.OrdinalIgnoreCase))
        {
            Color(fogColor.GetString()!, "set_atmosphere fog.color");
        }

        string? skyColor = null;
        string? skyHorizon = null;
        if (json.TryGetProperty("sky", out JsonElement sky))
        {
            if (sky.TryGetProperty("color", out JsonElement color))
            {
                skyColor = Color(color.GetString()!, "set_atmosphere sky.color");
            }

            if (sky.TryGetProperty("horizon", out JsonElement horizon))
            {
                skyHorizon = Color(horizon.GetString()!, "set_atmosphere sky.horizon");
            }
        }

        string? tint = null;
        if (json.TryGetProperty("tint", out JsonElement tintEl))
        {
            tint = Color(tintEl.GetString()!, "set_atmosphere tint");
        }

        float? ambient = null;
        if (json.TryGetProperty("ambient", out JsonElement ambientEl))
        {
            double rawAmbient = ambientEl.GetDouble();
            if (rawAmbient is < 0 or > 1)
            {
                throw new ScriptValueException("set_atmosphere ambient must be between 0 and 1.");
            }

            ambient = (float)rawAmbient;
        }

        double? transitionSeconds = null;
        if (json.TryGetProperty("transition", out JsonElement transition))
        {
            transitionSeconds = transition.GetDouble() >= 0
                ? transition.GetDouble()
                : throw new ScriptValueException("set_atmosphere transition must be >= 0 seconds.");
        }

        AtmosphereOverride entry = features.AtmosphereOverrides.TryGetValue(area.QualifiedId, out AtmosphereOverride? existing)
            ? existing.Copy()
            : new AtmosphereOverride();
        if (json.TryGetProperty("clear", out JsonElement clear))
        {
            foreach (JsonElement block in clear.EnumerateArray())
            {
                string? blockName = block.GetString();
                if (blockName == "sky")
                {
                    entry.SkyColor = null;
                    entry.SkyHorizon = null;
                }
                else if (blockName == "tint")
                {
                    entry.Tint = null;
                }
                else if (blockName == "ambient")
                {
                    entry.Ambient = null;
                }
                else if (blockName is not null)
                {
                    FeaturesSection.SetAtmosphereBlock(entry, blockName, null);
                }
            }
        }

        foreach (string block in new[] { "fog", "bloom", "wind", "precipitation" })
        {
            if (json.TryGetProperty(block, out JsonElement value))
            {
                FeaturesSection.SetAtmosphereBlock(entry, block, value.Clone());
            }
        }

        entry.SkyColor = skyColor ?? entry.SkyColor;
        entry.SkyHorizon = skyHorizon ?? entry.SkyHorizon;
        entry.Tint = tint ?? entry.Tint;
        entry.Ambient = ambient ?? entry.Ambient;
        entry.Transition = transitionSeconds ?? entry.Transition;
        features.PresentationRevision++;
        features.AtmosphereOverrides[area.QualifiedId] = entry;
    }

    private static void ApplySetDecal(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        string id = json.GetProperty("id").GetString()!.Trim();
        if (id.Length == 0)
        {
            throw new ScriptValueException("set_decal needs a non-empty id.");
        }

        FeatureState features = campaign.Campaign.Features;
        string key = BoardObjects.KeyOf(area.QualifiedId, id);
        if (json.OptionalBoolean("remove") == true)
        {
            features.PresentationRevision++;
            features.ScriptDecals.Remove(key);
            return;
        }

        string rawFx = json.TryGetProperty("fx", out JsonElement fxEl)
            ? fxEl.GetString()!.Trim()
            : throw new ScriptValueException("set_decal needs \"fx\", the fx definition whose decals to stamp (or remove: true).");
        Definition fx = campaign.Rules.Find(DefinitionTypes.Fx, rawFx, out _)
            ?? throw new ScriptValueException($"set_decal names \"{rawFx}\", which isn't a loaded fx definition.");
        if (!fx.Json.TryGetProperty("decals", out JsonElement decals) || decals.GetArrayLength() == 0)
        {
            throw new ScriptValueException($"set_decal's fx {fx.QualifiedId} declares no decals; give it a \"decals\" list, or use spawn_fx for a one-shot effect.");
        }

        (int x, int y) = json.TryGetProperty("at", out JsonElement at)
            ? (at[0].GetInt32(), at[1].GetInt32())
            : (campaign.Campaign.X, campaign.Campaign.Y);
        double rotation = json.TryGetProperty("rotation", out JsonElement rot) ? rot.GetDouble() : 0;
        features.PresentationRevision++;
        features.ScriptDecals[key] = new ScriptDecal(fx.QualifiedId, x, y, rotation);
    }

    private static void ApplyCameraCue(DomainContext context, JsonElement json)
    {
        double strength = json.TryGetProperty("strength", out JsonElement s) ? s.GetDouble() : 0.15;
        double duration = json.TryGetProperty("duration", out JsonElement d) ? d.GetDouble() : 0.4;
        if (strength is <= 0 or > 1)
        {
            throw new ScriptValueException($"camera_cue strength must be > 0 and at most 1 (got {strength}).");
        }

        if (duration is <= 0 or > 5)
        {
            throw new ScriptValueException($"camera_cue duration must be > 0 and at most 5 seconds (got {duration}).");
        }

        CampaignContext.Of(context).Emit(new ScriptCameraCueFact(json.GetProperty("cue").GetString()!, strength, duration));
    }

    private static void ApplyChangeCells(DomainContext context, JsonElement json)
    {
        if (json.TryGetProperty("set_tiles", out JsonElement tiles))
        {
            foreach (JsonElement tile in tiles.EnumerateArray())
            {
                if (tile.TryGetProperty("area", out _))
                {
                    throw new ScriptValueException("change_cells set_tiles entries take no \"area\"; give the op's own \"area\" instead.");
                }
            }
        }

        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        CheckCells(campaign, area, json);
        List<Kernel.Facts.PlayFact> facts = [];
        campaign.Runner.Puzzles.ApplyTriggerCellChanges(area, json, campaign.Dice, facts);
        foreach (Kernel.Facts.PlayFact fact in facts)
        {
            campaign.Emit(fact);
        }
    }

    /// <summary>Refuses a cell outside <paramref name="area"/>'s map or an edge ID it doesn't name, which a trigger would skip.</summary>
    private static void CheckCells(CampaignContext campaign, Definition area, JsonElement json)
    {
        AreaMap map = campaign.Runner.Grid.Map(area);
        void Cell(JsonElement at, string path)
        {
            if (!map.Contains(at[0].GetInt32(), at[1].GetInt32()))
            {
                throw new ScriptValueException($"change_cells {path} {at.GetRawText()} is outside {area.QualifiedId}, whose map is {map.Width} by {map.Height}.");
            }
        }

        if (json.TryGetProperty("set_walls", out JsonElement walls))
        {
            int index = 0;
            foreach (JsonElement wall in walls.EnumerateArray())
            {
                string path = $"$.set_walls[{index++}]";
                if (wall.TryGetProperty("id", out JsonElement id))
                {
                    _ = GridExploration.FindNamedEdge(area, id.GetString()!)
                        ?? throw new ScriptValueException($"change_cells {path}.id: {area.QualifiedId} has no named edge or door \"{id.GetString()}\".");
                }
                else if (wall.TryGetProperty("at", out JsonElement at) && wall.TryGetProperty("facing", out _))
                {
                    Cell(at, $"{path}.at");
                }
                else
                {
                    throw new ScriptValueException($"change_cells {path} needs an \"id\", or \"at\" with \"facing\".");
                }

                bool toggles = wall.OptionalBoolean("toggle") == true;
                if (!toggles && !wall.TryGetProperty("edge", out _))
                {
                    throw new ScriptValueException($"change_cells {path} needs \"edge\" (the edge to set), or \"toggle\": true.");
                }
            }
        }

        if (json.TryGetProperty("set_tiles", out JsonElement tiles))
        {
            CheckTiles(campaign, area, tiles);
        }

        foreach (string list in new[] { "open_cells", "close_cells", "toggle_cells" })
        {
            if (json.TryGetProperty(list, out JsonElement cells))
            {
                int index = 0;
                foreach (JsonElement at in cells.EnumerateArray())
                {
                    Cell(at, $"$.{list}[{index++}]");
                }
            }
        }
    }

    /// <summary>Refuses a tile entry a trigger would skip or misread: no tilemap, a cell off a map that doesn't wrap, an unknown tile, or neither tile nor clear.</summary>
    private static void CheckTiles(CampaignContext campaign, Definition area, JsonElement tiles)
    {
        if (!campaign.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            throw new ScriptValueException($"change_cells $.set_tiles: {area.QualifiedId} has no tilemap; set_tiles changes tilemap cells (use set_walls or open_cells on other maps).");
        }

        bool wrap = area.Json.OptionalBoolean("wrap") == true;
        int index = 0;
        foreach (JsonElement tile in tiles.EnumerateArray())
        {
            string path = $"$.set_tiles[{index++}]";
            bool clears = tile.OptionalBoolean("clear") == true;
            if (tile.TryGetProperty("tile", out JsonElement name))
            {
                if (!tilemap.TryFindGlyph(name.GetString()!, out _))
                {
                    string known = string.Join(", ", tilemap.Tileset.Tiles.Values.Select(glyph => $"{glyph.Name} ('{glyph.Glyph}')"));
                    throw new ScriptValueException($"change_cells {path}.tile: \"{name.GetString()}\" isn't a tile of {area.QualifiedId}'s tileset. Tiles: {known}.");
                }
            }
            else if (!clears)
            {
                throw new ScriptValueException($"change_cells {path} needs \"tile\" (a glyph or tile name), or \"clear\": true to restore the authored cell.");
            }

            if (wrap)
            {
                continue;
            }

            (int x, int y) = tile.TryGetProperty("at", out JsonElement at)
                ? (at[0].GetInt32(), at[1].GetInt32())
                : tile.TryGetProperty("direction", out JsonElement direction)
                    ? campaign.Runner.Puzzles.ResolveDirectionalCell(
                        area,
                        tilemap,
                        direction.GetString()!,
                        tile.TryGetProperty("distance", out JsonElement distance)
                            ? Math.Max(0, distance.GetInt32())
                            : string.Equals(direction.GetString(), "here", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    : (campaign.Campaign.X, campaign.Campaign.Y);
            if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
            {
                throw new ScriptValueException($"change_cells {path} [{x},{y}] is outside {area.QualifiedId}, whose tilemap is {tilemap.Width} by {tilemap.Height}.");
            }
        }
    }

    private static Definition Area(CampaignContext campaign, JsonElement json)
    {
        if (!json.TryGetProperty("area", out JsonElement areaEl))
        {
            return campaign.Campaign.Area;
        }

        string raw = areaEl.GetString()!.Trim();
        return campaign.Rules.Find(DefinitionTypes.Area, raw, out _)
            ?? throw new ScriptValueException($"\"{raw}\" isn't a loaded area.");
    }

    private static string Color(string raw, string what)
    {
        string text = raw.Trim();
        bool hex = text.Length is 4 or 7 && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit);
        return hex ? text : throw new ScriptValueException($"{what} must be a hex colour (#rgb or #rrggbb), not \"{raw}\".");
    }

    /// <summary>Canonical saved key for a character's runtime figure overrides.</summary>
    public static string CharacterFigureKey(string characterId) => $"character:{characterId}";

    /// <summary>Canonical saved key for a tactical body's runtime figure overrides.</summary>
    public static string BodyFigureKey(string areaQualifiedId, string bodyId) => $"body:{areaQualifiedId}@{bodyId}";

    private static string ResolveFigureTargetKey(CampaignContext campaign, JsonElement json, string opName)
    {
        string raw = json.TryGetProperty("target", out JsonElement tEl)
            ? tEl.GetString()!.Trim()
            : "leader";
        if (raw.Length == 0 || raw.Equals("leader", StringComparison.OrdinalIgnoreCase) || raw.Equals("party", StringComparison.OrdinalIgnoreCase))
        {
            return Domains.Tactics.TacticsDomain.ActiveLeader(campaign.Campaign) is Character leader
                ? CharacterFigureKey(leader.Id)
                : throw new ScriptValueException($"{opName} $.target: the party is empty, so it has no leader.");
        }

        if (raw.StartsWith("character:", StringComparison.OrdinalIgnoreCase))
        {
            string id = raw[10..].Trim();
            return ScriptMembers.Find(campaign.Campaign.Party, id) is Character member
                ? CharacterFigureKey(member.Id)
                : throw new ScriptValueException($"{opName} $.target: {ScriptMembers.Unknown(campaign.Campaign.Party, id, "active party member")}");
        }

        Definition area = Area(campaign, json);
        string bodyId = raw.StartsWith("body:", StringComparison.OrdinalIgnoreCase) ? raw[5..].Trim() : raw;
        if (bodyId.Length == 0)
        {
            throw new ScriptValueException($"{opName} $.target: target must not be blank.");
        }

        return BodyFigureKey(area.QualifiedId, bodyId);
    }

    private static void ApplySetFigureParts(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string key = ResolveFigureTargetKey(campaign, json, "set_figure_parts");
        FeatureState features = campaign.Campaign.Features;

        bool reset = json.OptionalBoolean("reset") == true;
        SortedSet<string> parts = !reset && features.FigureHiddenParts.TryGetValue(key, out SortedSet<string>? existing)
            ? new SortedSet<string>(existing, StringComparer.OrdinalIgnoreCase)
            : new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        if (json.TryGetProperty("hide", out JsonElement hideEl))
        {
            foreach (JsonElement item in hideEl.EnumerateArray())
            {
                string part = item.GetString()!.Trim();
                if (part.Length > 0)
                {
                    parts.Add(part);
                }
            }
        }

        if (json.TryGetProperty("show", out JsonElement showEl))
        {
            foreach (JsonElement item in showEl.EnumerateArray())
            {
                string part = item.GetString()!.Trim();
                if (part.Length > 0)
                {
                    parts.Remove(part);
                }
            }
        }

        if (parts.Count == 0)
        {
            features.FigureHiddenParts.Remove(key);
        }
        else
        {
            features.FigureHiddenParts[key] = parts;
        }

        features.PresentationRevision++;
    }

    private static void ApplySetFigureClips(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string key = ResolveFigureTargetKey(campaign, json, "set_figure_clips");
        FeatureState features = campaign.Campaign.Features;

        bool reset = json.OptionalBoolean("reset") == true;
        Dictionary<string, string> clips = !reset && features.FigureClipOverrides.TryGetValue(key, out Dictionary<string, string>? existing)
            ? new Dictionary<string, string>(existing, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        if (json.TryGetProperty("clips", out JsonElement clipsEl))
        {
            foreach (JsonProperty entry in clipsEl.EnumerateObject())
            {
                string replacement = entry.Value.GetString()!.Trim();
                if (replacement.Length == 0)
                {
                    clips.Remove(entry.Name);
                }
                else
                {
                    clips[entry.Name] = replacement;
                }
            }
        }

        if (json.TryGetProperty("clear", out JsonElement clearEl))
        {
            foreach (JsonElement item in clearEl.EnumerateArray())
            {
                clips.Remove(item.GetString()!.Trim());
            }
        }

        if (clips.Count == 0)
        {
            features.FigureClipOverrides.Remove(key);
        }
        else
        {
            features.FigureClipOverrides[key] = clips;
        }

        features.PresentationRevision++;
    }

    private static void ApplyRagdollFigure(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string key = ResolveFigureTargetKey(campaign, json, "ragdoll_figure");
        FeatureState features = campaign.Campaign.Features;

        string mode = json.TryGetProperty("mode", out JsonElement modeEl)
            ? modeEl.GetString()!
            : features.FigureRagdolls.TryGetValue(key, out FigureRagdollState? cur) ? cur.Mode : "limp";
        if (string.Equals(mode, "off", StringComparison.Ordinal))
        {
            if (features.FigureRagdolls.Remove(key))
            {
                features.PresentationRevision++;
            }

            return;
        }

        features.FigureRagdolls.TryGetValue(key, out FigureRagdollState? existing);
        float blend = json.TryGetProperty("blend", out JsonElement blendEl)
            ? blendEl.GetSingle()
            : existing?.Blend ?? 1f;
        if (blend is < 0f or > 1f)
        {
            throw new ScriptValueException($"ragdoll_figure $.blend must be between 0 and 1, not {blend}.");
        }

        float? stiffness = json.TryGetProperty("stiffness", out JsonElement stiffEl) ? stiffEl.GetSingle() : existing?.Stiffness;
        float? damping = json.TryGetProperty("damping", out JsonElement dampEl) ? dampEl.GetSingle() : existing?.Damping;
        float? maxTorque = json.TryGetProperty("max_torque", out JsonElement torqEl) ? torqEl.GetSingle() : existing?.MaxTorque;
        if ((stiffness is < 0f) || (damping is < 0f) || (maxTorque is < 0f))
        {
            throw new ScriptValueException("ragdoll_figure stiffness, damping, and max_torque must be >= 0.");
        }

        string rootMode = json.TryGetProperty("root", out JsonElement rootEl)
            ? rootEl.GetString()!
            : existing?.RootMode ?? "simulated";
        string? preset = json.TryGetProperty("preset", out JsonElement presetEl)
            ? presetEl.GetString()
            : existing?.Preset;

        double? wx = existing?.WindX;
        double? wy = existing?.WindY;
        double? wz = existing?.WindZ;
        float? wDrag = existing?.WindDrag;
        if (json.TryGetProperty("wind", out JsonElement windEl))
        {
            JsonElement wVec = windEl.GetProperty("vector");
            wx = wVec[0].GetDouble();
            wy = wVec[1].GetDouble();
            wz = wVec[2].GetDouble();
            wDrag = windEl.TryGetProperty("drag", out JsonElement dragEl) ? dragEl.GetSingle() : 0.5f;
            if (wDrag < 0f)
            {
                throw new ScriptValueException($"ragdoll_figure $.wind.drag must be >= 0, not {wDrag}.");
            }
        }

        FigureRagdollImpulse? impulse = existing?.LastImpulse;
        if (json.TryGetProperty("impulse", out JsonElement impEl))
        {
            string? bone = impEl.TryGetProperty("bone", out JsonElement bEl) ? bEl.GetString()!.Trim() : null;
            double? px = null, py = null, pz = null;
            if (impEl.TryGetProperty("pos", out JsonElement pEl))
            {
                px = pEl[0].GetDouble();
                py = pEl[1].GetDouble();
                pz = pEl[2].GetDouble();
            }

            JsonElement vec = impEl.GetProperty("vector");
            ulong impSeq = ++features.NextFigurePhysicsSeq;
            impulse = new FigureRagdollImpulse(impSeq, bone, px, py, pz, vec[0].GetDouble(), vec[1].GetDouble(), vec[2].GetDouble());
        }

        ulong seq = ++features.NextFigurePhysicsSeq;
        features.FigureRagdolls[key] = new FigureRagdollState(mode, blend, stiffness, damping, maxTorque, rootMode, preset, wx, wy, wz, wDrag, seq, impulse);
        features.PresentationRevision++;
    }

    private static void ApplySeverFigurePart(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string key = ResolveFigureTargetKey(campaign, json, "sever_figure_part");
        FeatureState features = campaign.Campaign.Features;

        string bone = json.GetProperty("bone").GetString()!.Trim();
        if (bone.Length == 0)
        {
            throw new ScriptValueException("sever_figure_part $.bone must not be blank.");
        }

        double vx = 0, vy = 0, vz = 2.5;
        if (json.TryGetProperty("velocity", out JsonElement velEl))
        {
            vx = velEl[0].GetDouble();
            vy = velEl[1].GetDouble();
            vz = velEl[2].GetDouble();
        }

        double ax = 2.0, ay = 4.0, az = 1.0;
        if (json.TryGetProperty("angular_velocity", out JsonElement angEl))
        {
            ax = angEl[0].GetDouble();
            ay = angEl[1].GetDouble();
            az = angEl[2].GetDouble();
        }

        float length = json.TryGetProperty("length", out JsonElement lenEl) ? lenEl.GetSingle() : 0.35f;
        float radius = json.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetSingle() : 0.09f;
        float mass = json.TryGetProperty("mass", out JsonElement massEl) ? massEl.GetSingle() : 3.5f;
        if (length <= 0f || radius <= 0f || mass <= 0f)
        {
            throw new ScriptValueException("sever_figure_part length, radius, and mass must be > 0.");
        }

        if (!features.FigureSeveredParts.TryGetValue(key, out List<SeveredFigurePart>? list))
        {
            list = [];
            features.FigureSeveredParts[key] = list;
        }

        ulong seq = ++features.NextFigurePhysicsSeq;
        list.Add(new SeveredFigurePart(seq, bone, vx, vy, vz, ax, ay, az, length, radius, mass));
        features.PresentationRevision++;
    }

    private static void ApplyCarveVoxels(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        if (!area.Json.TryGetProperty("voxels", out _))
        {
            throw new ScriptValueException($"carve_voxels: area '{area.QualifiedId}' does not declare \"voxels\".");
        }

        double radius = json.GetProperty("radius_voxels").GetDouble();
        if (radius <= 0 || radius > 16)
        {
            throw new ScriptValueException($"carve_voxels $.radius_voxels must be > 0 and <= 16, not {radius}.");
        }

        JsonElement posEl = json.GetProperty("pos");
        double wx = posEl.GetProperty("x").GetDouble();
        double wy = posEl.GetProperty("y").GetDouble();
        double wz = posEl.TryGetProperty("z", out JsonElement zEl) ? zEl.GetDouble() : 0.6;
        bool preserveFloor = json.OptionalBoolean("preserve_floor") != false;
        bool preservePerimeter = json.OptionalBoolean("preserve_perimeter") != false;
        int? minZVoxel = json.TryGetProperty("min_z_voxel", out JsonElement mzEl) ? mzEl.GetInt32() : null;

        Definition surfaceSet = VoxelAreaResolver.SurfaceSetOf(campaign.Rules, area)!;
        string? scorchSurface = null;
        if (json.TryGetProperty("scorch_surface", out JsonElement ssEl))
        {
            scorchSurface = ssEl.GetString()!.Trim();
            if (!surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfacesEl)
                || !surfacesEl.TryGetProperty(scorchSurface, out _))
            {
                throw new ScriptValueException($"carve_voxels $.scorch_surface: unknown surface '{scorchSurface}' in '{surfaceSet.QualifiedId}'.");
            }
        }

        float scorchShare = json.TryGetProperty("scorch_share", out JsonElement shareEl) ? shareEl.GetSingle() : 1f;
        if (scorchShare is <= 0 or > 1)
        {
            throw new ScriptValueException($"carve_voxels $.scorch_share must be above 0 and at most 1, not {scorchShare}.");
        }

        AreaMap map = campaign.Runner.Grid.Map(area);
        AreaVoxels voxels = AreaVoxels.Read(campaign.Rules, area, map.Width, map.Height);
        int r = voxels.Resolution;
        radius *= voxels.Detail;
        minZVoxel *= voxels.Detail;
        FeatureState features = campaign.Campaign.Features;

        bool smooth = json.OptionalBoolean("smooth") == true;
        if (smooth)
        {
            double radiusCells = radius / r;
            double brushZ = wz;
            if (preserveFloor || minZVoxel is not null)
            {
                double minZCells = minZVoxel is int mz ? (double)mz / r : 0.0;
                if (preserveFloor)
                {
                    minZCells = Math.Max(minZCells, voxels.GroundAt((float)wx, (float)wy) + (0.5 / r));
                }

                brushZ = Math.Max(brushZ, minZCells + radiusCells);
            }

            if (!features.VoxelDensityBrushes.TryGetValue(area.QualifiedId, out List<VoxelDensityBrush>? areaBrushes))
            {
                areaBrushes = [];
                features.VoxelDensityBrushes[area.QualifiedId] = areaBrushes;
            }

            areaBrushes.Add(new VoxelDensityBrush("sphere", "subtract", wx, wy, brushZ, radiusCells, 0, 0, 0, 0, 0, 0, null, 1.0));
            if (scorchSurface is not null)
            {
                areaBrushes.Add(new VoxelDensityBrush("sphere", "paint", wx, wy, brushZ, radiusCells + (1.0 / r), 0, 0, 0, 0, 0, 0, scorchSurface, 1.0));
            }

            features.VoxelDensityRevision++;
            features.PresentationRevision++;
            return;
        }

        bool hasCubeObjects = voxels.Objects.Count > 0
            || (features.DynamicVoxelObjects.TryGetValue(area.QualifiedId, out List<DynamicVoxelObject>? dynObjs) && dynObjs.Count > 0);
        if ((voxels.Breakable || hasCubeObjects) && campaign.Runner.HostFillsVoxels)
        {
            features.VoxelCarves.Add(new VoxelCarve(area.QualifiedId, wx, wy, wz, radius / r));
            features.VoxelEditRevision++;
            features.PresentationRevision++;
        }

        int wallT = voxels.WallThickness;
        int maxVx = (map.Width * r) - 1;
        int maxVz = (map.Height * r) - 1;

        // Tales (x=east, y=south, z=up) -> Engine voxel (vx=east, vy=up, vz=south).
        double cx = wx * r;
        double cy = wz * r;
        double cz = wy * r;
        double outerRadius = scorchSurface is not null ? radius + 1.0 : radius;
        int span = (int)Math.Ceiling(outerRadius);

        int x0 = Math.Max(0, (int)Math.Floor(cx) - span);
        int x1 = Math.Min(maxVx, (int)Math.Ceiling(cx) + span);
        int y0 = Math.Max(0, (int)Math.Floor(cy) - span);
        int y1 = (int)Math.Ceiling(cy) + span;
        int z0 = Math.Max(0, (int)Math.Floor(cz) - span);
        int z1 = Math.Min(maxVz, (int)Math.Ceiling(cz) + span);

        if (!features.VoxelEdits.TryGetValue(area.QualifiedId, out Dictionary<(int X, int Y, int Z), string?>? areaEdits))
        {
            areaEdits = [];
            features.VoxelEdits[area.QualifiedId] = areaEdits;
        }

        bool changed = false;
        List<(int X, int Y, int Z)> written = features.WrittenIn(area.QualifiedId);
        void Write(int x, int y, int z, string? surface)
        {
            areaEdits[(x, y, z)] = surface;
            written.Add((x, y, z));
            changed = true;
        }

        VoxelPatches patches = new(scorchShare);
        double rSq = radius * radius;
        double outerSq = outerRadius * outerRadius;
        for (int vz = z0; vz <= z1; vz++)
        {
            int cellY = Math.Clamp(vz / r, 0, map.Height - 1);
            double vFrac = ((vz % r) + 0.5) / r;
            for (int vx = x0; vx <= x1; vx++)
            {
                int cellX = Math.Clamp(vx / r, 0, map.Width - 1);
                double uFrac = ((vx % r) + 0.5) / r;
                bool isPerimeter = vx < wallT || vx > maxVx - wallT || vz < wallT || vz > maxVz - wallT;
                VoxelProfile profile = voxels.At(cellX, cellY);
                int floorTop = (int)Math.Round(profile.FloorAt(uFrac, vFrac));
                if (voxels.Breakable)
                {
                    // A hole is level with the floor beside it, so what walks can go through.
                    floorTop--;
                }


                double dx = (vx + 0.5) - cx;
                double dz = (vz + 0.5) - cz;
                double horizSq = (dx * dx) + (dz * dz);
                if (horizSq > outerSq)
                {
                    continue;
                }

                for (int vy = y0; vy <= y1; vy++)
                {
                    double dy = (vy + 0.5) - cy;
                    double distSq = horizSq + (dy * dy);
                    if (distSq > outerSq)
                    {
                        continue;
                    }

                    bool protectedVoxel = (preservePerimeter && isPerimeter)
                        || (preserveFloor && vy <= floorTop)
                        || (minZVoxel is int minZ && vy < minZ)
                        || (voxels.Breakable && voxels.IsBreakableProtected(vx, vy, vz));

                    if (distSq <= rSq && !protectedVoxel)
                    {
                        if (!areaEdits.TryGetValue((vx, vy, vz), out string? existing) || existing is not null)
                        {
                            Write(vx, vy, vz, null);
                        }
                    }
                    else if (scorchSurface is not null && patches.Takes(vx, vy, vz))
                    {
                        // Paint surviving rim/protected voxels without overwriting already-carved voids.
                        if (!areaEdits.TryGetValue((vx, vy, vz), out string? existing)
                            || (existing is not null && !string.Equals(existing, scorchSurface, StringComparison.Ordinal)))
                        {
                            Write(vx, vy, vz, scorchSurface);
                        }
                    }
                }
            }
        }

        if (changed)
        {
            VoxelKitDomain.PutOut(campaign.Runner, area);
            features.VoxelEditRevision++;
            features.PresentationRevision++;
        }
    }

    private static void ApplySculptVoxels(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        if (!area.Json.TryGetProperty("voxels", out _))
        {
            throw new ScriptValueException($"sculpt_voxels: area '{area.QualifiedId}' does not declare \"voxels\".");
        }

        FeatureState features = campaign.Campaign.Features;
        bool reset = json.OptionalBoolean("reset") == true;
        bool hasOp = json.TryGetProperty("operation", out JsonElement opEl);
        bool hasPos = json.TryGetProperty("pos", out JsonElement posEl);
        bool hasRadius = json.TryGetProperty("radius", out JsonElement radiusEl);
        bool hasMin = json.TryGetProperty("min", out JsonElement minEl);
        bool hasMax = json.TryGetProperty("max", out JsonElement maxEl);
        bool hasBrushPayload = hasOp || hasPos || hasRadius || hasMin || hasMax;

        if (!hasBrushPayload)
        {
            if (!reset)
            {
                throw new ScriptValueException("sculpt_voxels needs \"operation\" with sphere (pos + radius) or box (min + max) geometry, or \"reset\": true.");
            }

            if (features.VoxelDensityBrushes.Remove(area.QualifiedId))
            {
                features.VoxelDensityRevision++;
                features.PresentationRevision++;
            }

            return;
        }

        if (!hasOp)
        {
            throw new ScriptValueException("sculpt_voxels $.operation: missing required field \"operation\" (\"add\", \"subtract\", \"smooth\", or \"paint\").");
        }

        string operation = opEl.GetString()!;
        double strength = json.TryGetProperty("strength", out JsonElement strEl) ? strEl.GetDouble() : 1.0;
        if (strength is <= 0 or > 1)
        {
            throw new ScriptValueException($"sculpt_voxels $.strength must be > 0 and <= 1, not {strength}.");
        }

        Definition surfaceSet = VoxelAreaResolver.SurfaceSetOf(campaign.Rules, area)!;
        string? surface = null;
        if (json.TryGetProperty("surface", out JsonElement surfEl))
        {
            surface = surfEl.GetString()!.Trim();
            if (!surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfacesEl)
                || !surfacesEl.TryGetProperty(surface, out _))
            {
                throw new ScriptValueException($"sculpt_voxels $.surface: unknown surface '{surface}' in '{surfaceSet.QualifiedId}'.");
            }
        }
        else if (operation is "add" or "paint")
        {
            throw new ScriptValueException($"sculpt_voxels $.surface: operation '{operation}' requires \"surface\" from '{surfaceSet.QualifiedId}'.");
        }

        string shape = json.TryGetProperty("shape", out JsonElement shapeEl)
            ? shapeEl.GetString()!
            : (hasMin || hasMax) && !hasPos ? "box" : "sphere";

        bool preserveFloor = json.OptionalBoolean("preserve_floor") == true;
        AreaMap map = campaign.Runner.Grid.Map(area);
        AreaVoxels voxels = AreaVoxels.Read(area, surfaceSet.QualifiedId, map.Width, map.Height);

        VoxelDensityBrush? brush;
        if (shape == "box")
        {
            if (!hasMin || !hasMax)
            {
                throw new ScriptValueException("sculpt_voxels: a \"box\" brush requires both \"min\" and \"max\" as [x, y, z] in world cells.");
            }

            double minX = minEl[0].GetDouble();
            double minY = minEl[1].GetDouble();
            double minZ = minEl[2].GetDouble();
            double maxX = maxEl[0].GetDouble();
            double maxY = maxEl[1].GetDouble();
            double maxZ = maxEl[2].GetDouble();
            if (minX >= maxX || minY >= maxY || minZ >= maxZ)
            {
                throw new ScriptValueException("sculpt_voxels: box \"min\" must be strictly less than \"max\" on every axis [x, y, z].");
            }

            if (preserveFloor && operation == "subtract")
            {
                double floorZ = voxels.GroundAt((float)((minX + maxX) * 0.5), (float)((minY + maxY) * 0.5)) + (0.5 / voxels.Resolution);
                minZ = Math.Max(minZ, floorZ);
            }

            brush = minZ < maxZ
                ? new VoxelDensityBrush("box", operation, 0, 0, 0, 0, minX, minY, minZ, maxX, maxY, maxZ, surface, strength)
                : null;
        }
        else
        {
            if (!hasPos)
            {
                throw new ScriptValueException("sculpt_voxels: a \"sphere\" brush requires \"pos\": { x, y, z? } in world cells.");
            }

            if (!hasRadius)
            {
                throw new ScriptValueException("sculpt_voxels: a \"sphere\" brush requires \"radius\" (> 0, at most 8) in world cells.");
            }

            double radius = radiusEl.GetDouble();
            if (radius is <= 0 or > 8)
            {
                throw new ScriptValueException($"sculpt_voxels $.radius must be > 0 and <= 8, not {radius}.");
            }

            double wx = posEl.GetProperty("x").GetDouble();
            double wy = posEl.GetProperty("y").GetDouble();
            double wz = posEl.TryGetProperty("z", out JsonElement zEl) ? zEl.GetDouble() : 0.6;
            if (preserveFloor && operation == "subtract")
            {
                double floorZ = voxels.GroundAt((float)wx, (float)wy) + (0.5 / voxels.Resolution);
                wz = Math.Max(wz, floorZ + radius);
            }

            brush = new VoxelDensityBrush("sphere", operation, wx, wy, wz, radius, 0, 0, 0, 0, 0, 0, surface, strength);
        }

        if (reset)
        {
            features.VoxelDensityBrushes.Remove(area.QualifiedId);
        }

        if (brush is not null)
        {
            if (!features.VoxelDensityBrushes.TryGetValue(area.QualifiedId, out List<VoxelDensityBrush>? areaBrushes))
            {
                areaBrushes = [];
                features.VoxelDensityBrushes[area.QualifiedId] = areaBrushes;
            }

            areaBrushes.Add(brush);
        }

        features.VoxelDensityRevision++;
        features.PresentationRevision++;
    }

    private static void ApplySetVoxels(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        if (!area.Json.TryGetProperty("voxels", out _))
        {
            throw new ScriptValueException($"set_voxels: area '{area.QualifiedId}' does not declare \"voxels\".");
        }

        Definition surfaceSet = VoxelAreaResolver.SurfaceSetOf(campaign.Rules, area)!;
        FeatureState features = campaign.Campaign.Features;
        bool reset = json.OptionalBoolean("reset") == true;
        bool changed = false;
        if (reset && (features.VoxelFalls.Remove(area.QualifiedId) | features.FallenPieces.Remove(area.QualifiedId) | features.VoxelEdits.Remove(area.QualifiedId)))
        {
            changed = true;
        }

        if (json.TryGetProperty("edits", out JsonElement editsEl))
        {
            Dictionary<(int X, int Y, int Z), string?>? areaEdits = null;
            List<(int X, int Y, int Z)> written = features.WrittenIn(area.QualifiedId);
            int idx = 0;
            foreach (JsonElement entry in editsEl.EnumerateArray())
            {
                JsonElement atEl = entry.GetProperty("at");
                (int vx, int vy, int vz) coord = (atEl[0].GetInt32(), atEl[1].GetInt32(), atEl[2].GetInt32());
                bool clear = entry.OptionalBoolean("clear") == true;
                string? surface = null;
                if (!clear)
                {
                    if (!entry.TryGetProperty("surface", out JsonElement sEl))
                    {
                        throw new ScriptValueException($"set_voxels $.edits[{idx}]: give \"surface\" or \"clear\": true.");
                    }

                    surface = sEl.GetString()!.Trim();
                    if (!surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfacesEl)
                        || !surfacesEl.TryGetProperty(surface, out _))
                    {
                        throw new ScriptValueException($"set_voxels $.edits[{idx}].surface: unknown surface '{surface}' in '{surfaceSet.QualifiedId}'.");
                    }
                }

                if (areaEdits is null && !features.VoxelEdits.TryGetValue(area.QualifiedId, out areaEdits))
                {
                    areaEdits = [];
                    features.VoxelEdits[area.QualifiedId] = areaEdits;
                }

                areaEdits[coord] = clear ? null : surface;
                written.Add(coord);
                changed = true;
                idx++;
            }
        }

        if (changed)
        {
            VoxelKitDomain.PutOut(campaign.Runner, area);
            features.VoxelEditRevision++;
            features.PresentationRevision++;
        }
    }

    private static void ApplyPushVoxels(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        if (!area.Json.TryGetProperty("voxels", out _))
        {
            throw new ScriptValueException($"push_voxels: area '{area.QualifiedId}' does not declare \"voxels\".");
        }

        JsonElement posEl = json.GetProperty("pos");
        double px = posEl[0].GetDouble();
        double py = posEl[1].GetDouble();
        double pz = posEl[2].GetDouble();
        double radius = json.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 1.5;
        if (!double.IsFinite(radius) || radius <= 0)
        {
            throw new ScriptValueException($"push_voxels $.radius must be > 0, not {radius}.");
        }

        JsonElement impEl = json.GetProperty("impulse");
        double ix = impEl[0].GetDouble();
        double iy = impEl[1].GetDouble();
        double iz = impEl[2].GetDouble();
        if (!double.IsFinite(px) || !double.IsFinite(py) || !double.IsFinite(pz)
            || !double.IsFinite(ix) || !double.IsFinite(iy) || !double.IsFinite(iz))
        {
            throw new ScriptValueException("push_voxels pos and impulse must be finite numbers.");
        }

        FeatureState features = campaign.Campaign.Features;
        features.VoxelImpulses.Add(new VoxelImpulse(area.QualifiedId, px, py, pz, radius, ix, iy, iz));
        features.VoxelImpulseRevision++;
    }
}
