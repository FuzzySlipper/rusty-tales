using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Grids;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The read-only <c>world.*</c> script queries over the owners that already answer them:
/// a cell's traits, edges, ground and light (<see cref="AreaGrid"/>, the spatial world,
/// <see cref="BoardObjects"/>, the actors), a deterministic path (<see cref="GridSearch"/>),
/// a sight line and line of sight (<see cref="ISpatialWorld.Trace"/> and
/// <see cref="ISpatialWorld.InSight"/>), and what is near a point (objects, actors,
/// tactical bodies, doors and lights). Nothing here keeps its own spatial state.
/// </summary>
internal static class WorldScriptQueries
{
    private const string Namespace = "world";

    private static readonly ScriptListType PointType = new(ScriptPrimitiveType.Number);

    private static readonly ScriptPrimitiveType OptionalText = new(ScriptPrimitive.String, Nullable: true);

    private static readonly ScriptPrimitiveType OptionalBoolean = new(ScriptPrimitive.Boolean, Nullable: true);

    private static readonly ScriptPrimitiveType OptionalNumber = new(ScriptPrimitive.Number, Nullable: true);

    public static ScriptRecord EdgeInfo { get; } = new(
        "WorldEdge",
        "One side of a grid cell.",
        [
            new("kind", ExprType.Text, "The edge as the map has it now: open, wall, door, secret, illusory or one_way_<facing> (found secrets and opened doors applied)."),
            new("locked", ExprType.Boolean, "True for a door that is locked and not yet opened."),
            new("crossable", ExprType.Boolean, "True when an actor or body may cross it now from this cell: open, or a door that is open or unlocked, and not against a one-way cell on either side."),
        ]);

    public static ScriptRecord EdgesInfo { get; } = new(
        "WorldEdges",
        "The four sides of a grid cell.",
        [
            ScriptField.RecordOf("north", EdgeInfo, "The north side."),
            ScriptField.RecordOf("east", EdgeInfo, "The east side."),
            ScriptField.RecordOf("south", EdgeInfo, "The south side."),
            ScriptField.RecordOf("west", EdgeInfo, "The west side."),
        ]);

    public static ScriptRecord CellInfo { get; } = new(
        "WorldCell",
        "One grid cell of an area as it is now.",
        [
            new("area", ExprType.Text, "The area's qualified ID."),
            new("x", ExprType.Number, "Cell X (east)."),
            new("y", ExprType.Number, "Cell Y (south)."),
            new("passable", ExprType.Boolean, "True when the cell's ground can be stood on (a tilemap tile may refuse); occupants are reported apart."),
            new("blocks_sight", ExprType.Boolean, "True when the cell blocks line of sight through it."),
            new("label", ExprType.Text, "The cell's tile or terrain label, or null.", Nullable: true),
            ScriptField.RecordOf("edges", EdgesInfo, "The cell's four sides."),
            new("ground", ExprType.Number, "Ground height under the cell's centre in the spatial world's units (0 on flat ground)."),
            new("light", ExprType.Number, "Illumination in [0, 1] at the cell's centre, or null for a cell outside the party's area.", Nullable: true),
            new("party", ExprType.Boolean, "True when the party stands on the cell."),
            new("object", ExprType.Text, "The board object on the cell (the blocking one first), or null.", Nullable: true),
            new("object_blocks", ExprType.Boolean, "True when a blocking board object covers the cell."),
            new("character", ExprType.Text, "The ID of whoever stands on the cell by themselves (a character, or a party that travels together), or null.", Nullable: true),
        ]);

    public static ScriptRecord PathInfo { get; } = new(
        "WorldPath",
        "The cheapest path between two cells.",
        [
            new("cost", ExprType.Number, "Total movement cost (one per ordinary step)."),
            ScriptField.RecordOf("steps", FormationHooks.Point, "The cells stepped into, in order: not the start, the goal last.", list: true),
        ]);

    public static ScriptRecord RayInfo { get; } = new(
        "WorldRay",
        "What a straight line from one point toward another passes.",
        [
            new("blocked", ExprType.Boolean, "True when something that blocks sight stopped the line before the end."),
            ScriptField.RecordOf("points", TacticsHooks.Point3D, "The points the line passes in order (a grid's cells, not the start; the end when reached).", list: true),
        ]);

    public static ScriptRecord ThingInfo { get; } = new(
        "WorldThing",
        "Something near a point.",
        [
            new("kind", ExprType.Text, "Target kind: object, actor, body, character, item, door, light, or a domain-registered target kind."),
            new("id", ExprType.Text, "Its ID: a board object, actor, tactical body ID, character ID, a map door's edge key (\"x,y,facing\"), a continuous door's ID, a light ID, or a registered target ID."),
            new("name", ExprType.Text, "Display name."),
            new("place", ExprType.Text, "Canonical opaque EntityPlace handle when addressable by systemic/item operations, or null.", Nullable: true),
            new("x", ExprType.Number, "X (a cell on a grid, world units in a continuous area)."),
            new("y", ExprType.Number, "Y."),
            new("z", ExprType.Number, "Height: its own in a continuous area; on a grid, the asked point's."),
            new("distance", ExprType.Number, "Distance used for radius admission and ordering (bounds surface gap in continuous 3D areas, straight-line distance on grids), rounded to 3 places."),
            new("anchor_distance", ExprType.Number, "Straight-line Euclidean distance from the asked point to the target's anchor position (x, y, z), rounded to 3 places."),
            new("visible", ExprType.Boolean, "True when it is in line of sight from the asked point."),
        ]);

    public static ScriptRecord AirInfo { get; } = new(
        "WorldAir",
        "The air at a point.",
        [
            new("smoke", ExprType.Number, "Grams of smoke in a cubic metre: in 0.1 a wall is seen 3 units off, in 1 nothing is."),
            new("warmth", ExprType.Number, "How much warmer it is than the air outside, in kelvin."),
        ]);

    public static ScriptRecord WaterInfo { get; } = new(
        "WorldWater",
        "The water at a point.",
        [
            new("depth", ExprType.Number, "How deep the point lies under the surface, 0 where it is dry. Ask just over a floor for how deep the water stands on it."),
            ScriptField.RecordOf("flow", TacticsHooks.Point3D, "The current there, in world units a second."),
        ]);

    public static ScriptRecord FireInfo { get; } = new(
        "WorldFire",
        "The fire at a point.",
        [
            new("burning", ExprType.Boolean, "Whether something burns right there."),
            new("heat", ExprType.Number, "Kilowatts a square metre it gives whoever stands there: 1 is a hot sun, 2.5 is borne for half a minute, 20 is in the flames."),
        ]);

    public static ScriptRecord FlowHearthInfo { get; } = new(
        "WorldFlowHearth",
        "One active burning hearth in an area's flows.",
        [
            new("x", ExprType.Number, "World X coordinate (east)."),
            new("y", ExprType.Number, "World Y coordinate (south)."),
            new("z", ExprType.Number, "World Z coordinate (up)."),
            new("kw", ExprType.Number, "Total fire power of this hearth in kilowatts."),
        ]);

    public static ScriptRecord FlowsSummaryInfo { get; } = new(
        "WorldFlowsSummary",
        "Area-wide summary of active fire, smoke, and water in an area's flows.",
        [
            new("burning_voxels", ExprType.Number, "Count of actively burning voxels and columns."),
            new("burning_kw", ExprType.Number, "Total fire power across the area in kilowatts."),
            new("smoke_grams", ExprType.Number, "Total smoke currently in the area's air in grams."),
            new("water_m3", ExprType.Number, "Total standing and flowing water volume in cubic metres."),
            new("water_moving_cells", ExprType.Number, "Number of water cells currently moving."),
            ScriptField.RecordOf("hearths", FlowHearthInfo, "Active burning hearth centroids and power.", list: true),
        ]);

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "air_at",
            "Returns the smoke and warmth at a point [x, y, z] of an area with \"flows\", which the game moves through its rooms, doors and holes. Clear air at 0 everywhere else, and in play without a screen. area defaults to the party's.",
            "if (world.air_at([12.5, 8.5, 1.5]).smoke > 0.2) say(\"You can hardly see your hand.\");",
            [new("pos", PointType), new("area", OptionalText)],
            ScriptField.RecordOf("air", AirInfo, "The air there."),
            (context, args) => AirAt(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "water_at",
            "Returns the water at a point [x, y, z] of an area with \"flows\": how deep the point is under it and its current. Dry everywhere else, and in play without a screen. area defaults to the party's.",
            "if (world.water_at([4.5, 3.5, 0.1]).depth > 0.5) say(\"The low room is flooded.\");",
            [new("pos", PointType), new("area", OptionalText)],
            ScriptField.RecordOf("water", WaterInfo, "The water there."),
            (context, args) => WaterAt(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "fire_at",
            "Returns the fire at a point [x, y, z] of an area with \"flows\": whether something burns there and the heat of all that burns in sight of it. No fire everywhere else, and in play without a screen. area defaults to the party's.",
            "if (world.fire_at([12.5, 8.5, 1.2]).heat > 2.5) say(\"It is too hot to stay here.\");",
            [new("pos", PointType), new("area", OptionalText)],
            ScriptField.RecordOf("fire", FireInfo, "The fire there."),
            (context, args) => FireAt(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "flows_summary",
            "Returns an authoritative area-wide summary of active fire, smoke, and water (burning_voxels, burning_kw, smoke_grams, water_m3, water_moving_cells, hearths) for an area with \"flows\". Returns zeroes and an empty hearths list everywhere else and in headless play. area defaults to the party's.",
            "const s = world.flows_summary(); if (s.burning_voxels === 0) say(\"Fire knocked down!\");",
            [new("area", OptionalText)],
            ScriptField.RecordOf("summary", FlowsSummaryInfo, "The area-wide flow summary."),
            (context, args) => FlowsSummaryOf(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "breath",
            "Returns the seconds of air left to someone in the party's area: all of flows.wading.drowns.after while their head is out of the water, 0 when they drown. Null where nobody drowns, and for someone who isn't there. who is \"party\", a body's ID in the area's tactics or a character's ID.",
            "const air = world.breath(\"party\"); if (air !== null && air < 5) say(\"Your lungs burn.\");",
            [new("who", ScriptPrimitiveType.String)],
            new ScriptField("seconds", ExprType.Number, "The seconds of air left, or null.", Nullable: true),
            (context, args) => Flows.Drowning.Left(CampaignContext.Of(context), args[0].GetString()!) is decimal left ? ScriptArg.Of(left) : ScriptArg.Null));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "seen_through",
            "Returns the share of light, 0 to 1, that smoke lets through between two points. Walls are not looked at: world.in_sight does both, by the area's sight_threshold. area defaults to the party's.",
            "const clear = world.seen_through([2.5, 2.5, 1.5], [9.5, 2.5, 1.5]);",
            [new("a", PointType), new("b", PointType), new("area", OptionalText)],
            new ScriptField("seen", ExprType.Number, "1 in clear air, 0 in the thickest smoke."),
            (context, args) => SeenThrough(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "cell",
            "Returns one grid cell as it is now (passability, sight, tile label, the four edges with locks, ground height, light, and who stands on it), or null outside the area's map. area defaults to the party's area.",
            "const c = world.cell(3, 4); if (c && c.edges.north.crossable) say(\"the way north is open\");",
            [
                new("x", ScriptPrimitiveType.Number),
                new("y", ScriptPrimitiveType.Number),
                new("area", OptionalText),
            ],
            ScriptField.RecordOf("cell", CellInfo, "The cell, or null.", nullable: true),
            (context, args) => Cell(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "path",
            "Returns the cheapest deterministic path from one cell to another over the area's edges, doors actors may cross and tile passability, or null when there is none. opts: area (default the party's), avoid_occupied (default true: cells with a blocking object or an actor, except the goal, are avoided), max_cost.",
            "const p = world.path([1, 1], [5, 3], { avoid_occupied: false }); if (p) say(`${p.steps.length} steps`);",
            [
                new("from", PointType),
                new("to", PointType),
                new("opts", new ScriptRecordType(
                [
                    new("area", OptionalText),
                    new("avoid_occupied", OptionalBoolean),
                    new("max_cost", OptionalNumber),
                ], Nullable: true)),
            ],
            ScriptField.RecordOf("path", PathInfo, "The path, or null.", nullable: true),
            (context, args) => Path(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "raycast",
            "Traces a straight line from one point toward another through the spatial world (grid cells, or a continuous world's own units) and returns the points it passes up to whatever blocks sight. Points are [x, y] or [x, y, z]; area defaults to the party's.",
            "const ray = world.raycast([1, 1], [6, 1]); if (ray.blocked) say(`stopped after ${ray.points.length}`);",
            [
                new("from", PointType),
                new("to", PointType),
                new("area", OptionalText),
            ],
            ScriptField.RecordOf("ray", RayInfo, "The sight line."),
            (context, args) => Raycast(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "in_sight",
            "Whether point b can be seen from point a through the spatial world: nothing that blocks sight lies between them, thick smoke included. Points are [x, y] or [x, y, z]; area defaults to the party's.",
            "if (world.in_sight([1, 1], [4, 1])) say(\"seen\");",
            [
                new("a", PointType),
                new("b", PointType),
                new("area", OptionalText),
            ],
            new ScriptField("seen", ExprType.Boolean, "True when b is in sight of a."),
            (context, args) => InSight(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "nearby",
            "Lists live spatial targets from registered domain providers (objects, characters, tactical bodies, custom domain targets), doors and lights (where they are now) within radius of a point (using 3D target bounds distance in continuous areas and straight-line distance on grids), sorted by (distance, kind, id). filter: kinds (object, character, body, door, light, item or a custom domain kind; without it, all but item and the party), in_sight (only those in line of sight), area (default the party's).",
            "for (const t of world.nearby([2, 2], 3, { kinds: [\"object\", \"character\"], in_sight: true })) say(`${t.kind} ${t.id} at ${t.distance}`);",
            [
                new("pos", PointType),
                new("radius", ScriptPrimitiveType.Number),
                new("filter", new ScriptRecordType(
                [
                    new("kinds", new ScriptListType(ScriptPrimitiveType.String, Nullable: true)),
                    new("in_sight", OptionalBoolean),
                    new("area", OptionalText),
                ], Nullable: true)),
            ],
            ScriptField.RecordOf("things", ThingInfo, "What is near, nearest first.", list: true),
            (context, args) => Nearby(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "witnesses",
            "Returns the IDs of everyone who can perceive a place now: townsfolk, creatures and the party's members alike, unless they are down. Each one's own awareness_radius (8 cells when its behavior doesn't say) and radius bound how far, in steps on a grid and straight in a continuous area; in_sight: false leaves out line of sight. The place is { x, y }, with area (default the party's) and z when it needs them, so a character's position will do.",
            "const saw = world.witnesses(character(\"camp.town.smith\").position, { radius: 6 });",
            [
                new("place", new ScriptRecordType(
                [
                    new("area", OptionalText),
                    new("x", ScriptPrimitiveType.Number),
                    new("y", ScriptPrimitiveType.Number),
                    new("z", OptionalNumber),
                    new("facing", OptionalText),
                ])),
                new("filter", new ScriptRecordType([new("radius", OptionalNumber), new("in_sight", OptionalBoolean)], Nullable: true)),
            ],
            new ScriptField("ids", ExprType.Text, "Character IDs, in order.", List: true),
            (context, args) => WitnessesOf(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "area_presentation",
            "Returns an area's current effective presentation (wall_set, wall_style, view_2d_sheet, view_2d_fallback, view_2d_fallback_frame, map_area, and wall_slots), combining authored defaults with any saved set_area_presentation override. area defaults to the party's current area.",
            "const pres = world.area_presentation(); if (pres.view_2d_sheet) say(pres.view_2d_sheet);",
            [new("area", OptionalText)],
            ScriptField.RecordOf("presentation", AreaPresentationInfo, "The effective presentation state for the area."),
            (context, args) => AreaPresentationOf(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptNamespaceQuery(new ScriptNamespaceQuery(
            Namespace,
            "lighting",
            "Returns an area's current effective lighting and atmosphere (ambient, tint, saved set_atmosphere tint/ambient overrides, sky colors, effective light radius, torch state, and line-of-sight flag). area defaults to the party's current area.",
            "const light = world.lighting(); if (light.tint) say(`tint=${light.tint} ambient=${light.ambient}`);",
            [new("area", OptionalText)],
            ScriptField.RecordOf("lighting", LightingInfo, "The effective lighting and atmosphere state for the area."),
            (context, args) => LightingOf(CampaignContext.Of(context), args),
            OptionalCount: 1));
    }

    public static ScriptRecord LightingInfo { get; } = new(
        "WorldLighting",
        "An area's effective lighting and atmosphere (authored defaults overlaid with saved set_atmosphere and active set_lighting overrides).",
        [
            new("area", ExprType.Text, "The area's qualified ID."),
            new("has_lighting", ExprType.Boolean, "True when authored lighting, an atmosphere/lighting override, or a vision effect is active."),
            new("ambient", ExprType.Number, "Effective ambient illumination in [0, 1]."),
            new("tint", ExprType.Text, "Effective hex color tint (for example \"#2a3058\"), or null when untinted.", Nullable: true),
            new("atmosphere_ambient", ExprType.Number, "Saved per-area set_atmosphere ambient override in [0, 1], or null.", Nullable: true),
            new("atmosphere_tint", ExprType.Text, "Saved per-area set_atmosphere hex color tint override, or null.", Nullable: true),
            new("sky_color", ExprType.Text, "Effective sky zenith hex color, or null when the area has no sky.", Nullable: true),
            new("sky_horizon", ExprType.Text, "Effective sky horizon hex color, or null.", Nullable: true),
            new("effective_radius", ExprType.Number, "Effective party light radius in cells (0 when unbounded or unlit)."),
            new("has_torch", ExprType.Boolean, "True when the party carries an active light source or lit condition."),
            new("line_of_sight", ExprType.Boolean, "True when line-of-sight lighting is active in the area."),
        ]);

    private static ScriptArg LightingOf(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[0], "world.lighting");
        AreaLighting lighting = campaign.Runner.Lighting.EvaluateLighting(area);
        AreaSky sky = campaign.Runner.Lighting.EvaluateSky(area);
        AtmosphereOverride? atmo = campaign.Campaign.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId);
        return ScriptArg.Record(
            ("area", ScriptArg.Of(area.QualifiedId)),
            ("has_lighting", ScriptArg.Of(lighting.HasLighting)),
            ("ambient", ScriptArg.Of(Math.Round((decimal)lighting.Ambient, 4))),
            ("tint", lighting.Tint is null ? ScriptArg.Null : ScriptArg.Of(lighting.Tint)),
            ("atmosphere_ambient", atmo?.Ambient is float a ? ScriptArg.Of(Math.Round((decimal)a, 4)) : ScriptArg.Null),
            ("atmosphere_tint", atmo?.Tint is null ? ScriptArg.Null : ScriptArg.Of(atmo.Tint)),
            ("sky_color", sky.HasSky && sky.Color is not null ? ScriptArg.Of(sky.Color) : ScriptArg.Null),
            ("sky_horizon", sky.HasSky && sky.Horizon is not null ? ScriptArg.Of(sky.Horizon) : ScriptArg.Null),
            ("effective_radius", ScriptArg.Of(lighting.EffectiveRadius)),
            ("has_torch", ScriptArg.Of(lighting.HasTorch)),
            ("line_of_sight", ScriptArg.Of(lighting.LineOfSight)));
    }

    public static ScriptRecord AreaPresentationInfo { get; } = new(
        "WorldAreaPresentation",
        "An area's effective presentation (authored defaults overlaid with any runtime set_area_presentation override).",
        [
            new("area", ExprType.Text, "The area's qualified ID."),
            new("wall_set", ExprType.Text, "Effective wall_set asset ID, or null.", Nullable: true),
            new("wall_style", ExprType.Text, "Runtime wall_style override (\"slab\" or \"sprite_quads\"), or null when using authored style.", Nullable: true),
            new("view_2d_sheet", ExprType.Text, "Effective view_2d sheet asset ID, or null.", Nullable: true),
            new("view_2d_fallback", ExprType.Text, "Effective view_2d fallback picture asset ID, or null.", Nullable: true),
            new("view_2d_fallback_frame", ExprType.Number, "Effective view_2d fallback frame index, or null.", Nullable: true),
            new("map_area", ExprType.Text, "Swapped presentation map area ID, or null when using the area's own map.", Nullable: true),
            new("wall_slots", ExprType.Text, "Runtime wall_slots overrides mapping slot keys to replacement region names.", Map: true),
            new("overridden", ExprType.Boolean, "True when the area currently has a saved runtime presentation override."),
        ]);

    private static ScriptArg AreaPresentationOf(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[0], "world.area_presentation");
        AreaPresentationOverride? ov = AreaPresentation.OverrideOf(campaign.Campaign, area);
        Definition? wallSet = AreaPresentation.EffectiveWallSet(campaign.Rules, campaign.Campaign, area);
        Definition provider = ov?.MapAreaId is string mId
            && campaign.Rules.Find(DefinitionTypes.Area, mId, out _) is Definition mArea
            && mArea.Json.TryGetProperty("view_2d", out _)
                ? mArea
                : area;
        string? sheetId = ov?.View2dSheetId
            ?? (provider.Json.TryGetProperty("view_2d", out _) ? campaign.Rules.TryReference(provider, "$.view_2d.sheet")?.QualifiedId : null);
        string? fallbackId = ov?.View2dFallbackId
            ?? (provider.Json.TryGetProperty("view_2d", out _) ? campaign.Rules.TryReference(provider, "$.view_2d.fallback")?.QualifiedId : null);
        int? fallbackFrame = ov?.View2dFallbackFrame
            ?? (provider.Json.TryGetProperty("view_2d", out JsonElement v2d)
                && v2d.ValueKind == JsonValueKind.Object
                && v2d.TryGetProperty("fallback_frame", out JsonElement ff)
                && ff.ValueKind == JsonValueKind.Number
                    ? ff.GetInt32()
                    : null);
        Dictionary<string, Value> wallSlots = ov?.WallSlots is { Count: > 0 }
            ? ov.WallSlots.ToDictionary(kv => kv.Key, kv => Value.Of(kv.Value), StringComparer.Ordinal)
            : new Dictionary<string, Value>(StringComparer.Ordinal);
        return ScriptArg.Record(
            ("area", ScriptArg.Of(area.QualifiedId)),
            ("wall_set", wallSet is null ? ScriptArg.Null : ScriptArg.Of(wallSet.QualifiedId)),
            ("wall_style", ov?.WallStyle is null ? ScriptArg.Null : ScriptArg.Of(ov.WallStyle)),
            ("view_2d_sheet", sheetId is null ? ScriptArg.Null : ScriptArg.Of(sheetId)),
            ("view_2d_fallback", fallbackId is null ? ScriptArg.Null : ScriptArg.Of(fallbackId)),
            ("view_2d_fallback_frame", fallbackFrame is int f ? ScriptArg.Of(f) : ScriptArg.Null),
            ("map_area", ov?.MapAreaId is null ? ScriptArg.Null : ScriptArg.Of(ov.MapAreaId)),
            ("wall_slots", ScriptArg.Map(wallSlots)),
            ("overridden", ScriptArg.Of(ov is not null && !ov.IsEmpty)));
    }

    private static ScriptArg WitnessesOf(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, Field(args[0], "area"), "world.witnesses");
        double x = Field(args[0], "x").GetDouble();
        double y = Field(args[0], "y").GetDouble();
        WorldPoint place = Field(args[0], "z") is { ValueKind: JsonValueKind.Number } z
            ? new WorldPoint(area.QualifiedId, x, y, z.GetDouble())
            : new WorldPoint(area.QualifiedId, x, y, campaign.Runner.World.Ground(new WorldPoint(area.QualifiedId, x, y)));
        double radius = Field(args[1], "radius") is { ValueKind: JsonValueKind.Number } most ? most.GetDouble() : double.PositiveInfinity;
        bool sight = Field(args[1], "in_sight").ValueKind != JsonValueKind.False;
        return ScriptArg.List(Witnesses.Of(campaign, area, place, radius, sight).Select(who => who.Id));
    }

    private static ScriptArg Cell(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[2], "world.cell");
        int x = Whole(args[0], "world.cell's x");
        int y = Whole(args[1], "world.cell's y");
        CampaignRunner runner = campaign.Runner;
        AreaMap map = runner.Grid.Map(area);
        if (!map.Contains(x, y))
        {
            return ScriptArg.Null;
        }

        AreaGrid grid = new(runner, area);
        CellTraits traits = grid.TraitsAt(new GridCell(x, y));
        string? label = null;
        bool passable = traits.Passable;
        if (runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            // The blocking tile names an impassable cell; otherwise the top tile does, as inspect reports it.
            passable = runner.Grid.IsTilemapCellPassable(area, tilemap, x, y, out TileGlyph? blocker) && passable;
            label = blocker?.Name ?? runner.Lighting.TopTileGlyphAt(area, tilemap, x, y)?.Name;
        }

        label ??= traits.Label;
        BoardObject? obj = runner.Board.At(area, x, y);
        ActiveActor? actor = runner.Actors.At(area, x, y).FirstOrDefault();
        bool here = campaign.Campaign.Area == area;
        double? light = here ? TacticsScriptQueries.ComputeLightAt(campaign, x + 0.5, y + 0.5) : null;
        return ScriptArg.Record(
            ("area", ScriptArg.Of(area.QualifiedId)),
            ("x", ScriptArg.Of(x)),
            ("y", ScriptArg.Of(y)),
            ("passable", ScriptArg.Of(passable)),
            ("blocks_sight", ScriptArg.Of(traits.BlocksSight)),
            ("label", label is null ? ScriptArg.Null : ScriptArg.Of(label)),
            ("edges", ScriptArg.Record(
                ("north", Edge(runner, grid, map, x, y, Facing.North)),
                ("east", Edge(runner, grid, map, x, y, Facing.East)),
                ("south", Edge(runner, grid, map, x, y, Facing.South)),
                ("west", Edge(runner, grid, map, x, y, Facing.West)))),
            ("ground", ScriptArg.Of(Round(runner.World.Ground(GridWorld.Point(area, x, y))))),
            ("light", light is double level ? ScriptArg.Of(Round(level)) : ScriptArg.Null),
            ("party", ScriptArg.Of(here && campaign.Campaign.Party.Count > 0 && campaign.Campaign.X == x && campaign.Campaign.Y == y)),
            ("object", obj is null ? ScriptArg.Null : ScriptArg.Of(obj.Id)),
            ("object_blocks", ScriptArg.Of(obj?.Blocking == true)),
            ("character", actor is null ? ScriptArg.Null : ScriptArg.Of(actor.Id)));
    }

    private static ScriptArg Edge(CampaignRunner runner, AreaGrid grid, AreaMap map, int x, int y, Facing facing)
    {
        Edge raw = runner.Grid.EdgeFor(grid.Area, map, x, y, facing);
        bool locked = AreaMap.EffectiveEdge(raw, facing) == Campaigns.Edge.Door && grid.IsDoorLocked(x, y, facing);
        return ScriptArg.Record(
            ("kind", ScriptArg.Of(EdgeNames.Name(raw))),
            ("locked", ScriptArg.Of(locked)),
            ("crossable", ScriptArg.Of(grid.CanCross(x, y, facing))));
    }

    private static ScriptArg Path(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        JsonElement opts = args[2];
        Definition area = AreaOf(campaign, Field(opts, "area"), "world.path");
        GridCell from = CellOf(args[0], "world.path's from");
        GridCell to = CellOf(args[1], "world.path's to");
        bool avoidOccupied = Field(opts, "avoid_occupied").ValueKind != JsonValueKind.False;
        int budget = Field(opts, "max_cost") is { ValueKind: JsonValueKind.Number } maxCost
            ? (int)Math.Floor(Math.Clamp(maxCost.GetDouble(), 0, int.MaxValue))
            : int.MaxValue;

        CampaignRunner runner = campaign.Runner;
        AreaGrid grid = new(runner, area);
        if (!grid.Contains(from) || !grid.Contains(to))
        {
            return ScriptArg.Null;
        }

        // Impassable tiles stay blocked, the goal too; only occupants give way at the start and the goal.
        HashSet<GridCell> blocked = [];
        if (runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            for (int y = 0; y < grid.Height; y++)
            {
                for (int x = 0; x < grid.Width; x++)
                {
                    if (!runner.Grid.IsTilemapCellPassable(area, tilemap, x, y, out _))
                    {
                        blocked.Add(new GridCell(x, y));
                    }
                }
            }
        }

        if (avoidOccupied)
        {
            HashSet<GridCell> occupied = [];
            foreach ((int x, int y) in runner.Board.BlockingCells(area))
            {
                occupied.Add(new GridCell(x, y));
            }

            foreach (ActiveActor actor in runner.Actors.InArea(area).Where(actor => !actor.Passable))
            {
                occupied.Add(new GridCell(actor.X, actor.Y));
            }

            occupied.Remove(to);
            blocked.UnionWith(occupied);
        }

        Dictionary<GridCell, (int Cost, IReadOnlyList<GridCell> Path)> reachable = GridSearch.ReachableWithin(grid, from, budget, blocked);
        if (!reachable.TryGetValue(to, out (int Cost, IReadOnlyList<GridCell> Path) found))
        {
            return ScriptArg.Null;
        }

        return ScriptArg.Record(
            ("cost", ScriptArg.Of(found.Cost)),
            ("steps", ScriptArg.Records(found.Path.Select(cell => (IReadOnlyList<(string Name, ScriptArg Value)>)[("x", ScriptArg.Of(cell.X)), ("y", ScriptArg.Of(cell.Y))]))));
    }

    private static ScriptArg Raycast(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[2], "world.raycast");
        WorldPoint from = PointOf(area, args[0], "world.raycast's from");
        WorldPoint to = PointOf(area, args[1], "world.raycast's to");
        SightLine line = campaign.Runner.World.Trace(from, to);
        return ScriptArg.Record(
            ("blocked", ScriptArg.Of(line.Blocked)),
            ("points", ScriptArg.Records(line.Points.Select(point => (IReadOnlyList<(string Name, ScriptArg Value)>)
                [("x", ScriptArg.Of(Round(point.X))), ("y", ScriptArg.Of(Round(point.Y))), ("z", ScriptArg.Of(Round(point.Z)))]))));
    }

    private static ScriptArg InSight(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[2], "world.in_sight");
        WorldPoint a = PointOf(area, args[0], "world.in_sight's a");
        WorldPoint b = PointOf(area, args[1], "world.in_sight's b");
        return ScriptArg.Of(campaign.Runner.World.InSight(a, b));
    }

    private static ScriptArg AirAt(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[1], "world.air_at");
        AirAt air = Flows.FlowsDomain.In(campaign.Runner, area)?.Air(PointOf(area, args[0], "world.air_at's pos")) ?? default;
        return ScriptArg.Record(("smoke", ScriptArg.Of(Round(air.Smoke))), ("warmth", ScriptArg.Of(Round(air.Warmth))));
    }

    private static ScriptArg WaterAt(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[1], "world.water_at");
        WaterAt water = Flows.FlowsDomain.In(campaign.Runner, area)?.Water(PointOf(area, args[0], "world.water_at's pos")) ?? default;
        return ScriptArg.Record(
            ("depth", ScriptArg.Of(Round(water.Depth))),
            ("flow", ScriptArg.Record(("x", ScriptArg.Of(Round(water.FlowX))), ("y", ScriptArg.Of(Round(water.FlowY))), ("z", ScriptArg.Of(Round(water.FlowZ))))));
    }

    private static ScriptArg FireAt(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[1], "world.fire_at");
        FireAt fire = Flows.FlowsDomain.In(campaign.Runner, area)?.Fire(PointOf(area, args[0], "world.fire_at's pos")) ?? default;
        return ScriptArg.Record(("burning", ScriptArg.Of(fire.Burning)), ("heat", ScriptArg.Of(Round(fire.Heat))));
    }

    private static ScriptArg FlowsSummaryOf(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[0], "world.flows_summary");
        FlowSummary summary = Flows.FlowsDomain.In(campaign.Runner, area)?.Summary() ?? FlowSummary.Empty;
        return ScriptArg.Record(
            ("burning_voxels", ScriptArg.Of(summary.BurningVoxels)),
            ("burning_kw", ScriptArg.Of(Round(summary.BurningKilowatts))),
            ("smoke_grams", ScriptArg.Of(Round(summary.SmokeGrams))),
            ("water_m3", ScriptArg.Of(Round(summary.WaterCubicMetres))),
            ("water_moving_cells", ScriptArg.Of(summary.WaterMovingCells)),
            ("hearths", ScriptArg.Records(summary.Hearths.Select(h => (IReadOnlyList<(string Name, ScriptArg Value)>)
            [
                ("x", ScriptArg.Of(Round(h.X))),
                ("y", ScriptArg.Of(Round(h.Y))),
                ("z", ScriptArg.Of(Round(h.Z))),
                ("kw", ScriptArg.Of(Round(h.Kilowatts))),
            ]))));
    }

    private static ScriptArg SeenThrough(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        Definition area = AreaOf(campaign, args[2], "world.seen_through");
        WorldPoint a = PointOf(area, args[0], "world.seen_through's a");
        WorldPoint b = PointOf(area, args[1], "world.seen_through's b");
        return ScriptArg.Of(Round(Flows.FlowsDomain.In(campaign.Runner, area)?.SeenThrough(a, b) ?? 1));
    }

    private static ScriptArg Nearby(CampaignContext campaign, IReadOnlyList<JsonElement> args)
    {
        JsonElement filter = args[2];
        Definition area = AreaOf(campaign, Field(filter, "area"), "world.nearby");
        WorldPoint origin = PointOf(area, args[0], "world.nearby's pos");
        double radius = args[1].GetDouble();
        HashSet<string>? kinds = Field(filter, "kinds") is { ValueKind: JsonValueKind.Array } kindList
            ? kindList.EnumerateArray().Select(kind => kind.GetString()!).ToHashSet(StringComparer.Ordinal)
            : null;
        bool sightOnly = Field(filter, "in_sight").ValueKind == JsonValueKind.True;
        CampaignRunner runner = campaign.Runner;

        // A continuous area keeps every coordinate as it is, height included; a grid area's things stand on
        // the origin's level and are seen cell to cell.
        bool continuous = ContinuousAreaConfig.IsContinuous(area);
        List<(string Kind, string Id, string Name, string? Place, double X, double Y, double Z, WorldTarget? Target)> candidates = [];

        bool Wants(string kind) => kinds is null || kinds.Contains(kind);

        // Unasked, the party isn't something nearby, nor is what lies on the floor.
        bool WantsSpatialTarget(WorldTarget target) => kinds is not null
            ? kinds.Contains(target.Kind)
            : target.Kind != "item" && !campaign.Campaign.Party.Any(member => Conditions.EntityPlace.Character(member.Id).Key == target.Place);

        // Shared spatial lookup across every registered IWorldTargetProvider (objects, characters, tactical bodies,
        // continuous interactables, door surfaces, dropped pickups, and custom SDK targets like beacons).
        foreach (WorldTarget spatialTarget in runner.Rules.Domains.EnumerateSpatialTargets(campaign, area.QualifiedId))
        {
            if (spatialTarget.Concealed || spatialTarget.Position is not WorldPoint pt || !WantsSpatialTarget(spatialTarget))
            {
                continue;
            }

            double tz = continuous ? pt.Z : origin.Z;
            candidates.Add((spatialTarget.Kind, spatialTarget.LocalId ?? spatialTarget.Place, spatialTarget.Name, spatialTarget.Place, pt.X, pt.Y, tz, spatialTarget));
        }

        if (Wants("door") && !continuous && (area.Json.TryGetProperty("map", out _) || runner.Rules.AreaTilemaps.ContainsKey(area)))
        {
            // The grid owner's resolved edges: an ASCII map's doors, or a tilemap's synthesized door edges.
            AreaMap map = runner.Grid.Map(area);
            for (int y = 0; y < map.Height; y++)
            {
                for (int x = 0; x < map.Width; x++)
                {
                    foreach (Facing facing in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
                    {
                        AreaEdge edge = new(x, y, facing);
                        if (edge.Canonical != edge || runner.Grid.EdgeFor(area, map, x, y, facing) != Campaigns.Edge.Door)
                        {
                            continue;
                        }

                        candidates.Add(("door", edge.Key, "door", null, x, y, origin.Z, null));
                    }
                }
            }
        }

        if (Wants("light") && PlaceMeshDomain.Find(campaign.State) is not null)
        {
            // Authored and runtime lights where they are now (moved or spawned by script included).
            foreach (AreaLightSnapshot light in PlaceMeshDomain.InspectLights(runner, area))
            {
                candidates.Add(("light", light.Id, light.Id, null, light.X, light.Y, continuous ? light.Z : origin.Z, null));
            }
        }

        List<(double SortDistance, string Kind, string Id, IReadOnlyList<(string Name, ScriptArg Value)> Record)> found = [];
        SpatialVec3 originVec = new(origin.X, origin.Y, origin.Z);
        for (int row = 0; row < candidates.Count; row++)
        {
            (string kind, string id, string name, string? place, double x, double y, double z, WorldTarget? spatialTarget) = candidates[row];
            double dx = x - origin.X;
            double dy = y - origin.Y;
            double dz = z - origin.Z;
            double pointDistance = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            double admitDistance = continuous && spatialTarget is not null
                ? ContinuousSpatialTargeting.DistanceToTarget(originVec, spatialTarget)
                : pointDistance;
            if (admitDistance > radius + 1e-6)
            {
                continue;
            }

            double distance = Math.Round(admitDistance, 3);
            double anchorDistance = Math.Round(pointDistance, 3);
            WorldPoint target = continuous
                ? origin with { X = x, Y = y, Z = z }
                : SightPoint(origin, x, y);
            bool visible = continuous && spatialTarget is not null
                ? ContinuousSpatialTargeting.HasSight(runner, area, originVec, spatialTarget)
                : runner.World.InSight(origin, target);
            if (sightOnly && !visible)
            {
                continue;
            }

            found.Add((distance, kind, id,
            [
                ("kind", ScriptArg.Of(kind)),
                ("id", ScriptArg.Of(id)),
                ("name", ScriptArg.Of(name)),
                ("place", place is string p ? ScriptArg.Of(p) : ScriptArg.Null),
                ("x", ScriptArg.Of(Round(x))),
                ("y", ScriptArg.Of(Round(y))),
                ("z", ScriptArg.Of(Round(z))),
                ("distance", ScriptArg.Of((decimal)distance)),
                ("anchor_distance", ScriptArg.Of((decimal)anchorDistance)),
                ("visible", ScriptArg.Of(visible)),
            ]));
        }

        return ScriptArg.Records(found
            .OrderBy(entry => entry.SortDistance)
            .ThenBy(entry => entry.Kind, StringComparer.Ordinal)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .Select(entry => entry.Record));
    }

    /// <summary>On a grid, asked from a whole cell, sight is between cells, so a light between cells counts from the cell it lies in; otherwise the point is taken as it is.</summary>
    private static WorldPoint SightPoint(WorldPoint origin, double x, double y)
    {
        bool cells = origin.X == Math.Floor(origin.X) && origin.Y == Math.Floor(origin.Y);
        return cells ? origin with { X = Math.Floor(x), Y = Math.Floor(y) } : origin with { X = x, Y = y };
    }

    private static Definition AreaOf(CampaignContext campaign, JsonElement area, string call)
    {
        if (area.ValueKind != JsonValueKind.String)
        {
            return campaign.Campaign.Area;
        }

        string id = area.GetString()!;
        return campaign.Rules.Find(DefinitionTypes.Area, id, out _)
            ?? throw new ScriptValueException($"{call}: no area \"{id}\" is loaded; name it as \"module:id\"");
    }

    private static JsonElement Field(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out JsonElement value) ? value : ScriptSchema.NullElement;

    private static int Whole(JsonElement number, string what)
    {
        double value = number.GetDouble();
        if (value != Math.Floor(value) || value < int.MinValue || value > int.MaxValue)
        {
            throw new ScriptValueException($"{what} must be a whole cell number, but the script gave {value}");
        }

        return (int)value;
    }

    private static GridCell CellOf(JsonElement point, string what)
    {
        if (point.GetArrayLength() != 2)
        {
            throw new ScriptValueException($"{what} must be a cell [x, y], but the script gave {point.GetArrayLength()} numbers");
        }

        return new GridCell(Whole(point[0], what), Whole(point[1], what));
    }

    private static WorldPoint PointOf(Definition area, JsonElement point, string what)
    {
        int count = point.GetArrayLength();
        if (count is < 2 or > 3)
        {
            throw new ScriptValueException($"{what} must be a point [x, y] or [x, y, z], but the script gave {count} numbers");
        }

        return new WorldPoint(area.QualifiedId, point[0].GetDouble(), point[1].GetDouble(), count == 3 ? point[2].GetDouble() : 0);
    }

    private static decimal Round(double value) => (decimal)Math.Round(value, 4);
}
