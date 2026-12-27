using System.Globalization;
using System.Numerics;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>Play fact emitted when a place-mesh sliding door changes state.</summary>
public sealed record PlaceDoorFact(string AreaId, string DoorId, bool TargetOpen, double Progress) : PlayFact
{
    public override string Kind => "place_door";

    public override string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"Door '{DoorId}' {(TargetOpen ? "opens" : "closes")} ({Progress * 100:F0}%).");
}

/// <summary>Play fact emitted when an event-addressable place-mesh switch changes visibility, passability, or material.</summary>
public sealed record PlaceSwitchFact(string AreaId, string SwitchId, bool? Visible, bool? Solid, string? Material) : PlayFact
{
    public override string Kind => "place_switch";

    public override string Describe()
    {
        List<string> changes = [];
        if (Visible is bool v) changes.Add(v ? "shown" : "hidden");
        if (Solid is bool s) changes.Add(s ? "solid" : "ethereal");
        if (Material is string m) changes.Add($"material={m}");
        return $"Switch '{SwitchId}': {(changes.Count > 0 ? string.Join(", ", changes) : "updated")}.";
    }
}

/// <summary>Play fact emitted when a toggleable stationary light changes state.</summary>
public sealed record PlaceLightFact(string AreaId, string LightId, bool Enabled) : PlayFact
{
    public override string Kind => "place_light";

    public override string Describe() => $"Light '{LightId}' turned {(Enabled ? "on" : "off")}.";
}

/// <summary>Play fact emitted when a costed area transition (<c>travel</c>) moves the party.</summary>
public sealed record PlaceTravelFact(string FromAreaId, string ToAreaId, string Entry, decimal DaysCost, string? Currency, decimal CurrencyCost) : PlayFact
{
    public override string Kind => "travel";

    public override string Describe()
    {
        List<string> costs = [];
        if (DaysCost > 0) costs.Add(string.Create(CultureInfo.InvariantCulture, $"{DaysCost:0.##} days"));
        if (!string.IsNullOrEmpty(Currency) && CurrencyCost > 0) costs.Add(string.Create(CultureInfo.InvariantCulture, $"{CurrencyCost:0.##} {Currency}"));
        string suffix = costs.Count > 0 ? $" ({string.Join(", ", costs)})" : "";
        return $"Traveled to {ToAreaId} ({Entry}){suffix}.";
    }
}

/// <summary>
/// Built-in 3D place-mesh domain: multi-part static/door/switch meshes (inline JSON or binary <c>PRMESH02</c>),
/// composable with <c>terrain</c> heightfields, animated sliding doors synced with Engine <c>CharacterMeshInstance</c>,
/// event-addressable switchable face groups (visibility, passability, material swap), stationary
/// lights, and 3D world trigger volumes (portals, pressure plates, region borders) with costed <c>travel</c>.
/// </summary>
public sealed class PlaceMeshDomain : ITalesDomain
{
    public const string Kind = "place_mesh";

    private static readonly PlaceMeshSection Section = new();

    private static readonly ObjectKind MaterialFieldKind = new(
    [
        new("id", new TextKind(), true, "Unique material ID within this area's place_mesh."),
        new("texture", new ReferenceKind("asset", "surface"), false, "Optional repeating surface texture asset (surface slot)."),
        new("color", new TextKind(), false, "Optional base color/tint as #rgb or #rrggbb."),
        new("roughness", new NumberKind(), false, "Roughness in [0, 1] (default 1.0)."),
        new("alpha_mode", new EnumKind(["opaque", "cutout", "mask", "blend"]), false, "Alpha mode: opaque (default), cutout/mask, or blend."),
        new("alpha_cutoff", new NumberKind(), false, "Alpha cutoff threshold in [0, 1] for cutout/mask (default 0.5)."),
        new("emissive", new BooleanKind(), false, "If true, emits light at full brightness (or emissive_color / emissive_intensity)."),
        new("emissive_color", new TextKind(), false, "Optional emissive hex color (#rgb or #rrggbb)."),
        new("emissive_intensity", new NumberKind(), false, "Emissive intensity multiplier (default 1.0 when emissive is set)."),
        new("double_sided", new BooleanKind(), false, "Whether both faces render (default true)."),
        new("foliage_lighting", new BooleanKind(), false, "Enables two-sided foliage card shading with textured ambient lift (default 0.28) and grazing-angle Bayer dissolve (default [0.24, 0.50] at 64 texels) so shaded sides retain crisp albedo detail and edge-on cards vanish cleanly."),
        new("ambient_lift", new NumberKind(), false, "Albedo-modulated ambient lift in [0, 1] (default 0, or 0.28 when foliage_lighting is true)."),
        new("grazing_fade", new ListKind(new NumberKind(), 2), false, "Optional [lo, hi] geometric-angle |N·V| thresholds for texel-locked 4×4 Bayer grazing-angle card dissolve (0 <= lo < hi <= 1, or [0, 0] to disable). Defaults to [0.24, 0.50] when foliage_lighting is true."),
        new("grazing_texels", new NumberKind(), false, "Optional texture pixels per card along U/V for the texel-locked 4×4 Bayer grazing dissolve grid (> 0; defaults to 64)."),
        new("uv_scale", new ListKind(new NumberKind(), 2), false, "Optional [u, v] repeat UV scale (default [1, 1])."),
    ]);

    private static readonly ObjectKind PartBoxFieldKind = new(
    [
        new("min", new ListKind(new NumberKind(), 3), true, "Minimum [x, y, z] corner in Tales world units (X east, Y south, Z up)."),
        new("max", new ListKind(new NumberKind(), 3), true, "Maximum [x, y, z] corner."),
        new("material", new ScalarKind(), false, "Material ID or index overriding the part's default material."),
        new("uv_scale", new ListKind(new NumberKind(), 2), false, "Optional [u, v] repeat UV multiplier for this box."),
    ]);

    private static readonly ObjectKind PartRampFieldKind = new(
    [
        new("min", new ListKind(new NumberKind(), 3), true, "Minimum [x, y, z] corner."),
        new("max", new ListKind(new NumberKind(), 3), true, "Maximum [x, y, z] corner."),
        new("rise_toward", new EnumKind(Facings.Names), true, "Direction the ramp rises toward (north/east/south/west)."),
        new("material", new ScalarKind(), false, "Material ID or index."),
    ]);

    private static readonly ObjectKind PartQuadFieldKind = new(
    [
        new("corners", new ListKind(new ListKind(new NumberKind(), 3), 4), true, "Four [x, y, z] corners in Tales coordinates."),
        new("uvs", new ListKind(new ListKind(new NumberKind(), 2), 4), false, "Optional four [u, v] texture coordinates."),
        new("material", new ScalarKind(), false, "Material ID or index."),
    ]);

    private static readonly ObjectKind PartCutawayFieldKind = new(
    [
        new("roof", new TextKind(), true, "Roof footprint ID matching an entry in area.roofs[].id."),
        new("role", new EnumKind(["roof", "upper_story", "front_wall", "front_wall_stub"]), true,
            "Cutaway role: \"roof\" (hidden when party enters roof footprint), \"upper_story\" (hidden when party_story < story), \"front_wall\" (hidden when inside roof and facing toward camera), or \"front_wall_stub\" (shown only when its matching camera-facing front_wall is cut away)."),
        new("story", new IntegerKind(), false, "Optional 0-based floor index for upper_story cutaway (default 1 when role is upper_story, else 0)."),
        new("facing", new EnumKind(Facings.Names), false, "Optional outward wall normal (\"north\"|\"east\"|\"south\"|\"west\") for camera-facing front_wall / front_wall_stub cutaway."),
    ]);

    private static readonly ObjectKind BinaryCutawayFieldKind = new(
    [
        new("part_index", new IntegerKind(), true, "0-based part index inside the binary PRMESH02 mesh."),
        new("roof", new TextKind(), true, "Roof footprint ID matching an entry in area.roofs[].id."),
        new("role", new EnumKind(["roof", "upper_story", "front_wall", "front_wall_stub"]), true,
            "Cutaway role: \"roof\" (hidden when party enters roof footprint), \"upper_story\" (hidden when party_story < story), \"front_wall\" (hidden when inside roof and facing toward camera), or \"front_wall_stub\" (shown only when its matching camera-facing front_wall is cut away)."),
        new("story", new IntegerKind(), false, "Optional 0-based floor index for upper_story cutaway (default 1 when role is upper_story, else 0)."),
        new("facing", new EnumKind(Facings.Names), false, "Optional outward wall normal (\"north\"|\"east\"|\"south\"|\"west\") for camera-facing front_wall / front_wall_stub cutaway."),
        new("solid", new BooleanKind(), false, "Optional collision solidity override for this binary part (defaults to the binary part's solid flag)."),
    ]);

    private static readonly ObjectKind PartFieldKind = new(
    [
        new("id", new TextKind(), false, "Optional part identifier."),
        new("material", new ScalarKind(), false, "Default material ID or index for this part."),
        new("surface", new TextKind(), false, "Optional continuous surface rule ID hit by standing on this part."),
        new("door", new TextKind(), false, "Optional door ID binding this part to a movable door in place_mesh.doors."),
        new("switch", new TextKind(), false, "Optional switch ID binding this part to a switchable face group in place_mesh.switches."),
        new("cutaway", PartCutawayFieldKind, false, "Optional per-building roof, multi-story, and camera-facing front-wall cutaway binding tied to area.roofs[]."),
        new("starts_hidden", new BooleanKind(), false, "If true, hidden visually until shown by a switch operation."),
        new("starts_ethereal", new BooleanKind(), false, "If true, non-colliding until made solid by a switch operation."),
        new("solid", new BooleanKind(), false, "Whether this part contributes collision (default true)."),
        new("boxes", new ListKind(PartBoxFieldKind), false, "Inline solid axis-aligned boxes."),
        new("ramps", new ListKind(PartRampFieldKind), false, "Inline sloped wedge ramps."),
        new("quads", new ListKind(PartQuadFieldKind), false, "Inline textured quads."),
        new("vertices", new ListKind(new ListKind(new NumberKind(), 3)), false, "Optional raw [x, y, z] vertex positions (Tales axes)."),
        new("normals", new ListKind(new ListKind(new NumberKind(), 3)), false, "Optional per-vertex normals."),
        new("uvs", new ListKind(new ListKind(new NumberKind(), 2)), false, "Optional per-vertex [u, v] coordinates."),
        new("travel", new ListKind(new ListKind(new NumberKind(), 3)), false, "Optional per-vertex [dx, dy, dz] door travel vectors (Tales axes)."),
        new("indices", new ListKind(new IntegerKind()), false, "Optional triangle indices into vertices."),
        new("groups", new ListKind(new ObjectKind(
        [
            new("material", new ScalarKind(), true, "Material ID or index."),
            new("start", new IntegerKind(), true, "Starting index offset."),
            new("count", new IntegerKind(), true, "Index count."),
        ])), false, "Optional material index groups for raw vertices/indices."),
    ]);

    private static readonly ObjectKind PlacedObjectFieldKind = new(
    [
        new("id", new TextKind(), false, "Optional placed object ID (building, bridge, dock, prop)."),
        new("mesh", new TextKind(), false, "Optional module-relative PRMESH02 binary mesh file outside source/."),
        new("axes", new EnumKind(["engine", "tales"]), false, "Coordinate axes of binary mesh (default engine: X east, Y up, Z south)."),
        new("cutaways", new ListKind(BinaryCutawayFieldKind), false, "Optional per-part roof/upper-story/front-wall cutaway bindings for the binary PRMESH02 mesh."),
        new("parts", new ListKind(PartFieldKind), false, "Optional inline geometry parts in local space."),
        new("pos", new ListKind(new NumberKind(), 3), false, "World placement [x, y, z] in Tales coordinates (default [0, 0, 0])."),
        new("yaw", new NumberKind(), false, "Clockwise yaw around vertical axis in degrees (default 0)."),
        new("pitch", new NumberKind(), false, "Pitch in degrees (default 0)."),
        new("roll", new NumberKind(), false, "Roll in degrees (default 0)."),
        new("scale", new NumberKind(), false, "Uniform scale multiplier (> 0; default 1.0)."),
        new("ground_snap", new BooleanKind(), false, "If true on a terrain area, lifts pos.z by terrain.GroundAt(pos.x, pos.y)."),
    ]);

    private static readonly ObjectKind DoorFieldKind = new(
    [
        new("id", new TextKind(), true, "Unique door ID within this area."),
        new("part_index", new IntegerKind(), false, "Optional binary PRMESH02 door index mapped to this ID."),
        new("travel", new ListKind(new NumberKind(), 3), false, "Uniform [dx, dy, dz] travel vector in Tales axes when part has no per-vertex travel."),
        new("duration_ms", new IntegerKind(), false, "Slide travel duration in milliseconds (default 500; 0 = instant). A door about to move onto the party or a tactical body waits until they are out of the way. Whoever stands on a part that rises or sinks, such as a lift, goes with it; a lift waits rather than press them against a ceiling."),
        new("starts_open", new BooleanKind(), false, "Whether the door starts open (default false)."),
        new("rest_state", new EnumKind(["closed", "open"]), false, "Which state the authored rest vertices represent (default closed for inline parts, open for PRMESH02)."),
        new("auto_close_ms", new IntegerKind(), false, "Optional delay in milliseconds before an opened door closes automatically (0 = stay open)."),
        new("opening_hours", ClockDomain.OpeningHoursFieldKind, false, "Optional calendar schedule gating opening this door or residence."),
    ]);

    private static readonly ObjectKind SwitchFieldKind = new(
    [
        new("id", new TextKind(), true, "Unique event-addressable switch/face-group ID within this area."),
        new("part_index", new IntegerKind(), false, "Optional binary PRMESH02 switch/cog index mapped to this ID."),
        new("starts_hidden", new BooleanKind(), false, "Whether faces start hidden (default false)."),
        new("starts_ethereal", new BooleanKind(), false, "Whether faces start non-solid / passable (default false)."),
        new("material", new TextKind(), false, "Optional initial material override ID."),
    ]);

    /// <summary>How a light may animate.</summary>
    public static readonly string[] LightModes = ["steady", "flicker", "pulse", "strobe"];

    public static ObjectKind LightFieldKind { get; } = new(
    [
        new("id", new TextKind(), true, "Unique stationary light ID within this area."),
        new("pos", new ListKind(new NumberKind(), 3), true, "Light world position [x, y, z] in Tales coordinates."),
        new("color", new TextKind(), false, "Light hex color (#rgb or #rrggbb; default #ffddaa)."),
        new("intensity", new NumberKind(), false, "Light intensity (> 0; default 2.0)."),
        new("range", new NumberKind(), false, "Light range in world units (> 0; default 10.0)."),
        new("starts_on", new BooleanKind(), false, "Whether this light starts enabled (default true)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean expression gating when this light is active."),
        new("mode", new EnumKind(LightModes), false, "Optional client-side animation mode: \"steady\" (default), \"flicker\" (torch/faulty lamp), \"pulse\" (slow sine breathing), or \"strobe\" (periodic blink)."),
        new("speed", new NumberKind(), false, "Optional animation speed multiplier (> 0; default 1.0)."),
        new("min_intensity", new NumberKind(), false, "Optional minimum intensity fraction during animation (0..1; default 0.35)."),
        .. LightBeam.Fields(),
        new("wall_mount", VoxelDomain.WallMountFieldKind, false, "Optional wall-support metadata ({ at, wall_cell, face }) recorded for wall-mounted lights so removing the backing wall raises voxel.support_lost."),
    ]);

    private static readonly ObjectKind TravelFieldKind = new(
    [
        new("area", new ReferenceKind("area"), true, "Destination area ID."),
        new("entry", new TextKind(), true, "Named entry point in the destination area."),
        new("days", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Optional fictional travel time in days."),
        new("currency", new TextKind(), false, "Optional currency ID charged for travel."),
        new("cost", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Optional currency amount charged for travel."),
        new("text", new TextKind(), false, "Optional narration text emitted on arrival."),
        new("insufficient_event", new ReferenceKind("event"), false, "Optional event run instead if the party cannot afford the travel cost."),
        .. Journeys.OnTheWay,
    ]);

    private static readonly ObjectKind TriggerFieldKind = new(
    [
        new("id", new TextKind(), true, "Unique trigger volume ID within this area."),
        new("kind", new EnumKind(["portal", "plate", "border"]), true, "Trigger volume kind: portal (3D entrance), plate (floor pressure plate), or border (horizontal region edge)."),
        new("min", new ListKind(new NumberKind(), 3), false, "Minimum [x, y, z] AABB corner (required for portal/plate)."),
        new("max", new ListKind(new NumberKind(), 3), false, "Maximum [x, y, z] AABB corner (required for portal/plate)."),
        new("edge", new EnumKind(Facings.Names), false, "Region edge for kind=border (north, south, east, west)."),
        new("margin", new NumberKind(), false, "Border detection margin from bounds edge (default 0.5)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard expression."),
        new("once", new BooleanKind(), false, "If true, fires only once per campaign."),
        new("event", new ReferenceKind("event"), false, "Optional event run when entering this trigger."),
        new("on_stay", new ReferenceKind("event"), false, "Optional periodic event run every stay_interval_ms while remaining inside this trigger."),
        new("stay_interval_ms", new IntegerKind(), false, "Interval in game milliseconds between on_stay ticks while inside this trigger (default 1000)."),
        new("travel", TravelFieldKind, false, "Optional costed area transition triggered on entry."),
    ]);

    public static ObjectKind AreaPlaceMeshFieldKind { get; } = new(
    [
        new("eye_height", new NumberKind(), false, "Optional first-person eye height in world units (defaults to continuous.eye_height or 1.5)."),
        new("materials", new ListKind(MaterialFieldKind), false, "Material definitions supporting repeat UVs, alpha cutout/blend, emissive, and double-sided rendering."),
        new("mesh", new TextKind(), false, "Optional module-relative PRMESH02 binary place mesh file outside source/."),
        new("sectors_manifest", new TextKind(), false, "Optional module-relative path to a spatial streaming manifest (for example \"sectors/manifest.json\") slicing PRMESH02 geometry, cutaways, and prefab cells into load-on-demand sectors."),
        new("sector_size", new IntegerKind(), false, "Optional sector size override in cells (> 0; defaults to the manifest's sector_size or 64)."),
        new("active_radius", new IntegerKind(), false, "Optional Chebyshev active streaming ring radius in sectors (>= 0; defaults to the manifest's active_radius or 2)."),
        new("hysteresis_radius", new IntegerKind(), false, "Optional Chebyshev eviction ring radius in sectors (> active_radius; defaults to the manifest's hysteresis_radius or active_radius + 1)."),
        new("axes", new EnumKind(["engine", "tales"]), false, "Coordinate axes of binary mesh (default engine: X east, Y up, Z south)."),
        new("cutaways", new ListKind(BinaryCutawayFieldKind), false, "Optional per-part roof/upper-story/front-wall cutaway bindings for the binary PRMESH02 mesh."),
        new("parts", new ListKind(PartFieldKind), false, "Optional inline multi-part 3D geometry (static, doors, switches)."),
        new("objects", new ListKind(PlacedObjectFieldKind), false, "Optional placed 3D objects (buildings, bridges, docks, props) composable over terrain heightfields."),
        new("doors", new ListKind(DoorFieldKind), false, "Movable/sliding door parts synced across rendered mesh and Engine CharacterMeshInstance collision."),
        new("switches", new ListKind(SwitchFieldKind), false, "Event-addressable face groups supporting visibility, passability (solid/ethereal), and material swaps."),
        new("lights", new ListKind(LightFieldKind), false, "Stationary lights: point lights and spots (toggleable at runtime and/or guarded by when)."),
        new("triggers", new ListKind(TriggerFieldKind), false, "3D world trigger volumes (portals, floor pressure plates, horizontal region borders) firing events or costed travel."),
    ]);

    public static DefinitionType PlaceDoorEvent { get; } = new(
        "place_door",
        "Opens, closes, or toggles a sliding door in a place_mesh area, syncing both rendered mesh and Engine collision.",
        [
            new("door", new TextKind(), true, "The door ID in the target area's place_mesh.doors."),
            new("action", new EnumKind(["open", "close", "toggle"]), false, "Action to perform (default toggle)."),
            new("instant", new BooleanKind(), false, "If true, snaps immediately to the target position instead of sliding."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "open_gate", "kind": "place_door", "door": "portcullis", "action": "open" }""");

    public static DefinitionType PlaceSwitchEvent { get; } = new(
        "place_switch",
        "Updates an event-addressable place_mesh face group's visibility, passability (solid/ethereal), and/or material.",
        [
            new("switch", new TextKind(), true, "The switch ID in the target area's place_mesh.switches."),
            new("visible", new BooleanKind(), false, "Optional new visibility (true = shown, false = hidden)."),
            new("solid", new BooleanKind(), false, "Optional new passability (true = solid collision, false = ethereal/passable)."),
            new("material", new TextKind(), false, "Optional new material ID from place_mesh.materials."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "show_bridge", "kind": "place_switch", "switch": "magic_bridge", "visible": true, "solid": true, "material": "glow_stone" }""");

    public static DefinitionType PlaceLightEvent { get; } = new(
        "place_light",
        "Turns a toggleable stationary light on, off, or toggles it in a place_mesh area.",
        [
            new("light", new TextKind(), true, "The light ID in the target area's place_mesh.lights."),
            new("action", new EnumKind(["on", "off", "toggle"]), false, "Action to perform (default toggle)."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "douse_brazier", "kind": "place_light", "light": "hall_brazier", "action": "off" }""");

    public static DefinitionType TravelEvent { get; } = new(
        "travel",
        "Transitions the party to another area/entry with optional fictional travel time (days) and currency cost.",
        [
            new("area", new ReferenceKind("area"), true, "Destination area."),
            new("entry", new TextKind(), true, "Named entry point in the destination area."),
            new("days", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Optional fictional days elapsed during travel."),
            new("currency", new TextKind(), false, "Optional currency ID charged for travel."),
            new("cost", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Optional currency cost amount."),
            new("text", new TextKind(), false, "Optional narration emitted when traveling."),
            new("insufficient_event", new ReferenceKind("event"), false, "Optional event run instead if the party cannot afford the currency cost."),
            .. Journeys.OnTheWay,
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "cross_pass", "kind": "travel", "area": "valleys:east_road", "entry": "west_gate", "days": "1.5", "currency": "gold", "cost": "25" }""");

    public static DefinitionType SetPlaceDoorOp { get; } = new(
        "set_place_door",
        "Opens, closes, or toggles a place_mesh sliding door from a script.",
        [
            new("door", new TextKind(), true, "Door ID."),
            new("action", new TextKind(), false, "\"open\", \"close\", or \"toggle\" (default \"toggle\")."),
            new("instant", new BooleanKind(), false, "Optional instant snap flag."),
            new("area", new ReferenceKind("area"), false, "Optional area (defaults to current area)."),
        ],
        """{ "op": "set_place_door", "door": "portcullis", "action": "open" }""");

    public static DefinitionType SetPlaceSwitchOp { get; } = new(
        "set_place_switch",
        "Updates a place_mesh switchable face group's visibility, passability (solid/ethereal), and/or material from a script.",
        [
            new("switch", new TextKind(), true, "Switch ID."),
            new("visible", new BooleanKind(), false, "Optional visibility override."),
            new("solid", new BooleanKind(), false, "Optional passability override (true = solid, false = ethereal)."),
            new("material", new TextKind(), false, "Optional material ID override."),
            new("area", new ReferenceKind("area"), false, "Optional area (defaults to current area)."),
        ],
        """{ "op": "set_place_switch", "switch": "bridge", "visible": true, "solid": true, "material": "glow" }""");

    public static DefinitionType SetPlaceLightOp { get; } = new(
        "set_place_light",
        "Turns a toggleable place_mesh stationary light on, off, or toggles it from a script.",
        [
            new("light", new TextKind(), true, "Light ID."),
            new("action", new TextKind(), false, "\"on\", \"off\", or \"toggle\" (default \"toggle\")."),
            new("area", new ReferenceKind("area"), false, "Optional area (defaults to current area)."),
        ],
        """{ "op": "set_place_light", "light": "brazier", "action": "off" }""");

    public static DefinitionType TravelOp { get; } = new(
        "travel",
        "Performs a costed area transition (advancing days and optionally charging currency) from a script. With days, the party sets out once the handler that ran it is done, so operations after it still run before the departure. Events that they begin wait for the arrival.",
        [
            new("area", new ReferenceKind("area"), true, "Destination area (module:id)."),
            new("entry", new TextKind(), true, "Entry name in destination area."),
            new("days", new NumberKind(), false, "Optional travel time in days."),
            new("currency", new TextKind(), false, "Optional currency ID."),
            new("cost", new NumberKind(), false, "Optional currency cost."),
            new("text", new TextKind(), false, "Optional narration text."),
            new("interrupted_at", new ObjectKind(
            [
                new("area", new ReferenceKind("area"), true, "Area where the party is when the journey is interrupted."),
                new("entry", new TextKind(), true, "Entry in that area."),
            ]), false, "Lets what asks for the player (the interrupt operation) stop the journey partway, and says where that happens."),
            new("arrive_when", new TextKind(), false, "Condition for getting in, as an expression. Checked before the fare is paid, and again at the end of the journey."),
            new("closed_event", new ReferenceKind("event"), false, "Event run instead of the arrival when arrive_when no longer holds."),
        ],
        """{ "op": "travel", "area": "world:harbor", "entry": "dock", "days": 2, "currency": "gold", "cost": 20 }""");

    public string Id => "place_mesh";

    public string Description => "Generic 3D place_mesh renderer and spatial collision domain: multi-part static/door/switch meshes, terrain heightfield composition, stationary lights, and 3D trigger volumes with costed travel.";

    public static PlaceMeshState? Find(DomainState state) => state.Find(Section);

    public static PlaceMeshState StateOf(DomainState state) => state.Get(Section);

    public static bool HasPlaceMesh(Definition? area) => CompiledPlaceMesh.HasPlaceMesh(area);

    /// <summary>Returns the cached compiled <see cref="CompiledPlaceMesh"/> for <paramref name="area"/>.</summary>
    public static CompiledPlaceMesh MeshOf(CampaignRunner runner, Definition area) => runner.Continuous.PlaceMeshOf(area);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.SetCheck("area.place_mesh", CheckAreas);
        domain.RendererKind(new RendererKind(
            Kind,
            RendererSubject.Area,
            "Draws a multi-part 3D place_mesh (inline geometry and/or binary PRMESH02) with repeat UVs, alpha cutout/blend, emissive materials, sliding doors, switchable face groups, and stationary lights; also composes onto terrain heightfield areas."));
        domain.ClockWork(new ClockWork("place_mesh.doors", ClockPhase.Movement, NextDoorClockWork, RunDoorClockWork));

        domain.Kind(new DefinitionKind("event", PlaceDoorEvent, RunPlaceDoorEvent));
        domain.Kind(new DefinitionKind("event", PlaceSwitchEvent, RunPlaceSwitchEvent));
        domain.Kind(new DefinitionKind("event", PlaceLightEvent, RunPlaceLightEvent));
        domain.Kind(new DefinitionKind("event", TravelEvent, RunTravelEvent));

        domain.ScriptOperation(new ScriptOperation(SetPlaceDoorOp, ApplySetPlaceDoorScript));
        domain.ScriptOperation(new ScriptOperation(SetPlaceSwitchOp, ApplySetPlaceSwitchScript));
        domain.ScriptOperation(new ScriptOperation(SetPlaceLightOp, ApplySetPlaceLightScript));
        domain.ScriptOperation(new ScriptOperation(TravelOp, ApplyTravelScript));
        const string placeMeshSliceType = "{ area: string; name: string; parts_count: number; triggers_count: number; active_lights_count: number; doors: { id: string; open: boolean; progress: number }[]; switches: { id: string; visible: boolean; solid: boolean; material: string | null }[]; lights: { id: string; on: boolean }[]; triggers: { id: string; kind: string; once: boolean }[] } | null";
        domain.ProjectionSlice(new ProjectionSlice("place_mesh", ProjectPlaceMesh, placeMeshSliceType));

        domain.Command(new PlaceDoorCommand());
        domain.Command(new PlaceSwitchCommand());
        domain.Command(new PlaceLightCommand());
        domain.Command(new PlaceInspectCommand());

        domain.Fact("place_door", "A place_mesh sliding door opened, closed, or toggled.");
        domain.Fact("place_switch", "A place_mesh switchable face group changed visibility, passability, or material.");
        domain.Fact("place_light", "A stationary light turned on or off.");
        domain.Fact("travel", "The party completed a costed area transition.");
        domain.MovementStep(new MovementStep(MovementPhase.Triggers, "place_mesh.triggers", static (context, move) =>
        {
            if (!move.Continuous || !move.IsParty)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            if (ContinuousWorldDomain.Find(runner.State.Domains) is not { Active: true } pose)
            {
                return MovementOutcome.Continue;
            }

            if (EvaluateTriggers(runner, runner.State.Area, pose.Pose, context.Dice, campaign.FactSink, move.StepMs))
            {
                move.SuppressEncounters = true;
            }

            return MovementOutcome.Continue;
        }));
    }

    /// <summary>
    /// Returns all active stationary and dynamic runtime lights for <paramref name="area"/>
    /// (combining top-level <c>area.lights</c>, <c>area.place_mesh.lights</c>, and <c>set_light</c> overrides)
    /// in Engine world coordinates.
    /// </summary>
    public static IReadOnlyList<AreaLight> ActiveLights(CampaignRunner runner, Definition area)
    {
        List<AreaLightSnapshot> all = InspectLights(runner, area);
        if (all.Count == 0)
        {
            return [];
        }

        List<AreaLight> active = [];
        foreach (AreaLightSnapshot l in all)
        {
            if (!l.On)
            {
                continue;
            }

            // Tales (X east, Y south, Z up) -> Engine (X, Y=Z, Z=Y)
            Vector3 enginePos = new((float)l.X, (float)l.Z, (float)l.Y);
            SpatialVec3 aim = l.Beam.TalesAim;
            active.Add(new AreaLight(l.Id, enginePos, l.Color, l.Intensity, l.Range, l.Mode, l.Speed, l.MinIntensity)
            {
                Beam = l.Beam,
                Aim = new Vector3((float)aim.X, (float)aim.Z, (float)aim.Y),
            });
        }

        return active;
    }

    /// <summary>Returns all authored and runtime lights in <paramref name="area"/> (including lights currently off), for rendering and TS <c>lights()</c>.</summary>
    public static List<AreaLightSnapshot> InspectLights(CampaignRunner runner, Definition area)
    {
        List<PlaceLightDef> authored = CompiledPlaceMesh.ReadTopLevelLights(area);
        if (HasPlaceMesh(area))
        {
            CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
            if (mesh.Lights.Count > 0)
            {
                if (authored.Count == 0)
                {
                    authored = [.. mesh.Lights];
                }
                else
                {
                    HashSet<string> seen = authored.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (PlaceLightDef ml in mesh.Lights)
                    {
                        if (seen.Add(ml.Id))
                        {
                            authored.Add(ml);
                        }
                    }
                }
            }
        }

        authored.AddRange(VoxelKitDomain.LightsOf(runner, area));
        PlaceMeshAreaState? areaState = Find(runner.State.Domains)?.FindArea(area.QualifiedId);
        Dictionary<string, DynamicLightOverride> overrides = runner.State.Features.LightOverrides;
        HashSet<string> authoredIds = new(StringComparer.Ordinal);
        List<AreaLightSnapshot> result = [];

        foreach (PlaceLightDef light in authored)
        {
            authoredIds.Add(light.Id);
            overrides.TryGetValue(BoardObjects.KeyOf(area.QualifiedId, light.Id), out DynamicLightOverride? ov);

            bool enabled = ov?.Enabled is bool ovOn
                ? ovOn
                : (areaState is not null && areaState.Lights.TryGetValue(light.Id, out bool pmOn) ? pmOn : light.StartsOn);
            if (light.Gone || (enabled && light.WhenPath is not null && !runner.IsTrue(light.WhenOf ?? area, light.WhenPath)))
            {
                enabled = false;
            }

            double x = ov?.PosX ?? light.PositionTales.X;
            double y = ov?.PosY ?? light.PositionTales.Y;
            double z = ov?.PosZ ?? light.PositionTales.Z;
            string color = ov?.Color ?? light.Color;
            float intensity = ov?.Intensity ?? light.Intensity;
            float range = ov?.Range ?? light.Range;
            string mode = ov?.Mode ?? light.Mode;
            float speed = ov?.Speed ?? light.Speed;
            float minIntensity = ov?.MinIntensity ?? light.MinIntensity;
            LightBeam beam = ov is null ? light.Beam : ov.Beam.Over(light.Beam);

            result.Add(new AreaLightSnapshot(light.Id, x, y, z, color, intensity, range, mode, speed, minIntensity, beam, enabled, Dynamic: false));
        }

        if (overrides.Count > 0)
        {
            string prefix = $"{area.QualifiedId}@";
            foreach ((string key, DynamicLightOverride ov) in overrides.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!ov.Dynamic || !key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string id = key[prefix.Length..];
                if (authoredIds.Contains(id))
                {
                    continue;
                }

                if (ov.PosX is not double px || ov.PosY is not double py || ov.PosZ is not double pz)
                {
                    continue;
                }

                result.Add(new AreaLightSnapshot(
                    id,
                    px,
                    py,
                    pz,
                    ov.Color ?? "#ffddaa",
                    ov.Intensity ?? 2.0f,
                    ov.Range ?? 10.0f,
                    ov.Mode ?? "steady",
                    ov.Speed ?? 1.0f,
                    ov.MinIntensity ?? 0.35f,
                    ov.Beam,
                    ov.Enabled ?? true,
                    Dynamic: true));
            }
        }

        return result;
    }

    /// <summary>Sets or toggles a sliding door's target state, bumping collision/visual revisions.</summary>
    public static bool SetDoor(
        CampaignRunner runner,
        Definition area,
        string doorId,
        string action,
        bool instant,
        List<PlayFact> facts)
    {
        if (!HasPlaceMesh(area))
        {
            return false;
        }

        CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
        if (!mesh.Doors.TryGetValue(doorId, out PlaceDoorDef? def))
        {
            return false;
        }

        PlaceMeshAreaState areaState = StateOf(runner.State.Domains).Area(area.QualifiedId);
        if (!areaState.Doors.TryGetValue(doorId, out PlaceDoorState? live))
        {
            live = new PlaceDoorState
            {
                TargetOpen = def.StartsOpen,
                Progress = def.StartsOpen ? 1.0 : 0.0,
            };
            areaState.Doors[doorId] = live;
        }

        bool nextTarget = action.ToLowerInvariant() switch
        {
            "open" => true,
            "close" => false,
            _ => !live.TargetOpen,
        };
        if (nextTarget && def.OpeningHours is OpeningHoursSchedule schedule)
        {
            (bool isOpen, string? closedMessage) = schedule.Check(runner.CurrentDate);
            if (!isOpen)
            {
                facts.Add(new RefusedFact(closedMessage!));
                return false;
            }
        }

        live.TargetOpen = nextTarget;
        // With someone in the way even an instant door waits for them, and then slides.
        if ((instant || def.DurationMs <= 0)
            && MovesPeople(runner, area, mesh, areaState, doorId, live.Progress, nextTarget ? 1.0 : 0.0))
        {
            live.Progress = nextTarget ? 1.0 : 0.0;
            live.NextMotionAtMs = null;
            live.NextVisualClearAtMs = null;
            live.LastStepProgressDelta = 0;
            live.LastStepSeconds = 0;
            live.AutoCloseAtMs = nextTarget && def.AutoCloseMs > 0
                ? runner.State.Clock.PresentMs + def.AutoCloseMs
                : null;
            areaState.DirtyCollisionDoors.Add(doorId);
            areaState.CollisionRevision++;
            areaState.VisualRevision++;
        }
        else
        {
            live.AutoCloseAtMs = null;
            live.NextMotionAtMs = NextDoorStep(runner.State.Clock.PresentMs, runner.State.Clock.StepMs);
            live.NextVisualClearAtMs = null;
            areaState.VisualRevision++;
        }

        facts.Add(new PlaceDoorFact(area.QualifiedId, doorId, live.TargetOpen, live.Progress));
        return true;
    }

    /// <summary>Updates a switchable face group's visibility, passability (solid/ethereal), and/or material.</summary>
    public static bool SetSwitch(
        CampaignRunner runner,
        Definition area,
        string switchId,
        bool? visible,
        bool? solid,
        string? material,
        List<PlayFact> facts)
    {
        if (!HasPlaceMesh(area))
        {
            return false;
        }

        CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
        if (!mesh.Switches.ContainsKey(switchId) && !mesh.Parts.Any(p => string.Equals(p.SwitchId, switchId, StringComparison.Ordinal)))
        {
            return false;
        }

        PlaceMeshAreaState areaState = StateOf(runner.State.Domains).Area(area.QualifiedId);
        if (!areaState.Switches.TryGetValue(switchId, out PlaceSwitchState? live))
        {
            live = new PlaceSwitchState();
            areaState.Switches[switchId] = live;
        }

        bool collisionChanged = false;
        if (visible is bool v)
        {
            live.Hidden = !v;
        }

        if (solid is bool s)
        {
            bool nextEthereal = !s;
            if (live.Ethereal != nextEthereal)
            {
                live.Ethereal = nextEthereal;
                collisionChanged = true;
            }
        }

        if (material is not null)
        {
            live.Material = material;
        }

        if (collisionChanged)
        {
            areaState.DirtyCollisionSwitches.Add(switchId);
            areaState.CollisionRevision++;
        }

        areaState.VisualRevision++;
        facts.Add(new PlaceSwitchFact(area.QualifiedId, switchId, visible, solid, material));
        return true;
    }

    /// <summary>True when <paramref name="lightId"/> names a light of the area's own: in its <c>lights</c>, its <c>place_mesh.lights</c> or one that a piece of its voxel kit gives.</summary>
    public static bool HasNamedLight(CampaignRunner runner, Definition area, string lightId) => NamedLight(runner, area, lightId) is not null;

    private static PlaceLightDef? NamedLight(CampaignRunner runner, Definition area, string lightId) =>
        CompiledPlaceMesh.ReadTopLevelLights(area)
            .Concat(HasPlaceMesh(area) ? runner.Continuous.PlaceMeshOf(area).Lights : [])
            .Concat(VoxelKitDomain.LightsOf(runner, area))
            .FirstOrDefault(light => string.Equals(light.Id, lightId, StringComparison.Ordinal));

    /// <summary>Turns one of the area's own stationary lights on, off, or toggles it.</summary>
    public static bool SetLight(
        CampaignRunner runner,
        Definition area,
        string lightId,
        string action,
        List<PlayFact> facts)
    {
        if (NamedLight(runner, area, lightId) is not PlaceLightDef def)
        {
            return false;
        }

        PlaceMeshAreaState areaState = StateOf(runner.State.Domains).Area(area.QualifiedId);
        bool current = areaState.Lights.TryGetValue(lightId, out bool ov) ? ov : def.StartsOn;
        bool next = action.ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => !current,
        };
        areaState.Lights[lightId] = next;
        string overrideKey = BoardObjects.KeyOf(area.QualifiedId, lightId);
        if (runner.State.Features.LightOverrides.TryGetValue(overrideKey, out DynamicLightOverride? dynOv))
        {
            dynOv.Enabled = next;
        }

        areaState.VisualRevision++;
        facts.Add(new PlaceLightFact(area.QualifiedId, lightId, next));
        return true;
    }

    /// <summary>
    /// Syncs any dirty door/switch collision parts into the live Engine <see cref="ISpatialSession"/>
    /// via <see cref="ISpatialSession.ApplyCollisionResidency"/> and returns active moving door
    /// <see cref="SpatialMovingMesh"/> descriptors for the current step.
    /// </summary>
    internal static void SyncDynamicCollision(
        CampaignRunner runner,
        Definition area,
        ISpatialSession session,
        ref long syncedRevision,
        out IReadOnlyList<SpatialMovingMesh> movingMeshes)
    {
        movingMeshes = [];
        if (!HasPlaceMesh(area))
        {
            return;
        }

        PlaceMeshAreaState? areaState = Find(runner.State.Domains)?.FindArea(area.QualifiedId);
        if (areaState is null)
        {
            return;
        }

        CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);

        // Push atomic residency upserts/removals whenever any door or switch changed since last sync.
        if (areaState.CollisionRevision != syncedRevision
            && (areaState.DirtyCollisionDoors.Count > 0 || areaState.DirtyCollisionSwitches.Count > 0))
        {
            List<SpatialVec3> verts = [];
            List<SpatialTriangle> tris = [];
            List<SpatialCollisionPart> upserts = [];
            List<ulong> removals = [];

            foreach (CompiledPlaceMeshPart part in mesh.Parts)
            {
                bool doorDirty = part.DoorId is not null && areaState.DirtyCollisionDoors.Contains(part.DoorId);
                bool switchDirty = part.SwitchId is not null && areaState.DirtyCollisionSwitches.Contains(part.SwitchId);
                if (!doorDirty && !switchDirty)
                {
                    continue;
                }

                if (!mesh.IsPartSolid(part, areaState))
                {
                    removals.Add(part.CollisionPartId);
                }
                else
                {
                    double offsetFactor = mesh.DoorOffsetFactor(part, areaState);
                    Vector3[] positions = part.DisplacedPositions(offsetFactor);
                    CompiledPlaceMesh.EmitCollisionPart(part, positions, verts, tris, upserts);
                }
            }

            if (upserts.Count > 0 || removals.Count > 0)
            {
                session.ApplyCollisionResidency(new SpatialCollisionResidency(verts, tris, upserts, removals));
            }

            areaState.DirtyCollisionDoors.Clear();
            areaState.DirtyCollisionSwitches.Clear();
            syncedRevision = areaState.CollisionRevision;
        }

        // Collect active moving door instances for Engine CharacterMeshInstance carry/support.
        List<SpatialMovingMesh>? moving = null;
        foreach (CompiledPlaceMeshPart part in mesh.Parts)
        {
            if (part.DoorId is null || !mesh.IsPartSolid(part, areaState))
            {
                continue;
            }

            if (!areaState.Doors.TryGetValue(part.DoorId, out PlaceDoorState? live)
                || Math.Abs(live.LastStepProgressDelta) < 1e-7
                || live.LastStepSeconds <= 0)
            {
                continue;
            }

            double deltaFactor = part.RestOpen ? -live.LastStepProgressDelta : live.LastStepProgressDelta;
            Vector3 velocity = part.AverageTravel() * (float)(deltaFactor / live.LastStepSeconds);
            if (velocity.LengthSquared() < 1e-8f)
            {
                continue;
            }

            moving ??= [];
            moving.Add(new SpatialMovingMesh(
                part.CollisionPartId,
                part.CollisionPartId,
                new SpatialVec3(velocity.X, velocity.Y, velocity.Z)));
        }

        if (moving is not null)
        {
            movingMeshes = moving;
        }
    }

    /// <summary>Evaluates 3D world trigger volumes (portals, pressure plates, horizontal region borders) on entry. Returns true when any trigger fired an event or travel.</summary>
    internal static bool EvaluateTriggers(
        CampaignRunner runner,
        Definition area,
        WorldPose pose,
        DiceRoller dice,
        List<PlayFact> facts,
        long stepMs = 0)
    {
        if (!HasPlaceMesh(area))
        {
            return false;
        }

        CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
        if (mesh.Triggers.Count == 0)
        {
            return false;
        }

        ContinuousAreaConfig? contConfig = ContinuousAreaConfig.IsContinuous(area)
            ? runner.Continuous.ConfigOf(area)
            : null;
        double bodyHeight = contConfig?.BodyHeight ?? 1.8;
        SpatialVec3 bMin = contConfig?.BoundsMin ?? mesh.BoundsMin;
        SpatialVec3 bMax = contConfig?.BoundsMax ?? mesh.BoundsMax;

        PlaceMeshAreaState areaState = StateOf(runner.State.Domains).Area(area.QualifiedId);
        WorldPoint startPoint = pose.Point;
        int startCellX = runner.State.X;
        int startCellY = runner.State.Y;
        bool firedAny = false;

        foreach (PlaceTriggerDef trigger in mesh.Triggers)
        {
            if (trigger.Once && areaState.FiredTriggers.Contains(trigger.Id))
            {
                continue;
            }

            bool inside = IsInsideTrigger(trigger, startPoint, bodyHeight, bMin, bMax);
            bool wasInside = areaState.InsideTriggers.Contains(trigger.Id);
            if (!inside)
            {
                areaState.InsideTriggers.Remove(trigger.Id);
                areaState.TriggerStayElapsedMs.Remove(trigger.Id);
                continue;
            }

            if (wasInside)
            {
                if (stepMs > 0
                    && trigger.OnStayEventPath is not null
                    && trigger.StayIntervalMs > 0
                    && (trigger.WhenPath is null || runner.IsTrue(area, trigger.WhenPath))
                    && runner.Rules.References.TryGetValue((area, trigger.OnStayEventPath), out Definition? stayEvt))
                {
                    long elapsed = areaState.TriggerStayElapsedMs.GetValueOrDefault(trigger.Id) + stepMs;
                    while (elapsed >= trigger.StayIntervalMs && runner.State.Area == area && !runner.State.Ended && !runner.IsAwaitingInput())
                    {
                        elapsed -= trigger.StayIntervalMs;
                        runner.Chain.Run(stayEvt, dice, facts);
                        firedAny = true;
                        if (TriggerRelocated(runner, area, startPoint, startCellX, startCellY))
                        {
                            areaState.InsideTriggers.Clear();
                            areaState.TriggerStayElapsedMs.Remove(trigger.Id);
                            return true;
                        }
                    }

                    areaState.TriggerStayElapsedMs[trigger.Id] = elapsed;
                }

                continue;
            }

            if (trigger.WhenPath is not null && !runner.IsTrue(area, trigger.WhenPath))
            {
                continue;
            }

            areaState.InsideTriggers.Add(trigger.Id);
            if (trigger.Once)
            {
                areaState.FiredTriggers.Add(trigger.Id);
            }

            if (trigger.Travel is PlaceTravelDef travel)
            {
                if (ExecuteTravel(runner, area, travel, null, dice, facts))
                {
                    return true;
                }
            }

            if (trigger.EventPath is not null && runner.Rules.References.TryGetValue((area, trigger.EventPath), out Definition? evt))
            {
                firedAny = true;
                runner.Chain.Run(evt, dice, facts);
                bool relocated = TriggerRelocated(runner, area, startPoint, startCellX, startCellY);
                if (relocated || runner.State.Ended || runner.IsWorldHeld())
                {
                    if (relocated)
                    {
                        areaState.InsideTriggers.Clear();
                    }

                    return true;
                }
            }
        }

        return firedAny;
    }

    /// <summary>
    /// Computes parametric entry fractions <c>T</c> in <c>[0, 1]</c> along the continuous segment
    /// <paramref name="start"/> → <paramref name="end"/> where the body enters any eligible
    /// <c>place_mesh.triggers</c> volume (including thin volumes crossed mid-segment).
    /// </summary>
    internal static List<double> FindTriggerEntryParameters(
        CampaignRunner runner,
        Definition area,
        WorldPoint start,
        WorldPoint end,
        double bodyHeight,
        SpatialVec3 boundsMin,
        SpatialVec3 boundsMax)
    {
        List<double> hits = [];
        if (!HasPlaceMesh(area))
        {
            return hits;
        }

        CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
        if (mesh.Triggers.Count == 0)
        {
            return hits;
        }

        PlaceMeshAreaState areaState = StateOf(runner.State.Domains).Area(area.QualifiedId);
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double dz = end.Z - start.Z;

        foreach (PlaceTriggerDef trigger in mesh.Triggers)
        {
            if (trigger.Once && areaState.FiredTriggers.Contains(trigger.Id))
            {
                continue;
            }

            if (areaState.InsideTriggers.Contains(trigger.Id))
            {
                continue;
            }

            if (TryIntersectTriggerSegment(trigger, start, dx, dy, dz, bodyHeight, boundsMin, boundsMax, out double tEnter))
            {
                hits.Add(tEnter);
            }
        }

        return hits;
    }

    private static bool TriggerRelocated(CampaignRunner runner, Definition area, WorldPoint startPoint, int startCellX, int startCellY)
    {
        if (runner.State.Area != area || runner.SettingOut)
        {
            return true;
        }

        if (runner.State.X != startCellX || runner.State.Y != startCellY)
        {
            return true;
        }

        return ContinuousWorldDomain.Find(runner.State.Domains) is { Active: true } livePose
            && (Math.Abs(livePose.X - startPoint.X) > 1e-4
                || Math.Abs(livePose.Y - startPoint.Y) > 1e-4
                || Math.Abs(livePose.Z - startPoint.Z) > 1e-4);
    }

    private static bool TryIntersectTriggerSegment(
        PlaceTriggerDef trigger,
        WorldPoint start,
        double dx,
        double dy,
        double dz,
        double bodyHeight,
        SpatialVec3 boundsMin,
        SpatialVec3 boundsMax,
        out double tSample)
    {
        tSample = 0.0;
        double tMin = 0.0;
        double tMax = 1.0;

        if (string.Equals(trigger.Kind, "border", StringComparison.Ordinal))
        {
            double m = Math.Max(0.05, trigger.BorderMargin);
            bool ok = trigger.BorderEdge switch
            {
                Facing.North => ClipSlab(start.Y, dy, double.NegativeInfinity, boundsMin.Y + m, ref tMin, ref tMax),
                Facing.South => ClipSlab(start.Y, dy, boundsMax.Y - m, double.PositiveInfinity, ref tMin, ref tMax),
                Facing.West => ClipSlab(start.X, dx, double.NegativeInfinity, boundsMin.X + m, ref tMin, ref tMax),
                Facing.East => ClipSlab(start.X, dx, boundsMax.X - m, double.PositiveInfinity, ref tMin, ref tMax),
                _ => false,
            };
            if (!ok)
            {
                return false;
            }
        }
        else if (trigger.MinTales is SpatialVec3 min && trigger.MaxTales is SpatialVec3 max)
        {
            if (!ClipSlab(start.X, dx, min.X, max.X, ref tMin, ref tMax)
                || !ClipSlab(start.Y, dy, min.Y, max.Y, ref tMin, ref tMax)
                || !ClipSlab(start.Z, dz, min.Z - bodyHeight, max.Z, ref tMin, ref tMax))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        tSample = tMax > tMin
            ? Math.Min(tMax, tMin + Math.Min(1e-4, (tMax - tMin) * 0.5))
            : tMin;
        return tSample >= 0.0 && tSample <= 1.0;
    }

    private static bool ClipSlab(double p0, double dp, double min, double max, ref double tMin, ref double tMax)
    {
        if (Math.Abs(dp) < 1e-12)
        {
            return p0 >= min && p0 <= max;
        }

        double inv = 1.0 / dp;
        double a = double.IsNegativeInfinity(min) ? (dp > 0 ? double.NegativeInfinity : double.PositiveInfinity) : (min - p0) * inv;
        double b = double.IsPositiveInfinity(max) ? (dp > 0 ? double.PositiveInfinity : double.NegativeInfinity) : (max - p0) * inv;
        double lo = Math.Min(a, b);
        double hi = Math.Max(a, b);
        tMin = Math.Max(tMin, lo);
        tMax = Math.Min(tMax, hi);
        return tMin <= tMax;
    }

    internal static bool ExecuteTravel(
        CampaignRunner runner,
        Definition owner,
        PlaceTravelDef travel,
        Definition? next,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Definition destArea = runner.Rules.Reference(owner, travel.AreaPath);
        decimal days = travel.DaysExprPath is not null
            ? Math.Max(0, runner.Evaluate(owner, travel.DaysExprPath, dice).Number)
            : Math.Max(0, travel.DaysConst);
        decimal cost = travel.CostExprPath is not null
            ? Math.Max(0, runner.Evaluate(owner, travel.CostExprPath, dice).Number)
            : Math.Max(0, travel.CostConst);

        (JourneyStop? stop, JourneyGuard? arriveWhen, Definition? closed) = runner.Journeys.ReadOnTheWay(owner, travel.Path, travel.Json);
        Journey journey = new(runner.State.Area, destArea, travel.Entry, days, travel.Currency, cost, travel.Text, Next: next, Stop: stop, ArriveWhen: arriveWhen, Closed: closed);
        return SetOut(runner, journey, travel.InsufficientEventPath is not null && runner.Rules.References.TryGetValue((owner, travel.InsufficientEventPath), out Definition? insEvt) ? insEvt : null, dice, facts);
    }

    /// <summary>Takes the fare and begins the journey; false, having said why, when it can't begin.</summary>
    private static bool SetOut(CampaignRunner runner, Journey journey, Definition? insufficientEvent, DiceRoller dice, List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        if (runner.Journeys.Refusal(journey) is string refusal)
        {
            facts.Add(new RefusedFact(refusal));
            return false;
        }

        if (journey is { Currency: { Length: > 0 } currency, Cost: > 0 and decimal cost })
        {
            if (!CurrencyLedger.CanPay(state.Party, currency, cost, runner.Rules.CurrencyExchange))
            {
                if (insufficientEvent is not null)
                {
                    runner.Chain.Run(insufficientEvent, dice, facts);
                }
                else
                {
                    facts.Add(new TextFact(string.Create(CultureInfo.InvariantCulture, $"You need {cost:0.##} {currency} to travel there.")));
                }

                return false;
            }

            CurrencyLedger.Pay(state.Party, currency, cost, runner.Rules.CurrencyExchange);
        }

        runner.Undertake(journey, journey.Days > 0 ? runner.Calendar.DaysToGameMs(journey.Days) : 0, dice, facts);
        return true;
    }

    /// <summary>The party has left <paramref name="area"/> without walking out of its triggers, which run again when it comes back.</summary>
    internal static void ForgetTriggers(CampaignState state, Definition area) =>
        Find(state.Domains)?.FindArea(area.QualifiedId)?.InsideTriggers.Clear();

    private static bool IsInsideTrigger(
        PlaceTriggerDef trigger,
        WorldPoint feet,
        double bodyHeight,
        SpatialVec3 boundsMin,
        SpatialVec3 boundsMax)
    {
        if (string.Equals(trigger.Kind, "border", StringComparison.Ordinal))
        {
            double m = Math.Max(0.05, trigger.BorderMargin);
            return trigger.BorderEdge switch
            {
                Facing.North => feet.Y <= boundsMin.Y + m,
                Facing.South => feet.Y >= boundsMax.Y - m,
                Facing.West => feet.X <= boundsMin.X + m,
                Facing.East => feet.X >= boundsMax.X - m,
                _ => false,
            };
        }

        if (trigger.MinTales is not SpatialVec3 min || trigger.MaxTales is not SpatialVec3 max)
        {
            return false;
        }

        bool horiz = feet.X >= min.X && feet.X <= max.X && feet.Y >= min.Y && feet.Y <= max.Y;
        if (!horiz)
        {
            return false;
        }

        // Overlap vertical body span [feet.Z, feet.Z + bodyHeight] with [min.Z, max.Z].
        return feet.Z <= max.Z && (feet.Z + bodyHeight) >= min.Z;
    }

    private static ClockDeadline? NextDoorClockWork(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        PlaceMeshState? pmState = Find(campaign.State);
        if (pmState is null)
        {
            return null;
        }

        int stepMs = campaign.Campaign.Clock.StepMs;
        long nextStep = NextDoorStep(context.NowMs, stepMs);
        long? earliest = null;
        foreach ((string areaId, PlaceMeshAreaState areaState) in pmState.Areas)
        {
            if (campaign.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area || !HasPlaceMesh(area))
            {
                continue;
            }

            CompiledPlaceMesh mesh = campaign.Runner.Continuous.PlaceMeshOf(area);
            foreach ((string doorId, PlaceDoorState door) in areaState.Doors)
            {
                if (!mesh.Doors.ContainsKey(doorId))
                {
                    continue;
                }

                if (door.TargetOpen && door.Progress >= 1.0 && door.AutoCloseAtMs is long closeAt)
                {
                    earliest = earliest is null ? closeAt : Math.Min(earliest.Value, closeAt);
                }

                double target = door.TargetOpen ? 1.0 : 0.0;
                if (Math.Abs(door.Progress - target) >= 1e-6)
                {
                    door.NextMotionAtMs ??= nextStep;
                    earliest = earliest is null ? door.NextMotionAtMs : Math.Min(earliest.Value, door.NextMotionAtMs.Value);
                }

                if (door.NextVisualClearAtMs is long clearAt)
                {
                    earliest = earliest is null ? clearAt : Math.Min(earliest.Value, clearAt);
                }
            }
        }

        return earliest is long due ? new ClockDeadline(ClockTimeBasis.Simulation, due) : null;
    }

    private static void RunDoorClockWork(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        PlaceMeshState? state = Find(context.State);
        if (state is null)
        {
            return;
        }

        long nowMs = context.NowMs;
        int stepMs = runner.State.Clock.StepMs;
        foreach ((string areaId, PlaceMeshAreaState areaState) in state.Areas)
        {
            if (runner.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area || !HasPlaceMesh(area))
            {
                continue;
            }

            CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
            foreach ((string doorId, PlaceDoorState live) in areaState.Doors)
            {
                if (!mesh.Doors.TryGetValue(doorId, out PlaceDoorDef? def))
                {
                    continue;
                }

                if (live.TargetOpen && live.Progress >= 1.0 && live.AutoCloseAtMs is long closeAt && nowMs >= closeAt)
                {
                    live.TargetOpen = false;
                    live.AutoCloseAtMs = null;
                    live.NextMotionAtMs = nowMs % stepMs == 0 ? nowMs : NextDoorStep(nowMs, stepMs);
                }

                if (live.NextVisualClearAtMs is long clearAt && clearAt <= nowMs)
                {
                    live.NextVisualClearAtMs = null;
                    live.LastStepProgressDelta = 0;
                    live.LastStepSeconds = stepMs / 1000.0;
                }

                if (live.NextMotionAtMs is not long motionAt || motionAt > nowMs)
                {
                    continue;
                }

                live.NextMotionAtMs = null;
                live.LastStepProgressDelta = 0;
                live.LastStepSeconds = stepMs / 1000.0;
                double target = live.TargetOpen ? 1.0 : 0.0;
                if (Math.Abs(live.Progress - target) < 1e-6)
                {
                    live.Progress = target;
                    continue;
                }

                double before = live.Progress;
                double delta = def.DurationMs <= 0 ? 1.0 : (double)stepMs / def.DurationMs;
                double next = target > before ? Math.Min(1.0, before + delta) : Math.Max(0.0, before - delta);
                if (!MovesPeople(runner, area, mesh, areaState, doorId, before, next))
                {
                    live.NextMotionAtMs = checked(nowMs + stepMs);
                    continue;
                }

                live.Progress = next;
                if (Math.Abs(live.Progress - target) < 1e-6)
                {
                    live.Progress = target;
                }

                live.LastStepProgressDelta = live.Progress - before;
                if (live.TargetOpen && live.Progress >= 1.0 && def.AutoCloseMs > 0)
                {
                    live.AutoCloseAtMs = nowMs + def.AutoCloseMs;
                }

                if (Math.Abs(live.Progress - target) >= 1e-6)
                {
                    live.NextMotionAtMs = checked(nowMs + stepMs);
                }
                else if (Math.Abs(live.LastStepProgressDelta) >= 1e-7)
                {
                    live.NextVisualClearAtMs = checked(nowMs + stepMs);
                }

                areaState.DirtyCollisionDoors.Add(doorId);
                areaState.CollisionRevision++;
                areaState.VisualRevision++;
            }
        }
    }

    /// <summary>
    /// Clears the way for a door's next move, from one open progress to another. Whoever stands on a part that goes up or
    /// down goes with it: Tales moves a door by replacing its geometry, which the Engine doesn't see as a support that
    /// moves. False, with nobody moved, when the door has to wait: it would run into the party or a tactical body, or
    /// press somebody it lifts against something. Somebody already inside a part doesn't hold it.
    /// </summary>
    private static bool MovesPeople(
        CampaignRunner runner,
        Definition area,
        CompiledPlaceMesh mesh,
        PlaceMeshAreaState areaState,
        string doorId,
        double from,
        double to)
    {
        // Only the area being played has a collision session, and only there do bodies move.
        if (runner.SpatialBackend is null || runner.State.Area != area || !ContinuousAreaConfig.IsContinuous(area))
        {
            return true;
        }

        List<BodyCapsule> bodies = runner.Continuous.BodyCapsules(area);
        if (bodies.Count == 0)
        {
            return true;
        }

        ISpatialSession session = runner.Continuous.SyncPlaceCollision(area, out _);
        List<(ulong Id, Vector3 Move)> parts = mesh.Parts
            .Where(part => part.DoorId == doorId && mesh.IsPartSolid(part, areaState))
            .Select(part => (part.CollisionPartId, part.LeadingTravel() * (float)(part.RestOpen ? from - to : to - from)))
            .Where(part => part.Item2.LengthSquared() > 1e-12f)
            .ToList();
        List<(BodyCapsule Body, double Rise)> riders = [];
        foreach (BodyCapsule body in bodies)
        {
            double rise = 0;
            foreach ((ulong id, Vector3 move) in parts)
            {
                if (Math.Abs(move.Y) > 1e-6f && MeetsVertically(session, body, -0.1).Any(met => met.PartId == id))
                {
                    rise = move.Y;
                }
                else if (move.Y <= 1e-6f && Meets(session, body.Center, -move, body.Radius, body.Height).Any(met => met.PartId == id))
                {
                    // The part moving onto a body is the body moving the other way onto the part.
                    return false;
                }
            }

            if (rise == 0)
            {
                continue;
            }

            // What the rider meets that isn't the lift: a ceiling above it, or the floor it sets them down on.
            double reach = rise > 0 ? rise + 0.02 : rise;
            List<double> others = MeetsVertically(session, body, reach)
                .Where(met => parts.All(part => part.Id != met.PartId))
                .Select(met => met.Distance)
                .ToList();
            if (rise > 0 && others.Count > 0)
            {
                return false;
            }

            riders.Add((body, others.Count > 0 ? -others.Min() : rise));
        }

        foreach ((BodyCapsule body, double rise) in riders)
        {
            runner.Continuous.Carry(area, body, rise);
        }

        return true;
    }

    /// <summary>
    /// The collision parts somebody would run into going straight up or down, and how far off each is. It starts a little
    /// behind them, so that what they already touch counts, and is a little narrower, so that a wall beside them doesn't.
    /// </summary>
    private static IEnumerable<(ulong PartId, double Distance)> MeetsVertically(ISpatialSession session, BodyCapsule body, double rise)
    {
        const double Behind = 0.05;
        double way = Math.Sign(rise);
        double length = Math.Abs(rise) + Behind;
        SpatialVec3 start = body.Center with { Y = body.Center.Y - (way * Behind) };
        return Meets(session, start, new Vector3(0, (float)(way * length), 0), body.Radius * 0.9, body.Height)
            .Select(met => (met.PartId, Math.Max(0, (met.Fraction * length) - Behind)));
    }

    /// <summary>The collision parts a capsule would run into by moving; not the ones it is already inside of.</summary>
    private static IEnumerable<SpatialPartContact> Meets(ISpatialSession session, SpatialVec3 center, Vector3 move, double radius, double height)
    {
        SpatialVec3 end = new(center.X + move.X, center.Y + move.Y, center.Z + move.Z);
        return session.SweepCapsule(center, end, radius, height).Where(met => !met.StartsInside);
    }

    private static long NextDoorStep(long nowMs, int stepMs) => checked(((nowMs / stepMs) + 1) * stepMs);

    private static IDefinition? RunPlaceDoorEvent(DomainContext context, IDefinition definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition evt = (Definition)definition;
        Definition targetArea = evt.Json.TryGetProperty("area", out _)
            ? campaign.Rules.Reference(evt, "$.area")
            : campaign.Campaign.Area;
        string doorId = evt.Json.GetProperty("door").GetString()!;
        string action = evt.Json.TryGetProperty("action", out JsonElement aEl) ? aEl.GetString()! : "toggle";
        bool instant = evt.Json.TryGetProperty("instant", out JsonElement iEl) && iEl.GetBoolean();
        SetDoor(campaign.Runner, targetArea, doorId, action, instant, campaign.FactSink);
        return evt.Json.TryGetProperty("next", out _) ? campaign.Rules.Reference(evt, "$.next") : null;
    }

    private static IDefinition? RunPlaceSwitchEvent(DomainContext context, IDefinition definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition evt = (Definition)definition;
        Definition targetArea = evt.Json.TryGetProperty("area", out _)
            ? campaign.Rules.Reference(evt, "$.area")
            : campaign.Campaign.Area;
        string switchId = evt.Json.GetProperty("switch").GetString()!;
        bool? visible = evt.Json.TryGetProperty("visible", out JsonElement vEl) ? vEl.GetBoolean() : null;
        bool? solid = evt.Json.TryGetProperty("solid", out JsonElement sEl) ? sEl.GetBoolean() : null;
        string? material = evt.Json.TryGetProperty("material", out JsonElement mEl) ? mEl.GetString() : null;
        SetSwitch(campaign.Runner, targetArea, switchId, visible, solid, material, campaign.FactSink);
        return evt.Json.TryGetProperty("next", out _) ? campaign.Rules.Reference(evt, "$.next") : null;
    }

    private static IDefinition? RunPlaceLightEvent(DomainContext context, IDefinition definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition evt = (Definition)definition;
        Definition targetArea = evt.Json.TryGetProperty("area", out _)
            ? campaign.Rules.Reference(evt, "$.area")
            : campaign.Campaign.Area;
        string lightId = evt.Json.GetProperty("light").GetString()!;
        string action = evt.Json.TryGetProperty("action", out JsonElement aEl) ? aEl.GetString()! : "toggle";
        SetLight(campaign.Runner, targetArea, lightId, action, campaign.FactSink);
        return evt.Json.TryGetProperty("next", out _) ? campaign.Rules.Reference(evt, "$.next") : null;
    }

    private static IDefinition? RunTravelEvent(DomainContext context, IDefinition definition)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition evt = (Definition)definition;
        JsonElement json = evt.Json;
        string entry = json.GetProperty("entry").GetString()!;
        PlaceTravelDef travel = new(
            AreaPath: "$.area",
            Entry: entry,
            DaysExprPath: json.TryGetProperty("days", out _) ? "$.days" : null,
            DaysConst: 0,
            Currency: json.TryGetProperty("currency", out JsonElement curEl) ? curEl.GetString() : null,
            CostExprPath: json.TryGetProperty("cost", out _) ? "$.cost" : null,
            CostConst: 0,
            Text: json.TryGetProperty("text", out JsonElement tEl) ? tEl.GetString() : null,
            InsufficientEventPath: json.TryGetProperty("insufficient_event", out _) ? "$.insufficient_event" : null,
            Path: "$",
            Json: json);

        // The journey runs what comes next itself, whenever it arrives.
        ExecuteTravel(campaign.Runner, evt, travel, campaign.Next(evt, "$.next"), campaign.Dice!, campaign.FactSink);
        return null;
    }

    private static void ApplySetPlaceDoorScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string doorId = RequireText(json, "door");
        string action = json.TryGetProperty("action", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString()! : "toggle";
        bool instant = json.TryGetProperty("instant", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.True;
        if (!SetDoor(campaign.Runner, area, doorId, action, instant, campaign.FactSink))
        {
            throw new ScriptRefusedException($"Area '{area.QualifiedId}' has no place_mesh door '{doorId}'.");
        }
    }

    private static void ApplySetPlaceSwitchScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string switchId = RequireText(json, "switch");
        bool? visible = json.TryGetProperty("visible", out JsonElement vEl) && vEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? vEl.GetBoolean() : null;
        bool? solid = json.TryGetProperty("solid", out JsonElement sEl) && sEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? sEl.GetBoolean() : null;
        string? material = json.TryGetProperty("material", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
        if (!SetSwitch(campaign.Runner, area, switchId, visible, solid, material, campaign.FactSink))
        {
            throw new ScriptRefusedException($"Area '{area.QualifiedId}' has no place_mesh switch '{switchId}'.");
        }
    }

    private static void ApplySetPlaceLightScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string lightId = RequireText(json, "light");
        string action = json.TryGetProperty("action", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString()! : "toggle";
        if (!SetLight(campaign.Runner, area, lightId, action, campaign.FactSink))
        {
            throw new ScriptRefusedException($"Area '{area.QualifiedId}' has no place_mesh light '{lightId}'.");
        }
    }

    private static void ApplyTravelScript(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string areaId = RequireText(json, "area");
        Definition destArea = campaign.Rules.Find(DefinitionTypes.Area, areaId, out _)
            ?? throw new ScriptValueException($"travel names area \"{areaId}\", which isn't a loaded area.");
        string entry = RequireText(json, "entry");
        decimal days = json.TryGetProperty("days", out JsonElement dEl) && dEl.TryGetDecimal(out decimal d) ? d : 0;
        string? currency = json.TryGetProperty("currency", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
        decimal cost = json.TryGetProperty("cost", out JsonElement costEl) && costEl.TryGetDecimal(out decimal cv) ? cv : 0;
        string? text = json.TryGetProperty("text", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
        JourneyStop? stop = null;
        if (json.TryGetProperty("interrupted_at", out JsonElement stopEl) && stopEl.ValueKind == JsonValueKind.Object)
        {
            string stopId = RequireText(stopEl, "area");
            Definition stopArea = campaign.Rules.Find(DefinitionTypes.Area, stopId, out _)
                ?? throw new ScriptValueException($"travel's interrupted_at names area \"{stopId}\", which isn't a loaded area.");
            stop = new JourneyStop(stopArea, RequireText(stopEl, "entry"));
            if (!Journeys.HasEntry(stopArea, stop.Entry))
            {
                throw new ScriptValueException($"travel's interrupted_at names entry \"{stop.Entry}\", which {stopArea.QualifiedId} doesn't have.");
            }
        }

        Definition? closed = null;
        if (json.OptionalText("closed_event") is string closedId)
        {
            closed = campaign.Rules.Find(DefinitionTypes.Event, closedId, out string? problem) ?? throw new ScriptValueException(problem ?? $"travel's closed_event names \"{closedId}\", which isn't a loaded event.");
        }

        Journey journey = new(
            campaign.Campaign.Area,
            destArea,
            entry,
            days,
            currency,
            cost,
            text,
            Stop: stop,
            ArriveWhen: json.OptionalText("arrive_when") is string guard ? new JourneyGuard(null, guard) : null,
            Closed: closed);
        if (campaign.Runner.Journeys.Refusal(journey) is string refusal)
        {
            throw new ScriptRefusedException(refusal);
        }

        if (!SetOut(campaign.Runner, journey, null, campaign.Dice!, campaign.FactSink))
        {
            throw new ScriptRefusedException("Cannot afford travel cost.");
        }
    }

    private static Definition ResolveScriptArea(CampaignContext campaign, JsonElement json)
    {
        if (json.TryGetProperty("area", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String)
        {
            string id = aEl.GetString()!;
            return campaign.Rules.Find(DefinitionTypes.Area, id, out _)
                ?? throw new ScriptValueException($"area \"{id}\" is not a loaded area.");
        }

        return campaign.Campaign.Area;
    }

    private static string RequireText(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new ScriptValueException($"the operation needs {field}, as text");

    private static void CheckLightsArray(
        JsonElement lightsEl,
        string pathPrefix,
        HashSet<string> lightIds,
        Action<string, string> problem)
    {
        int i = 0;
        foreach (JsonElement l in lightsEl.EnumerateArray())
        {
            string id = l.GetProperty("id").GetString()!;
            if (!lightIds.Add(id))
            {
                problem($"{pathPrefix}[{i}].id", $"Duplicate light ID '{id}'.");
            }

            CheckLight(l, $"{pathPrefix}[{i}]", problem);
            i++;
        }
    }

    /// <summary>Checks what one stationary light says of how it shines: an area's, or the one a generator emits.</summary>
    internal static void CheckLight(JsonElement light, string path, Action<string, string> problem)
    {
        if (light.TryGetProperty("intensity", out JsonElement inEl) && inEl.GetDouble() <= 0)
        {
            problem($"{path}.intensity", "intensity must be > 0.");
        }

        if (light.TryGetProperty("range", out JsonElement rgEl) && rgEl.GetDouble() <= 0)
        {
            problem($"{path}.range", "range must be > 0.");
        }

        if (light.TryGetProperty("color", out JsonElement cEl) && !AreaTerrain.TryParseColor(cEl.GetString(), out _, out _, out _))
        {
            problem($"{path}.color", $"'{cEl.GetString()}' is not a valid hex color (#rgb or #rrggbb).");
        }

        if (light.TryGetProperty("speed", out JsonElement spEl) && spEl.GetDouble() <= 0)
        {
            problem($"{path}.speed", "speed must be > 0.");
        }

        if (light.TryGetProperty("min_intensity", out JsonElement minEl) && (minEl.GetDouble() < 0 || minEl.GetDouble() > 1))
        {
            problem($"{path}.min_intensity", "min_intensity must be in [0, 1].");
        }

        LightBeam.Check(light, LightBeam.Read(light).IsSpot, (field, message) => problem($"{path}.{field}", message));
    }

    private static void CheckAreas(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet? rules = definitions as RuleSet;
        foreach (Definition area in definitions.OfType("area").Cast<Definition>())
        {
            bool explicitRenderer = area.Json.TryGetProperty("renderer", out JsonElement rendererEl) && rendererEl.GetString() == Kind;
            bool hasBlock = area.Json.TryGetProperty("place_mesh", out JsonElement pm);
            bool hasTopLevelLights = area.Json.TryGetProperty("lights", out JsonElement topLightsEl);
            if (!explicitRenderer && !hasBlock && !hasTopLevelLights)
            {
                continue;
            }

            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
                report(new ModuleDiagnostic("area.place_mesh", message, module, file, jsonPath));
            }

            HashSet<string> lightIds = new(StringComparer.Ordinal);
            if (hasTopLevelLights)
            {
                CheckLightsArray(topLightsEl, "$.lights", lightIds, Problem);
            }

            if (!explicitRenderer && !hasBlock)
            {
                continue;
            }

            if (explicitRenderer && !hasBlock)
            {
                Problem("$.renderer", "The place_mesh renderer draws from \"place_mesh\", and this area has none.");
                continue;
            }

            if (pm.TryGetProperty("eye_height", out JsonElement ehEl) && ehEl.GetDouble() <= 0)
            {
                Problem("$.place_mesh.eye_height", "eye_height must be > 0.");
            }

            HashSet<string> materialIds = new(StringComparer.Ordinal);
            int materialCount = 0;
            if (pm.TryGetProperty("materials", out JsonElement matsEl))
            {
                int i = 0;
                foreach (JsonElement m in matsEl.EnumerateArray())
                {
                    string id = m.GetProperty("id").GetString()!;
                    if (!materialIds.Add(id))
                    {
                        Problem($"$.place_mesh.materials[{i}].id", $"Duplicate material ID '{id}'.");
                    }

                    if (m.TryGetProperty("roughness", out JsonElement rEl) && (rEl.GetDouble() < 0 || rEl.GetDouble() > 1))
                    {
                        Problem($"$.place_mesh.materials[{i}].roughness", "roughness must be in [0, 1].");
                    }

                    if (m.TryGetProperty("color", out JsonElement cEl) && !AreaTerrain.TryParseColor(cEl.GetString(), out _, out _, out _))
                    {
                        Problem($"$.place_mesh.materials[{i}].color", $"'{cEl.GetString()}' is not a valid hex color (#rgb or #rrggbb).");
                    }

                    if (m.TryGetProperty("emissive_color", out JsonElement ecEl) && !AreaTerrain.TryParseColor(ecEl.GetString(), out _, out _, out _))
                    {
                        Problem($"$.place_mesh.materials[{i}].emissive_color", $"'{ecEl.GetString()}' is not a valid hex color (#rgb or #rrggbb).");
                    }

                    MeshKitDomain.CheckGrazingFields(m, $"$.place_mesh.materials[{i}]", Problem);

                    i++;
                }

                materialCount = i;
            }

            HashSet<string> doorIds = new(StringComparer.Ordinal);
            if (pm.TryGetProperty("doors", out JsonElement doorsEl))
            {
                int i = 0;
                foreach (JsonElement d in doorsEl.EnumerateArray())
                {
                    string id = d.GetProperty("id").GetString()!;
                    if (!doorIds.Add(id))
                    {
                        Problem($"$.place_mesh.doors[{i}].id", $"Duplicate door ID '{id}'.");
                    }

                    if (d.TryGetProperty("duration_ms", out JsonElement durEl) && durEl.GetInt32() < 0)
                    {
                        Problem($"$.place_mesh.doors[{i}].duration_ms", "duration_ms must be >= 0.");
                    }

                    i++;
                }
            }

            HashSet<string> switchIds = new(StringComparer.Ordinal);
            if (pm.TryGetProperty("switches", out JsonElement switchesEl))
            {
                int i = 0;
                foreach (JsonElement s in switchesEl.EnumerateArray())
                {
                    string id = s.GetProperty("id").GetString()!;
                    if (!switchIds.Add(id))
                    {
                        Problem($"$.place_mesh.switches[{i}].id", $"Duplicate switch ID '{id}'.");
                    }

                    if (s.TryGetProperty("material", out JsonElement smEl) && materialCount > 0 && !materialIds.Contains(smEl.GetString()!))
                    {
                        Problem($"$.place_mesh.switches[{i}].material", $"Unknown material '{smEl.GetString()}'.");
                    }

                    i++;
                }
            }

            if (pm.TryGetProperty("lights", out JsonElement lightsEl))
            {
                CheckLightsArray(lightsEl, "$.place_mesh.lights", lightIds, Problem);
            }

            if (pm.TryGetProperty("triggers", out JsonElement triggersEl))
            {
                HashSet<string> triggerIds = new(StringComparer.Ordinal);
                int i = 0;
                foreach (JsonElement t in triggersEl.EnumerateArray())
                {
                    string path = $"$.place_mesh.triggers[{i}]";
                    string id = t.GetProperty("id").GetString()!;
                    if (!triggerIds.Add(id))
                    {
                        Problem($"{path}.id", $"Duplicate trigger ID '{id}'.");
                    }

                    string kind = t.GetProperty("kind").GetString()!;
                    if (kind == "border")
                    {
                        if (!t.TryGetProperty("edge", out _))
                        {
                            Problem(path, "border trigger requires \"edge\" (north, south, east, or west).");
                        }
                    }
                    else
                    {
                        if (!t.TryGetProperty("min", out JsonElement minEl) || !t.TryGetProperty("max", out JsonElement maxEl))
                        {
                            Problem(path, $"{kind} trigger requires both \"min\" and \"max\" 3D bounds.");
                        }
                        else if (minEl[0].GetDouble() > maxEl[0].GetDouble()
                            || minEl[1].GetDouble() > maxEl[1].GetDouble()
                            || minEl[2].GetDouble() > maxEl[2].GetDouble())
                        {
                            Problem($"{path}.max", "Trigger max must be >= min on all three axes.");
                        }
                    }

                    if (!t.TryGetProperty("event", out _) && !t.TryGetProperty("travel", out _))
                    {
                        Problem(path, "Trigger must declare \"event\" and/or \"travel\".");
                    }

                    if (t.TryGetProperty("travel", out JsonElement trEl) && rules is not null)
                    {
                        string areaPath = $"{path}.travel.area";
                        if (rules.References.TryGetValue((area, areaPath), out Definition? destArea))
                        {
                            string entry = trEl.GetProperty("entry").GetString()!;
                            if (!destArea.Json.TryGetProperty("entries", out JsonElement entries) || !entries.TryGetProperty(entry, out _))
                            {
                                Problem($"{path}.travel.entry", $"Destination area '{destArea.QualifiedId}' has no entry named '{entry}'.");
                            }
                        }

                        Journeys.CheckStop(rules, area, $"{path}.travel", trEl, Problem);
                    }

                    i++;
                }
            }

            // Validate place_mesh cutaway.roof bindings against area.roofs[].id.
            HashSet<string> declaredRoofs = new(StringComparer.Ordinal);
            if (area.Json.TryGetProperty("roofs", out JsonElement areaRoofsEl) && areaRoofsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement r in areaRoofsEl.EnumerateArray())
                {
                    if (r.TryGetProperty("id", out JsonElement rIdEl) && rIdEl.ValueKind == JsonValueKind.String)
                    {
                        declaredRoofs.Add(rIdEl.GetString()!);
                    }
                }
            }

            void CheckCutawayParts(JsonElement partsArray, string basePath)
            {
                int pIdx = 0;
                foreach (JsonElement partEl in partsArray.EnumerateArray())
                {
                    if (partEl.TryGetProperty("cutaway", out JsonElement cutEl) && cutEl.ValueKind == JsonValueKind.Object)
                    {
                        string roofId = cutEl.GetProperty("roof").GetString()!;
                        if (string.IsNullOrWhiteSpace(roofId) || !declaredRoofs.Contains(roofId))
                        {
                            Problem($"{basePath}[{pIdx}].cutaway.roof",
                                $"Cutaway roof '{roofId}' does not match any entry in area.roofs[] (declared: {(declaredRoofs.Count == 0 ? "none" : string.Join(", ", declaredRoofs.OrderBy(x => x, StringComparer.Ordinal)))}).");
                        }
                    }

                    pIdx++;
                }
            }

            void CheckBinaryCutaways(JsonElement cutawaysArray, string basePath, string meshKeyPath)
            {
                PlaceMeshBinary? bin = null;
                if (rules is not null)
                {
                    rules.ModuleRules.PlaceMeshes.TryGetValue((area, meshKeyPath), out bin);
                }

                HashSet<int> seenParts = [];
                int cIdx = 0;
                foreach (JsonElement cutEl in cutawaysArray.EnumerateArray())
                {
                    int partIndex = cutEl.GetProperty("part_index").GetInt32();
                    if (partIndex < 0)
                    {
                        Problem($"{basePath}[{cIdx}].part_index", $"Binary cutaway part_index {partIndex} must be >= 0.");
                    }
                    else if (!seenParts.Add(partIndex))
                    {
                        Problem($"{basePath}[{cIdx}].part_index", $"Duplicate cutaway binding for binary part_index {partIndex}.");
                    }
                    else if (bin is not null && partIndex >= bin.Parts.Count)
                    {
                        Problem($"{basePath}[{cIdx}].part_index",
                            $"Binary cutaway part_index {partIndex} is out of range for '{meshKeyPath}' ({bin.Parts.Count} part(s)).");
                    }

                    string roofId = cutEl.GetProperty("roof").GetString()!;
                    if (string.IsNullOrWhiteSpace(roofId) || !declaredRoofs.Contains(roofId))
                    {
                        Problem($"{basePath}[{cIdx}].roof",
                            $"Cutaway roof '{roofId}' does not match any entry in area.roofs[] (declared: {(declaredRoofs.Count == 0 ? "none" : string.Join(", ", declaredRoofs.OrderBy(x => x, StringComparer.Ordinal)))}).");
                    }

                    cIdx++;
                }
            }

            if (pm.TryGetProperty("parts", out JsonElement rootPartsEl) && rootPartsEl.ValueKind == JsonValueKind.Array)
            {
                CheckCutawayParts(rootPartsEl, "$.place_mesh.parts");
            }

            if (pm.TryGetProperty("cutaways", out JsonElement rootCutawaysEl) && rootCutawaysEl.ValueKind == JsonValueKind.Array)
            {
                CheckBinaryCutaways(rootCutawaysEl, "$.place_mesh.cutaways", "$.place_mesh.mesh");
            }

            if (pm.TryGetProperty("objects", out JsonElement objectsForCutaway) && objectsForCutaway.ValueKind == JsonValueKind.Array)
            {
                int oIdx = 0;
                foreach (JsonElement objEl in objectsForCutaway.EnumerateArray())
                {
                    if (objEl.TryGetProperty("parts", out JsonElement objPartsEl) && objPartsEl.ValueKind == JsonValueKind.Array)
                    {
                        CheckCutawayParts(objPartsEl, $"$.place_mesh.objects[{oIdx}].parts");
                    }

                    if (objEl.TryGetProperty("cutaways", out JsonElement objCutawaysEl) && objCutawaysEl.ValueKind == JsonValueKind.Array)
                    {
                        CheckBinaryCutaways(objCutawaysEl, $"$.place_mesh.objects[{oIdx}].cutaways", $"$.place_mesh.objects[{oIdx}].mesh");
                    }

                    oIdx++;
                }
            }

            // Validate binary PRMESH02 material group bounds if loaded.
            if (rules is not null)
            {
                void CheckBinary(string keyPath)
                {
                    if (!rules.ModuleRules.PlaceMeshes.TryGetValue((area, keyPath), out PlaceMeshBinary? bin))
                    {
                        return;
                    }

                    int effectiveMats = Math.Max(1, materialCount);
                    foreach (PlaceMeshBinaryPart part in bin.Parts)
                    {
                        foreach (PlaceMeshBinaryGroup group in part.Groups)
                        {
                            if (group.Material < 0 || group.Material >= effectiveMats)
                            {
                                Problem(keyPath, $"Binary mesh references material {group.Material}, but place_mesh.materials declares {materialCount}.");
                                return;
                            }
                        }
                    }
                }

                CheckBinary("$.place_mesh.mesh");
                if (pm.TryGetProperty("objects", out JsonElement objectsEl))
                {
                    int objIdx = 0;
                    foreach (JsonElement obj in objectsEl.EnumerateArray())
                    {
                        if (obj.TryGetProperty("scale", out JsonElement scEl) && scEl.GetDouble() <= 0)
                        {
                            Problem($"$.place_mesh.objects[{objIdx}].scale", "scale must be > 0.");
                        }

                        CheckBinary($"$.place_mesh.objects[{objIdx}].mesh");
                        objIdx++;
                    }
                }
            }
        }
    }

    // ---- Commands ----

    private sealed class PlaceDoorCommand : Command<(string DoorId, string Action, bool Instant)>
    {
        public override string Verb => "door";

        public override IReadOnlyList<string> Syntax => ["door <id> [open|close|toggle] [instant]"];

        public override string Description => "Open, close, or toggle a sliding door in a place_mesh area.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string DoorId, string Action, bool Instant) parsed)
        {
            parsed = default;
            if (words.Count is < 2 or > 4 || !string.Equals(words[0], "door", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (!HasPlaceMesh(campaign.Campaign.Area))
            {
                return false;
            }

            string doorId = words[1];
            string action = words.Count >= 3 ? words[2].ToLowerInvariant() : "toggle";
            bool instant = false;
            if (action == "instant")
            {
                action = "toggle";
                instant = true;
            }
            else if (action is not ("open" or "close" or "toggle"))
            {
                return false;
            }

            if (words.Count == 4)
            {
                if (!string.Equals(words[3], "instant", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                instant = true;
            }

            parsed = (doorId, action, instant);
            return true;
        }

        public override void Run(DomainContext context, (string DoorId, string Action, bool Instant) input)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (!SetDoor(campaign.Runner, campaign.Campaign.Area, input.DoorId, input.Action, input.Instant, campaign.FactSink))
            {
                context.Emit(new RefusedFact($"No place_mesh door named '{input.DoorId}' in this area."));
            }
        }
    }

    private sealed class PlaceSwitchCommand : Command<(string SwitchId, bool? Visible, bool? Solid, string? Material)>
    {
        public override string Verb => "switch";

        public override IReadOnlyList<string> Syntax => ["switch <id> [show|hide|solid|ethereal|material <mat>]"];

        public override string Description => "Toggle visibility, passability, or material of an event-addressable place_mesh switch.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string SwitchId, bool? Visible, bool? Solid, string? Material) parsed)
        {
            parsed = default;
            if (words.Count < 3 || !string.Equals(words[0], "switch", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (!HasPlaceMesh(campaign.Campaign.Area))
            {
                return false;
            }

            string switchId = words[1];
            bool? visible = null;
            bool? solid = null;
            string? material = null;
            for (int i = 2; i < words.Count; i++)
            {
                string tok = words[i].ToLowerInvariant();
                switch (tok)
                {
                    case "show": visible = true; break;
                    case "hide": visible = false; break;
                    case "solid": solid = true; break;
                    case "ethereal": solid = false; break;
                    case "material":
                        if (i + 1 >= words.Count) return false;
                        material = words[++i];
                        break;
                    default:
                        return false;
                }
            }

            parsed = (switchId, visible, solid, material);
            return true;
        }

        public override void Run(DomainContext context, (string SwitchId, bool? Visible, bool? Solid, string? Material) input)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (!SetSwitch(campaign.Runner, campaign.Campaign.Area, input.SwitchId, input.Visible, input.Solid, input.Material, campaign.FactSink))
            {
                context.Emit(new RefusedFact($"No place_mesh switch named '{input.SwitchId}' in this area."));
            }
        }
    }

    private sealed class PlaceLightCommand : Command<(string LightId, string Action)>
    {
        public override string Verb => "light";

        public override IReadOnlyList<string> Syntax => ["light <id> [on|off|toggle]"];

        public override string Description => "Turn one of the area's lamps on, off, or toggle it.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string LightId, string Action) parsed)
        {
            parsed = default;
            if (words.Count is < 2 or > 3 || !string.Equals(words[0], "light", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            string action = words.Count == 3 ? words[2].ToLowerInvariant() : "toggle";
            if (action is not ("on" or "off" or "toggle"))
            {
                return false;
            }

            // Bare `light <target>` falls through to Systemic.InteractionEngine / AreaObjects
            // whenever <target> does not match a declared place_mesh / area light ID (#11980). So does
            // `light <target> on` in an area without a place_mesh.
            if ((words.Count == 2 || !HasPlaceMesh(campaign.Campaign.Area)) && !HasNamedLight(campaign.Runner, campaign.Campaign.Area, words[1]))
            {
                return false;
            }

            parsed = (words[1], action);
            return true;
        }

        public override void Run(DomainContext context, (string LightId, string Action) input)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (!SetLight(campaign.Runner, campaign.Campaign.Area, input.LightId, input.Action, campaign.FactSink))
            {
                context.Emit(new RefusedFact($"No place_mesh light named '{input.LightId}' in this area."));
            }
        }
    }

    private static System.Text.Json.Nodes.JsonNode? ProjectPlaceMesh(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = campaign.Campaign.Area;
        if (!HasPlaceMesh(area))
        {
            return null;
        }

        CompiledPlaceMesh mesh = campaign.Runner.Continuous.PlaceMeshOf(area);
        PlaceMeshState? state = Find(campaign.Campaign.Domains);
        PlaceMeshAreaState? areaState = state is not null && state.Areas.TryGetValue(area.QualifiedId, out PlaceMeshAreaState? found) ? found : null;

        System.Text.Json.Nodes.JsonArray doors = [];
        foreach (PlaceDoorDef def in mesh.Doors.Values.OrderBy(d => d.Id, StringComparer.Ordinal))
        {
            bool open = areaState is not null && areaState.Doors.TryGetValue(def.Id, out PlaceDoorState? live) ? live.TargetOpen : def.StartsOpen;
            double progress = areaState is not null && areaState.Doors.TryGetValue(def.Id, out PlaceDoorState? liveP) ? liveP.Progress : (def.StartsOpen ? 1.0 : 0.0);
            doors.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = def.Id,
                ["open"] = open,
                ["progress"] = Math.Round(progress, 4),
            });
        }

        System.Text.Json.Nodes.JsonArray switches = [];
        foreach (PlaceSwitchDef def in mesh.Switches.Values.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            PlaceSwitchState? live = areaState is not null && areaState.Switches.TryGetValue(def.Id, out PlaceSwitchState? sw) ? sw : null;
            bool visible = !(live?.Hidden ?? def.StartsHidden);
            bool solid = !(live?.Ethereal ?? def.StartsEthereal);
            switches.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = def.Id,
                ["visible"] = visible,
                ["solid"] = solid,
                ["material"] = live?.Material ?? def.InitialMaterial,
            });
        }

        System.Text.Json.Nodes.JsonArray lights = [];
        int activeLightsCount = 0;
        foreach (AreaLightSnapshot l in InspectLights(campaign.Runner, area))
        {
            if (l.On)
            {
                activeLightsCount++;
            }

            lights.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = l.Id,
                ["on"] = l.On,
            });
        }

        System.Text.Json.Nodes.JsonArray triggers = [];
        foreach (PlaceTriggerDef t in mesh.Triggers)
        {
            triggers.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = t.Id,
                ["kind"] = t.Kind,
                ["once"] = t.Once,
            });
        }

        return new System.Text.Json.Nodes.JsonObject
        {
            ["area"] = area.QualifiedId,
            ["name"] = area.Name,
            ["parts_count"] = mesh.Parts.Count,
            ["triggers_count"] = mesh.Triggers.Count,
            ["active_lights_count"] = activeLightsCount,
            ["doors"] = doors,
            ["switches"] = switches,
            ["lights"] = lights,
            ["triggers"] = triggers,
        };
    }

    private sealed class PlaceInspectCommand : Command<bool>
    {
        public override string Verb => "place";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["place"];

        public override string Description => "Report doors, switches, lights, and trigger volumes in the current place_mesh area.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool parsed)
        {
            parsed = true;
            if (words.Count != 1 || !string.Equals(words[0], "place", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            return HasPlaceMesh(campaign.Campaign.Area);
        }

        public override void Run(DomainContext context, bool input)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            Definition area = campaign.Campaign.Area;
            CompiledPlaceMesh mesh = campaign.Runner.Continuous.PlaceMeshOf(area);
            List<AreaLightSnapshot> allLights = InspectLights(campaign.Runner, area);
            int activeLightsCount = allLights.Count(l => l.On);
            context.Emit(new TextFact(
                $"{area.Name}: {mesh.Parts.Count} parts, {mesh.Doors.Count} doors, {mesh.Switches.Count} switches, {activeLightsCount}/{allLights.Count} lights active, {mesh.Triggers.Count} triggers."));
        }
    }
}
