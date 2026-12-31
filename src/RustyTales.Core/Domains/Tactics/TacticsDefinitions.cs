using RustyTales.Core.Characters;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>The tactics domain's definition types and field shapes.</summary>
public static class TacticsTypes
{
    private static readonly EnumKind FacingKind = new(["north", "east", "south", "west"]);

    private static readonly ListKind CellKind = new(new IntegerKind(), 2);

    private static readonly ListKind Vec3Kind = new(new NumberKind(), 3);

    private static readonly ObjectKind FactionMatrixEntryKind = new(
    [
        new("hostile_to", new ListKind(new TextKind()), false, "Factions this faction is hostile to on sight. It goes one way: for two factions to fight, each names the other."),
        new("allies", new ListKind(new TextKind()), false, "Factions this faction is friendly to; they answer proximity provocation when this faction is attacked."),
    ]);

    /// <summary>Schema for <c>tactics.companions</c> and <c>area.continuous.companions</c>.</summary>
    public static ObjectKind CompanionsFieldKind { get; } = new(
    [
        new("enabled", new BooleanKind(), false, "When true in continuous-3D areas, non-pointman party members spawn as physical 3D companion bodies backed by their real Character state."),
        new("default_behavior", new ReferenceKind(TacticsBehaviors.Type.Name), false, "Optional default tactical_behavior for companion bodies (defaults to built-in follow_party formation behavior)."),
        new("body", new ReferenceKind("body"), false, "Optional body definition for companion bodies (defaults to the area's party body)."),
        new("slots", new ListKind(new ListKind(new NumberKind(), 2)), false, "Optional [lateral, back] formation slot offsets in world units for companion bodies (defaults to [[-1.1, 1.4], [1.1, 1.4], [0, 2.3]])."),
    ]);

    private static readonly ObjectKind SpawnerFieldKind = new(
    [
        new("id", new TextKind(), true, "Unique spawner ID within this tactics area."),
        new("body", new ReferenceKind("body"), true, "Body definition for each spawned creature."),
        new("name", new TextKind(), false, "Optional display name override."),
        new("pos", Vec3Kind, true, "Center world position [x, y, z] in Tales coordinates."),
        new("radius", new NumberKind(), false, "Horizontal scatter radius around pos in world units (default 0)."),
        new("yaw", new NumberKind(), false, "Optional starting yaw in degrees."),
        new("min_count", new IntegerKind(), false, "Minimum bodies to spawn per generation (default 1)."),
        new("max_count", new IntegerKind(), false, "Maximum bodies to spawn per generation (default min_count)."),
        TacticsBehaviors.PlacementBehavior,
        TacticsMembers.PlacementMembers,
        TacticsMembers.PlacementOnDefeat,
        new("waypoints", new ListKind(new ListKind(new NumberKind())), false, "Optional continuous patrol waypoints [[x, y], ...] or [[x, y, z], ...] in Tales coordinates for bodies running do: \"patrol\"."),
        new("scene", new ReferenceKind("event"), false, "Optional scene run when the party interacts with (use / talk / click) a non-hostile spawned body (mutually exclusive with event)."),
        new("event", new ReferenceKind("event"), false, "Optional event run when the party interacts with (use / talk / click) a non-hostile spawned body (mutually exclusive with scene)."),
        new("label", new TextKind(), false, "Optional reticle action label when targeting this non-hostile body (defaults to \"Talk to <name>\")."),
        new("reach", new NumberKind(), false, "Optional interaction reach override in world units (> 0; defaults to continuous.reticle.reach)."),
        new("corpse_ttl_ms", new IntegerKind(), false, "Optional corpse lifetime override in ms for bodies from this spawner."),
    ]);

    public static DefinitionType SlotLayout { get; } = new(
        "slot_layout",
        "How bodies share one cell: named slots (sub-cell spots, in cell units from the centre, x east and y south, each from -0.5 to 0.5) and the groups of slots a body bigger than one slot takes. A body of size 1 takes one free slot; a body of size n takes a free group of exactly n slots (a body as big as the layout takes the whole cell). Bodies of different factions never share a cell. An area or campaign names its layout with cell_slots; without one, a cell holds one body.",
        [
            new("name", new TextKind(), true, "What the layout is called."),
            new("slots", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "The slot's name, unique in the layout."),
                new("x", new NumberKind(), true, "Its offset east of the cell's centre, in cells (-0.5 to 0.5)."),
                new("y", new NumberKind(), true, "Its offset south of the cell's centre, in cells (-0.5 to 0.5)."),
            ])), true, "The slots, in the order bodies are given them."),
            new("groups", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "The group's name."),
                new("slots", new ListKind(new TextKind()), true, "The slot IDs it covers."),
            ])), false, "Groups of slots a body of that many slots takes, in the order they are tried."),
        ],
        """{ "type": "slot_layout", "id": "quad", "name": "Four corners", "slots": [ { "id": "nw", "x": -0.25, "y": -0.25 }, { "id": "ne", "x": 0.25, "y": -0.25 }, { "id": "sw", "x": -0.25, "y": 0.25 }, { "id": "se", "x": 0.25, "y": 0.25 } ], "groups": [ { "id": "west", "slots": ["nw", "sw"] }, { "id": "east", "slots": ["ne", "se"] } ] }""");

    public static DefinitionType Body { get; } = new(
        "body",
        "How something moves in a tactical area: its size in cell slots, its faction and how long its motions take, in game milliseconds. A step commits when its time is up; until then the body stands where it started and holds its slots in the next cell.",
        [
            new("name", new TextKind(), true, "What the body is called in facts."),
            new("size", new IntegerKind(), false, "How many slots of a cell it takes (default 1)."),
            new("faction", new TextKind(), false, "Bodies of one faction may share a cell; others never do (default \"neutral\")."),
            new("step_ms", new IntegerKind(), true, "How long one step takes."),
            new("turn_ms", new IntegerKind(), false, "How long a quarter turn takes (default half of step_ms; 0 turns at once)."),
            new("dodge_ms", new IntegerKind(), false, "How long a dodge (a quick sidestep) takes; without it the body can't dodge."),
            new("move_speed", new NumberKind(), false, "Continuous 3D movement speed in world units per second (default 1000 / step_ms)."),
            new("flying", new BooleanKind(), false, "If true, uses 3D flying steering in continuous areas instead of ground navigation."),
            new("radius", new NumberKind(), false, "Body collision/hit radius in world units (default 0.5)."),
            new("height", new NumberKind(), false, "Body height in world units (default 1.8)."),
            new("weight", new NumberKind(), false, "Crowd local-avoidance yield weight (> 0; default 1.0). Higher values make lighter walkers yield more readily (e.g. heavy unit 3, light unit 0.5)."),
            new("room", new NumberKind(), false, "Preferred personal-space buffer in metres from other walkers where space permits (>= 0; default 0.25)."),
            new("narrows", new NumberKind(), false, "Fraction of radius kept when turning shoulders sideways in narrow presses (0..1; default 0.6 for humanoids, 1.0 for wide creatures that cannot turn sideways)."),
            new("acceleration", new NumberKind(), false, "Crowd movement acceleration/braking in world units per second squared (> 0; default 20.0)."),
            new("leaps", new BooleanKind(), false, "Whether this body takes grid-derived drops/jumps in crowd navigation (default false)."),
            new("corpse_ttl_ms", new IntegerKind(), false, "Optional corpse lifetime in ms when defeated (0 = instant spoils; overrides area default)."),
            new("corpse", new BooleanKind(), false, "Whether a defeated body lingers on its final death frame as a corpse (default true). Set false for destructible props/hazards that disappear once their death animation finishes."),
            new("ragdoll_on_death", new BooleanKind(), false, "When true on a rigged_glb or parahuman body, defeating it automatically transitions the figure into a physics ragdoll carrying the killing hit's impulse."),
            new("aggro_radius", new NumberKind(), false, "Optional world-unit radius within which attacking this body provokes nearby faction allies."),
            new("tags", new ListKind(new TextKind()), false, "Optional static material and interaction tags carried by this body (used for memberless tactical props and systemic bindings)."),
            TacticsActionTypes.BodyActions,
            TacticsTargeting.BodyBlocks,
            new("pain", new ObjectKind(
            [
                new("chance", new NumberKind(), true, "Probability from 0 to 1 that taking damage triggers a pain stagger."),
                new("interrupt", new BooleanKind(), false, "Whether a pain stagger interrupts the actor's active timed action when in an interruptible phase (default true)."),
                new("force_interrupt", new BooleanKind(), false, "When true, interrupts the actor's active timed action regardless of its interruptible phases (default false)."),
                new("condition", new ReferenceKind("condition"), false, "Optional condition applied to the struck creature on pain stagger (for example pained/stunned)."),
                new("duration_ms", new IntegerKind(), false, "Optional duration in game milliseconds before the pain condition expires."),
            ]), false, "Optional damage-triggered pain/stagger rule evaluated when a member of this body takes damage and survives."),
            new("on_damaged", new ReferenceKind("event"), false, "Optional event run when a member of this body takes damage and survives (with target naming this body)."),
            new("drop_pickups", new BooleanKind(), false, "In continuous 3D areas: when true and corpse_ttl_ms is 0, spawns defeated character loot items as walk-over ground pickups at the defeated body's world position."),
        ],
        """{ "type": "body", "id": "skeleton", "name": "Skeleton", "faction": "dead", "step_ms": 600, "turn_ms": 300 }""");

    public static DefinitionType Tactics { get; } = new(
        "tactics",
        "Turns an area with a real-time clock into a tactical area: the bodies in it, where each starts, and which the player moves. Its party body stands where the party stands and the movement verbs (forward, back, left, right, strafe, step, turn, dodge) drive it with timed moves; a single avatar is a party of one. Other bodies stand still, walk a route, or act on their own with a behavior; a body's members (characters) are what a hit lands on, and when all of them are down the body is defeated.",
        [
            new("area", new ReferenceKind("area"), true, "The area, which needs a real-time or stepped clock."),
            new("bodies", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "The body's ID in the area: commands and facts name it."),
                new("body", new ReferenceKind("body"), true, "How it moves."),
                new("name", new TextKind(), false, "Its name in facts, instead of the body's."),
                new("party", new BooleanKind(), false, "It is the party: it stands where the party stands, the plain movement verbs move it, and its steps are the party's. At most one."),
                new("control", new EnumKind(["player", "none"]), false, "Whether step, turn and dodge may name it (default player for the party body, none for others)."),
                new("at", CellKind, false, "Its starting cell [x, y]; every body but the party's has at or pos."),
                new("pos", Vec3Kind, false, "Optional continuous 3D starting world position [x, y, z] in Tales coordinates (X east, Y south, Z up)."),
                new("yaw", new NumberKind(), false, "Optional continuous starting clockwise yaw in degrees (0 = north, 90 = east)."),
                new("facing", FacingKind, false, "Its starting facing (default north)."),
                new("route", new ListKind(CellKind), false, "A loop of cells it walks when it isn't moving, starting with at; each cell is next to the one before, and the last next to the first. With a behavior, it walks it only while patrolling."),
                new("waypoints", new ListKind(new ListKind(new NumberKind())), false, "Optional continuous 3D patrol waypoints [[x, y], ...] or [[x, y, z], ...] in Tales world coordinates walked in a loop when running a do: \"patrol\" behavior."),
                new("scene", new ReferenceKind("event"), false, "Optional scene run when the party interacts with (use / talk / click) a non-hostile body in a continuous area (mutually exclusive with event)."),
                new("event", new ReferenceKind("event"), false, "Optional event run when the party interacts with (use / talk / click) a non-hostile body in a continuous area (mutually exclusive with scene)."),
                new("label", new TextKind(), false, "Optional reticle action label when targeting this non-hostile body (defaults to \"Talk to <name>\")."),
                new("reach", new NumberKind(), false, "Optional interaction reach override in world units (> 0; defaults to continuous.reticle.reach)."),
                new("corpse_ttl_ms", new IntegerKind(), false, "Optional corpse lifetime override in ms when defeated."),
                new("corpse", new BooleanKind(), false, "Optional override for whether this body lingers as a corpse after its death animation finishes (defaults to the body definition's corpse flag, else true)."),
                new("ragdoll_on_death", new BooleanKind(), false, "Optional override for whether defeating this rigged 3D body transitions it into a physics ragdoll."),
                new("wall_mount", VoxelDomain.WallMountFieldKind, false, "Optional wall-support metadata ({ at, wall_cell, face }) recorded for wall-mounted bodies/fixtures so removing the backing wall raises voxel.support_lost."),
                TacticsBehaviors.PlacementBehavior,
                TacticsMembers.PlacementMembers,
                TacticsMembers.PlacementOnDefeat,
                TacticsMembers.PlacementFormation,
            ])), true, "The bodies, in the order they are placed."),
            new("factions", new MapKind(new TextKind(), FactionMatrixEntryKind), false, "How each faction feels about the others: faction -> { hostile_to, allies }, and neutral to the rest. It goes one way, and a character's own attitudes come first (character.faction, set_attitude). Without it, every faction but \"neutral\" is hostile to every other."),
            new("provocation_radius", new NumberKind(), false, "Optional default world-unit radius for proximity faction provocation when a body is attacked (default 0)."),
            new("corpse_ttl_ms", new IntegerKind(), false, "Optional default searchable corpse lifetime in ms when character bodies are defeated (0 = immediate spoils)."),
            new("unlooted", new EnumKind(["vanish", "drop"]), false, "What becomes of what a defeated body still carries when corpse_ttl_ms is up: vanish (default), or drop: its gear and pack land on the ground (coins are gone)."),
            new("ragdoll_on_death", new BooleanKind(), false, "Optional area default: when true, defeated rigged_glb or parahuman bodies automatically transition into physics ragdolls."),
            new("respawn_days", new NumberKind(), false, "Optional fictional campaign days after area entry before defeated bodies and seeded spawners respawn."),
            new("turn_movement_ms", new IntegerKind(), false, "Optional party movement-budget duration in ms at the end of each turn-based round (default 2000)."),
            new("spawns", new ListKind(SpawnerFieldKind), false, "Optional deterministic seeded per-area encounter spawners re-rolled on respawn."),
            new("people", new ObjectKind(
            [
                new("body", new ReferenceKind("body"), true, "The body someone takes whose own behavior.body names none."),
                new("behavior", new ReferenceKind("tactical_behavior"), false, "The tactical_behavior someone runs whose own behavior.tactics names none."),
            ]), false, "The body of anyone who stands in the area by themselves (a character with a position here). Without it, only those whose behavior.body names one have a body: they walk, can be fought and fight back. Anyone else just stands there."),
            new("companions", CompanionsFieldKind, false, "Optional party-member-backed 3D companion bodies configuration for continuous areas."),
            new("nav_points", new MapKind(new TextKind(), new ListKind(Vec3Kind)), false, "Optional named sets of 3D navigation destination points ([x, y, z] in Tales coordinates, e.g. cover spots, exits, flank anchors) queryable via nav_points(id) and routable via set_body_goal { goal: \"nearest\", point_set }."),
        ],
        """{ "type": "tactics", "id": "crypt", "area": "crypt", "bodies": [ { "id": "party", "body": "party", "party": true }, { "id": "skel", "body": "skeleton", "at": [3, 1], "facing": "west", "route": [[3, 1], [2, 1]] } ] }""");

    /// <summary>The <c>cell_slots</c> field areas and campaigns take.</summary>
    public static Field CellSlots(string owner) => new(
        "cell_slots",
        new ReferenceKind("slot_layout"),
        false,
        owner == "area"
            ? "The slot layout bodies and stacked actors share this area's cells by (see `tales schema slot_layout`); defaults to the campaign's, then one per cell."
            : "The slot layout bodies and stacked actors share cells by in areas that don't name their own (see `tales schema slot_layout`); without it, one per cell.");

    /// <summary>A <c>knockback</c> event: pushes a body in the current tactical area one cell, cutting short what it was doing.</summary>
    public static DefinitionType Knockback { get; } = new(
        "knockback",
        "Pushes a body of the current tactical area one cell (a gust, a blast, a shove). Whatever motion it was in is cut short. It lands in the next cell at once if that cell's edge is open and a slot fits it there; duration_ms is how long the push takes to show. A party body's push is the party's step, so the cell's triggers fire.",
        [
            new("body", new TextKind(), true, "The body's ID in the area's tactics."),
            new("direction", FacingKind, true, "Which way it is pushed."),
            new("duration_ms", new IntegerKind(), false, "How long the push takes to show (default 200)."),
            new("text", new TextKind(), false, "Narration before the push."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "gust", "kind": "knockback", "body": "skel", "direction": "east", "text": "A gust howls down the corridor." }""");
}

/// <summary>A slot layout read from its definition, or the default one-slot cell.</summary>
public sealed record SlotLayout(string Id, IReadOnlyList<SlotLayout.Slot> Slots, IReadOnlyList<SlotLayout.Group> Groups)
{
    public sealed record Slot(string Id, double X, double Y);

    public sealed record Group(string Id, IReadOnlyList<string> Slots);

    /// <summary>One body per cell.</summary>
    public static SlotLayout Single { get; } = new("cell", [new Slot("cell", 0, 0)], []);

    public static SlotLayout Read(IDefinition definition)
    {
        List<Slot> slots = [];
        foreach (JsonElement slot in definition.Json.GetProperty("slots").EnumerateArray())
        {
            slots.Add(new Slot(slot.GetProperty("id").GetString()!, slot.GetProperty("x").GetDouble(), slot.GetProperty("y").GetDouble()));
        }

        List<Group> groups = [];
        if (definition.Json.TryGetProperty("groups", out JsonElement groupsEl))
        {
            foreach (JsonElement group in groupsEl.EnumerateArray())
            {
                groups.Add(new Group(group.GetProperty("id").GetString()!, group.GetProperty("slots").EnumerateArray().Select(slot => slot.GetString()!).ToList()));
            }
        }

        return new SlotLayout(definition.QualifiedId, slots, groups);
    }

    /// <summary>The layout <paramref name="area"/> names with <c>cell_slots</c>, else <paramref name="campaign"/>'s, else <see cref="Single"/>.</summary>
    public static SlotLayout For(IDefinitionLookup definitions, IDefinition area, IDefinition? campaign)
    {
        foreach (IDefinition? owner in new[] { area, campaign })
        {
            if (owner is not null && owner.Json.TryGetProperty("cell_slots", out _))
            {
                return Read(definitions.Reference(owner, "$.cell_slots"));
            }
        }

        return Single;
    }

    /// <summary>Whether a body of <paramref name="size"/> slots has somewhere to stand in an empty cell.</summary>
    public bool CanHold(int size) => size == 1 || size == Slots.Count || Groups.Any(group => group.Slots.Count == size);

    /// <summary>
    /// The slots a body of <paramref name="size"/> takes in a cell where
    /// <paramref name="taken"/> are held, keeping <paramref name="preferred"/>
    /// (the ones it holds now) when they are free; null when none fit.
    /// </summary>
    public IReadOnlyList<string>? Choose(int size, IReadOnlyList<string> preferred, IReadOnlySet<string> taken)
    {
        IEnumerable<IReadOnlyList<string>> candidates = size == 1
            ? Slots.Select(slot => (IReadOnlyList<string>)[slot.Id])
            : Groups.Where(group => group.Slots.Count == size).Select(group => group.Slots)
                .Concat(size == Slots.Count ? [Slots.Select(slot => slot.Id).ToList()] : []);
        List<IReadOnlyList<string>> fitting = candidates.Where(slots => !slots.Any(taken.Contains)).ToList();
        return fitting.FirstOrDefault(slots => slots.Order().SequenceEqual(preferred.Order())) ?? fitting.FirstOrDefault();
    }
}

/// <summary>One faction's authored hostility and ally relationships in a tactical area.</summary>
public sealed record FactionRule(IReadOnlySet<string> HostileTo, IReadOnlySet<string> Allies);

/// <summary>One deterministic seeded encounter spawner in a continuous tactical area.</summary>
public sealed record EncounterSpawner(
    string Id,
    IDefinition Body,
    string Name,
    SpatialVec3 Center,
    double Radius,
    double Yaw,
    int MinCount,
    int MaxCount,
    IDefinition? Behavior,
    IReadOnlyList<MemberPlacement> Members,
    IDefinition? OnDefeat,
    int? CorpseTtlMs,
    IReadOnlyList<SpatialVec3>? Waypoints = null,
    IDefinition? InteractEvent = null,
    string? InteractLabel = null,
    double? InteractReach = null,
    bool Corpse = true);

/// <summary>Damage-triggered pain/stagger configuration on a tactical body.</summary>
public sealed record BodyPainRule(
    double Chance,
    bool Interrupt,
    bool ForceInterrupt,
    IDefinition? Condition,
    int? DurationMs);

/// <summary>Party-member-backed 3D companion body configuration for a continuous tactical area.</summary>
public sealed record TacticsCompanionsConfig(
    bool Enabled,
    IDefinition? DefaultBehavior,
    IDefinition? Body,
    IReadOnlyList<(double Lateral, double Back)> Slots)
{
    public static readonly IReadOnlyList<(double Lateral, double Back)> DefaultSlots =
    [
        (-1.1, 1.4),
        (1.1, 1.4),
        (0.0, 2.3),
    ];

    public (double Lateral, double Back) SlotFor(int ordinal)
    {
        IReadOnlyList<(double Lateral, double Back)> list = Slots.Count > 0 ? Slots : DefaultSlots;
        int idx = Math.Max(0, ordinal) % list.Count;
        int row = Math.Max(0, ordinal) / list.Count;
        (double lat, double back) = list[idx];
        return (lat, back + (row * 1.4));
    }
}

/// <summary>Optional Engine crowd-locomotion tuning read from a <c>body</c> definition.</summary>
public readonly record struct BodyCrowdParams(
    float Weight,
    float Room,
    float Narrows,
    float Acceleration,
    bool Leaps)
{
    public static BodyCrowdParams Default { get; } = new(1.0f, 0.25f, 0.6f, 20.0f, false);

    public static BodyCrowdParams Read(IDefinition body)
    {
        JsonElement json = body.Json;
        float weight = json.TryGetProperty("weight", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.1f, (float)wEl.GetDouble())
            : 1.0f;
        float room = json.TryGetProperty("room", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0f, (float)rEl.GetDouble())
            : 0.25f;
        float narrows = json.TryGetProperty("narrows", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp((float)nEl.GetDouble(), 0f, 1f)
            : 0.6f;
        float accel = json.TryGetProperty("acceleration", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.5f, (float)aEl.GetDouble())
            : 20.0f;
        bool leaps = json.TryGetProperty("leaps", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.True;
        return new BodyCrowdParams(weight, room, narrows, accel, leaps);
    }
}

/// <summary>One body the tactics of an area place, with its body definition read.</summary>
public sealed record BodyPlacement(
    string Id,
    string Name,
    IDefinition Body,
    int Size,
    string Faction,
    int StepMs,
    int TurnMs,
    int? DodgeMs,
    bool Party,
    bool Player,
    (int X, int Y)? At,
    Facing Facing,
    IReadOnlyList<(int X, int Y)> Route,
    IDefinition? Behavior = null,
    IReadOnlyList<MemberPlacement>? Members = null,
    IDefinition? OnDefeat = null,
    IDefinition? Formation = null,
    SpatialVec3? Pos = null,
    double? Yaw = null,
    double MoveSpeed = 0,
    bool Flying = false,
    double Radius = 0.5,
    double Height = 1.8,
    int? CorpseTtlMs = null,
    double AggroRadius = 0,
    BodyPainRule? Pain = null,
    IDefinition? OnDamaged = null,
    bool DropPickups = false,
    IReadOnlyList<SpatialVec3>? Waypoints = null,
    IDefinition? InteractEvent = null,
    string? InteractLabel = null,
    double? InteractReach = null,
    bool Corpse = true,
    string? CompanionId = null,
    (double Lateral, double Back)? CompanionSlot = null,
    bool RagdollOnDeath = false)
{
    /// <summary>The members a body that isn't the party names; none for the party body and for a body that acts as itself.</summary>
    public IReadOnlyList<MemberPlacement> Members { get; } = Members ?? [];

    /// <summary>Optional continuous world patrol waypoints in Tales coordinates.</summary>
    public IReadOnlyList<SpatialVec3> Waypoints { get; } = Waypoints ?? [];

    /// <summary>Crowd locomotion parameters parsed from <see cref="Body"/>.</summary>
    public BodyCrowdParams Crowd { get; } = BodyCrowdParams.Read(Body);

    public double EffectiveMoveSpeed => MoveSpeed > 0 ? MoveSpeed : 1000.0 / Math.Max(1, StepMs);
}

/// <summary>The tactics an area declares, read: its bodies and where they start.</summary>
public sealed partial class TacticsArea
{
    private readonly IDefinitionLookup _definitions;

    private readonly Dictionary<string, BodyPlacement> _placementsById = new(StringComparer.Ordinal);

    private TacticsArea(
        IDefinitionLookup definitions,
        IDefinition definition,
        IDefinition area,
        IReadOnlyList<BodyPlacement> placements,
        IReadOnlyDictionary<string, FactionRule> factions,
        double provocationRadius,
        int corpseTtlMs,
        decimal respawnDays,
        int turnMovementMs,
        IReadOnlyList<EncounterSpawner> spawners,
        TacticsCompanionsConfig? companions,
        bool ragdollOnDeath,
        bool dropUnlooted,
        IDefinition? peopleBody,
        IDefinition? peopleBehavior,
        IReadOnlyDictionary<string, IReadOnlyList<SpatialVec3>> navPoints)
    {
        _definitions = definitions;
        Definition = definition;
        Area = area;
        Placements = placements;
        foreach (BodyPlacement placement in placements)
        {
            _placementsById.TryAdd(placement.Id, placement);
        }

        Factions = factions;
        ProvocationRadius = provocationRadius;
        CorpseTtlMs = corpseTtlMs;
        RespawnDays = respawnDays;
        TurnMovementMs = turnMovementMs;
        Spawners = spawners;
        Companions = companions;
        RagdollOnDeath = ragdollOnDeath;
        DropUnlooted = dropUnlooted;
        PeopleBody = peopleBody;
        PeopleBehavior = peopleBehavior;
        NavPoints = navPoints;
    }

    /// <summary>Authored or generated named navigation point sets in Tales 3D coordinates.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<SpatialVec3>> NavPoints { get; }

    /// <summary>Whether what an expired body still carries lands on the ground.</summary>
    public bool DropUnlooted { get; }

    public bool RagdollOnDeath { get; }

    /// <summary>What a companion's body ID starts with; the rest is the companion's permanent character ID.</summary>
    public const string CompanionBodyPrefix = "party_member_";

    public static string CompanionBodyId(string characterId) => $"{CompanionBodyPrefix}{characterId}";

    public static bool TryParseCompanionBodyId(string bodyId, out string characterId)
    {
        bool companion = bodyId.Length > CompanionBodyPrefix.Length && bodyId.StartsWith(CompanionBodyPrefix, StringComparison.Ordinal);
        characterId = companion ? bodyId[CompanionBodyPrefix.Length..] : "";
        return companion;
    }

    public IDefinition Definition { get; }

    public IDefinition Area { get; }

    public IReadOnlyList<BodyPlacement> Placements { get; }

    public IReadOnlyDictionary<string, FactionRule> Factions { get; }

    public double ProvocationRadius { get; }

    public int CorpseTtlMs { get; }

    public decimal RespawnDays { get; }

    public int TurnMovementMs { get; }

    public IReadOnlyList<EncounterSpawner> Spawners { get; }

    public TacticsCompanionsConfig? Companions { get; }

    public BodyPlacement? Party => Placements.FirstOrDefault(placement => placement.Party);

    public BodyPlacement? Placement(string id) => _placementsById.GetValueOrDefault(id);

    /// <summary>How faction <paramref name="from"/> feels about faction <paramref name="to"/> here.</summary>
    public Attitude FactionAttitude(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.Ordinal))
        {
            return Attitude.Friendly;
        }

        if (Factions.Count > 0)
        {
            return !Factions.TryGetValue(from, out FactionRule? rule) ? Attitude.Neutral
                : rule.HostileTo.Contains(to) ? Attitude.Hostile
                : rule.Allies.Contains(to) ? Attitude.Friendly
                : Attitude.Neutral;
        }

        return from == "neutral" || to == "neutral" ? Attitude.Neutral : Attitude.Hostile;
    }

    /// <summary>
    /// How <paramref name="who"/> in the body placed by <paramref name="from"/> feels about <paramref name="about"/> in
    /// the one placed by <paramref name="to"/>: its own attitude, else friendly in one party, else what its faction says.
    /// A body acting as itself (null) has only its faction, and is hostile to the party's side while <paramref name="provoked"/>.
    /// </summary>
    internal Attitude Feels(Character? who, BodyPlacement from, bool provoked, Character? about, BodyPlacement to, IReadOnlyList<Character> party)
    {
        bool toParty = about is null ? to.Party : party.Contains(about);
        string toFaction = about?.Faction ?? to.Faction;
        if (who is null)
        {
            if (provoked && (toParty || toFaction == (Party?.Faction ?? Attitudes.PartyFaction)))
            {
                return Attitude.Hostile;
            }
        }
        else if (Attitudes.Personal(who, about, toParty, toFaction) is Attitude own)
        {
            return own;
        }
        else if ((toParty && party.Contains(who)) || (who.Party is not null && who.Party == about?.Party))
        {
            return Attitude.Friendly;
        }

        return FactionAttitude(who?.Faction ?? from.Faction, toFaction);
    }

    /// <summary>
    /// How <paramref name="body"/> feels about the player's party: hostile when anyone in it is to anyone in the party,
    /// friendly when they all are, else neutral.
    /// </summary>
    public Attitude TowardParty(TacticalBody body, BodyPlacement placement, CampaignState campaign)
    {
        if (placement.Party || placement.CompanionId is not null)
        {
            return Attitude.Friendly;
        }

        IReadOnlyList<Character> party = campaign.Party;
        List<Character?> feeling = [.. body.Members.Values.Select(campaign.Characters.AllCharacters.Find).Where(member => member is not null)];
        List<Character?> about = [.. party];
        if (feeling.Count == 0)
        {
            feeling.Add(null);
        }

        if (about.Count == 0)
        {
            about.Add(null);
        }

        BodyPlacement? to = Party;
        List<Attitude> all = [.. feeling.SelectMany(who => about.Select(other => to is null
            ? FactionAttitude(who?.Faction ?? placement.Faction, Attitudes.PartyFaction)
            : Feels(who, placement, body.Provoked, other, to, party)))];
        return all.Contains(Attitude.Hostile) ? Attitude.Hostile
            : all.All(attitude => attitude == Attitude.Friendly) ? Attitude.Friendly
            : Attitude.Neutral;
    }

    /// <summary>Resolves an authored, companion, spawner-rolled or runtime <c>spawn_body</c> placement for <paramref name="bodyId"/>, or that of someone who stands here by themselves.</summary>
    public BodyPlacement? ResolvePlacement(string bodyId, TacticsState? state, CampaignState? campaign = null)
    {
        if (Placement(bodyId) is BodyPlacement authored)
        {
            return authored;
        }

        if (Companions is { Enabled: true } comp && TryParseCompanionBodyId(bodyId, out string characterId))
        {
            return BuildCompanionPlacement(bodyId, characterId, comp, state, campaign is null ? (IReadOnlyList<Character>)[] : campaign.Party);
        }

        if (state is null)
        {
            return null;
        }

        if ((state.Areas.GetValueOrDefault(Area.QualifiedId)?.GetValueOrDefault(bodyId) ?? state.FallenWith(bodyId)?.Body) is { IsPerson: true } person)
        {
            if (person.Person is null && campaign?.Characters.AllCharacters is CharacterCollection characters)
            {
                List<Character> members = [.. person.Members.Values.Select(characters.Find).OfType<Character>()];
                CharacterParty? party = characters.FindParty(bodyId);
                if ((party?.Leader ?? members.FirstOrDefault()) is Character who)
                {
                    CharacterPosition home = (party is null ? who.Position : party.Position) ?? new CharacterPosition((Definition)Area, person.X, person.Y);
                    person.Person = PersonPlacement(bodyId, party?.Name ?? who.Name, who, members, home, null);
                }
            }

            return person.Person;
        }

        if (state.DynamicBodies.TryGetValue(Area.QualifiedId, out SortedDictionary<string, DynamicBodyRecord>? areaDyn)
            && areaDyn.TryGetValue(bodyId, out DynamicBodyRecord? dyn))
        {
            return BuildDynamicPlacement(bodyId, dyn);
        }

        if (!state.Respawn.TryGetValue(Area.QualifiedId, out AreaRespawnState? areaRespawn)
            || !areaRespawn.Spawned.TryGetValue(bodyId, out SpawnedBodyRecord? rec))
        {
            return null;
        }

        EncounterSpawner? spawner = Spawners.FirstOrDefault(s => s.Id == rec.SpawnerId);
        if (spawner is null)
        {
            return null;
        }

        return BuildSpawnPlacement(bodyId, spawner, new SpatialVec3(rec.X, rec.Y, rec.Z), rec.Yaw);
    }

    private BodyPlacement? BuildCompanionPlacement(string id, string characterId, TacticsCompanionsConfig comp, TacticsState? state, IReadOnlyList<Characters.Character> party)
    {
        IDefinition? body = comp.Body ?? Party?.Body;
        if (body is null)
        {
            return null;
        }

        int stepMs = body.Json.GetProperty("step_ms").GetInt32();
        string faction = Party?.Faction
            ?? (body.Json.TryGetProperty("faction", out JsonElement facEl) ? facEl.GetString()! : "party");
        // Who the body is comes from its ID; where they walk comes from the party's order.
        Characters.Character? companion = party.FirstOrDefault(member => member.Id == characterId);
        string name = companion?.Name ?? characterId;
        (double Lateral, double Back)? slot = companion is null
            ? null
            : comp.SlotFor(party.Where((_, index) => index != TacticsDomain.LeaderIndex(party, state?.ActiveLeaderId)).TakeWhile(member => member != companion).Count());

        return new BodyPlacement(
            id,
            name,
            body,
            body.Json.TryGetProperty("size", out JsonElement size) ? size.GetInt32() : 1,
            faction,
            stepMs,
            body.Json.TryGetProperty("turn_ms", out JsonElement turn) ? turn.GetInt32() : stepMs / 2,
            body.Json.TryGetProperty("dodge_ms", out JsonElement dodge) ? dodge.GetInt32() : null,
            Party: false,
            Player: true,
            At: null,
            Facing: Facing.North,
            Route: [],
            Behavior: comp.DefaultBehavior,
            Members: [],
            OnDefeat: null,
            Formation: null,
            Pos: null,
            Yaw: null,
            MoveSpeed: body.Json.TryGetProperty("move_speed", out JsonElement msEl) ? msEl.GetDouble() : 0,
            Flying: body.Json.TryGetProperty("flying", out JsonElement flyEl) && flyEl.GetBoolean(),
            Radius: body.Json.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.45,
            Height: body.Json.TryGetProperty("height", out JsonElement hEl) ? hEl.GetDouble() : 1.8,
            CorpseTtlMs: null,
            AggroRadius: 0,
            Waypoints: [],
            InteractEvent: null,
            InteractLabel: null,
            InteractReach: null,
            Corpse: true,
            CompanionId: characterId,
            CompanionSlot: slot);
    }

    private BodyPlacement? BuildDynamicPlacement(string id, DynamicBodyRecord dyn)
    {
        if (_definitions.Find(TacticsTypes.Body.Name, dyn.BodyId) is not IDefinition body)
        {
            return null;
        }

        int stepMs = body.Json.GetProperty("step_ms").GetInt32();
        List<MemberPlacement> members = [];
        for (int i = 0; i < dyn.DefinitionIdsOfMembers.Count; i++)
        {
            if (_definitions.Find("character", dyn.DefinitionIdsOfMembers[i]) is IDefinition template)
            {
                string baseName = template.Json.TryGetProperty("name", out JsonElement mn) ? mn.GetString()! : template.Id;
                string mName = dyn.DefinitionIdsOfMembers.Count == 1 ? baseName : $"{baseName} {i + 1}";
                members.Add(new MemberPlacement($"{id}.{i + 1}", mName, template));
            }
        }

        IDefinition? behavior = dyn.BehaviorId is not null ? _definitions.Find(TacticsBehaviors.Type.Name, dyn.BehaviorId) : null;
        IDefinition? onDefeat = dyn.OnDefeatId is not null ? _definitions.Find("event", dyn.OnDefeatId) : null;
        SpatialVec3? worldPos = dyn.HasContinuousPos ? new SpatialVec3(dyn.X, dyn.Y, dyn.Z) : null;
        return new BodyPlacement(
            id,
            dyn.Name,
            body,
            body.Json.TryGetProperty("size", out JsonElement size) ? size.GetInt32() : 1,
            dyn.Faction,
            stepMs,
            body.Json.TryGetProperty("turn_ms", out JsonElement turn) ? turn.GetInt32() : stepMs / 2,
            body.Json.TryGetProperty("dodge_ms", out JsonElement dodge) ? dodge.GetInt32() : null,
            Party: false,
            Player: false,
            At: ((int)Math.Floor(dyn.X), (int)Math.Floor(dyn.Y)),
            Facing: dyn.Facing,
            Route: [],
            Behavior: behavior,
            Members: members,
            OnDefeat: onDefeat,
            Formation: null,
            Pos: worldPos,
            Yaw: dyn.HasContinuousPos ? dyn.Yaw : null,
            MoveSpeed: body.Json.TryGetProperty("move_speed", out JsonElement msEl) ? msEl.GetDouble() : 0,
            Flying: body.Json.TryGetProperty("flying", out JsonElement flyEl) && flyEl.GetBoolean(),
            Radius: body.Json.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.5,
            Height: body.Json.TryGetProperty("height", out JsonElement hEl) ? hEl.GetDouble() : 1.8,
            CorpseTtlMs: dyn.CorpseTtlMs ?? (body.Json.TryGetProperty("corpse_ttl_ms", out JsonElement cEl) ? cEl.GetInt32() : null),
            AggroRadius: body.Json.TryGetProperty("aggro_radius", out JsonElement agEl) ? agEl.GetDouble() : 0,
            Waypoints: [],
            InteractEvent: null,
            InteractLabel: null,
            InteractReach: 2.5,
            Corpse: dyn.Corpse,
            RagdollOnDeath: body.Json.TryGetProperty("ragdoll_on_death", out JsonElement dynRagEl)
                ? dynRagEl.GetBoolean()
                : RagdollOnDeath);
    }

    internal static BodyPlacement BuildSpawnPlacement(string id, EncounterSpawner spawner, SpatialVec3 pos, double yaw)
    {
        IDefinition body = spawner.Body;
        int stepMs = body.Json.GetProperty("step_ms").GetInt32();
        List<MemberPlacement> members = spawner.Members
            .Select(m => m with { Id = $"{id}.{m.Id.Split('.').Last()}" })
            .ToList();
        return new BodyPlacement(
            id,
            spawner.Name,
            body,
            body.Json.TryGetProperty("size", out JsonElement size) ? size.GetInt32() : 1,
            body.Json.TryGetProperty("faction", out JsonElement faction) ? faction.GetString()! : "neutral",
            stepMs,
            body.Json.TryGetProperty("turn_ms", out JsonElement turn) ? turn.GetInt32() : stepMs / 2,
            body.Json.TryGetProperty("dodge_ms", out JsonElement dodge) ? dodge.GetInt32() : null,
            Party: false,
            Player: false,
            At: ((int)Math.Floor(pos.X), (int)Math.Floor(pos.Y)),
            Facing: ContinuousAreaConfig.NearestFacing(yaw),
            Route: [],
            Behavior: spawner.Behavior,
            Members: members,
            OnDefeat: spawner.OnDefeat,
            Formation: null,
            Pos: pos,
            Yaw: yaw,
            MoveSpeed: body.Json.TryGetProperty("move_speed", out JsonElement msEl) ? msEl.GetDouble() : 0,
            Flying: body.Json.TryGetProperty("flying", out JsonElement flyEl) && flyEl.GetBoolean(),
            Radius: body.Json.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.5,
            Height: body.Json.TryGetProperty("height", out JsonElement hEl) ? hEl.GetDouble() : 1.8,
            CorpseTtlMs: spawner.CorpseTtlMs ?? (body.Json.TryGetProperty("corpse_ttl_ms", out JsonElement cEl) ? cEl.GetInt32() : null),
            AggroRadius: body.Json.TryGetProperty("aggro_radius", out JsonElement agEl) ? agEl.GetDouble() : 0,
            Waypoints: spawner.Waypoints,
            InteractEvent: spawner.InteractEvent,
            InteractLabel: spawner.InteractLabel,
            InteractReach: spawner.InteractReach,
            Corpse: !body.Json.TryGetProperty("corpse", out JsonElement spCorpseEl) || spCorpseEl.GetBoolean(),
            RagdollOnDeath: body.Json.TryGetProperty("ragdoll_on_death", out JsonElement spRagEl)
                ? spRagEl.GetBoolean()
                : false);
    }

    /// <summary>The tactics for the area <paramref name="areaId"/> (qualified), or null. Read once for each rule set.</summary>
    public static TacticsArea? Find(IDefinitionLookup definitions, string areaId)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        return rules.TacticsAreas.GetOrAdd(areaId, static (id, lookup) => ReadFor(lookup, id), rules);
    }

    private static TacticsArea? ReadFor(IDefinitionLookup definitions, string areaId)
    {
        foreach (IDefinition tactics in definitions.OfType(TacticsTypes.Tactics.Name))
        {
            IDefinition area = definitions.Reference(tactics, "$.area");
            if (area.QualifiedId == areaId)
            {
                return Read(definitions, tactics, area);
            }
        }

        return null;
    }

    public static TacticsArea Read(IDefinitionLookup definitions, IDefinition tactics, IDefinition area)
    {
        List<BodyPlacement> placements = [];
        bool areaRagdollOnDeath = tactics.Json.TryGetProperty("ragdoll_on_death", out JsonElement areaRagEl) && areaRagEl.GetBoolean();
        int index = 0;
        foreach (JsonElement entry in tactics.Json.GetProperty("bodies").EnumerateArray())
        {
            IDefinition body = definitions.Reference(tactics, $"$.bodies[{index}].body");
            bool party = entry.TryGetProperty("party", out JsonElement partyEl) && partyEl.GetBoolean();
            bool player = entry.TryGetProperty("control", out JsonElement control) ? control.GetString() == "player" : party;
            int stepMs = body.Json.GetProperty("step_ms").GetInt32();
            Facings.TryParse(entry.TryGetProperty("facing", out JsonElement facingEl) ? facingEl.GetString()! : "north", out Facing facing);
            SpatialVec3? pos = entry.TryGetProperty("pos", out JsonElement posEl)
                ? new SpatialVec3(posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble())
                : null;
            double? yaw = entry.TryGetProperty("yaw", out JsonElement yawEl)
                ? ContinuousAreaConfig.NormalizeYaw(yawEl.GetDouble())
                : pos.HasValue ? (int)facing * 90.0 : null;
            (int X, int Y)? at = entry.TryGetProperty("at", out JsonElement atEl)
                ? (atEl[0].GetInt32(), atEl[1].GetInt32())
                : pos.HasValue ? ((int)Math.Floor(pos.Value.X), (int)Math.Floor(pos.Value.Y)) : null;
            int? bodyCorpse = body.Json.TryGetProperty("corpse_ttl_ms", out JsonElement bcEl) ? bcEl.GetInt32() : null;
            int? entryCorpse = entry.TryGetProperty("corpse_ttl_ms", out JsonElement ecEl) ? ecEl.GetInt32() : null;
            bool keepCorpse = entry.TryGetProperty("corpse", out JsonElement entryKeepCorpse)
                ? entryKeepCorpse.GetBoolean()
                : !body.Json.TryGetProperty("corpse", out JsonElement bodyKeepCorpse) || bodyKeepCorpse.GetBoolean();
            bool ragdollOnDeath = entry.TryGetProperty("ragdoll_on_death", out JsonElement entryRagEl)
                ? entryRagEl.GetBoolean()
                : body.Json.TryGetProperty("ragdoll_on_death", out JsonElement bodyRagEl)
                    ? bodyRagEl.GetBoolean()
                    : areaRagdollOnDeath;
            IDefinition? interactEvent = entry.TryGetProperty("scene", out _)
                ? definitions.Reference(tactics, $"$.bodies[{index}].scene")
                : entry.TryGetProperty("event", out _)
                    ? definitions.Reference(tactics, $"$.bodies[{index}].event")
                    : null;
            string? interactLabel = entry.TryGetProperty("label", out JsonElement lblEl) && lblEl.ValueKind == JsonValueKind.String
                ? lblEl.GetString()
                : null;
            double? interactReach = entry.TryGetProperty("reach", out JsonElement reachEl) && reachEl.ValueKind == JsonValueKind.Number
                ? reachEl.GetDouble()
                : null;
            List<SpatialVec3> waypoints = ReadWaypoints(entry);
            placements.Add(new BodyPlacement(
                entry.GetProperty("id").GetString()!,
                entry.TryGetProperty("name", out JsonElement name) ? name.GetString()! : body.Json.GetProperty("name").GetString()!,
                body,
                body.Json.TryGetProperty("size", out JsonElement size) ? size.GetInt32() : 1,
                body.Json.TryGetProperty("faction", out JsonElement faction) ? faction.GetString()! : "neutral",
                stepMs,
                body.Json.TryGetProperty("turn_ms", out JsonElement turn) ? turn.GetInt32() : stepMs / 2,
                body.Json.TryGetProperty("dodge_ms", out JsonElement dodge) ? dodge.GetInt32() : null,
                party,
                player,
                at,
                facing,
                entry.TryGetProperty("route", out JsonElement route) ? route.EnumerateArray().Select(cell => (cell[0].GetInt32(), cell[1].GetInt32())).ToList() : [],
                entry.TryGetProperty("behavior", out _) ? definitions.Reference(tactics, $"$.bodies[{index}].behavior") : null,
                TacticsMembers.Read(definitions, tactics, entry, index, entry.GetProperty("id").GetString()!),
                entry.TryGetProperty("on_defeat", out _) ? definitions.Reference(tactics, $"$.bodies[{index}].on_defeat") : null,
                entry.TryGetProperty("formation", out _) ? definitions.Reference(tactics, $"$.bodies[{index}].formation") : null,
                Pos: pos,
                Yaw: yaw,
                MoveSpeed: body.Json.TryGetProperty("move_speed", out JsonElement msEl) ? msEl.GetDouble() : 0,
                Flying: body.Json.TryGetProperty("flying", out JsonElement flyEl) && flyEl.GetBoolean(),
                Radius: body.Json.TryGetProperty("radius", out JsonElement radEl) ? radEl.GetDouble() : 0.5,
                Height: body.Json.TryGetProperty("height", out JsonElement hEl) ? hEl.GetDouble() : 1.8,
                CorpseTtlMs: entryCorpse ?? bodyCorpse,
                AggroRadius: body.Json.TryGetProperty("aggro_radius", out JsonElement agEl) ? agEl.GetDouble() : 0,
                Pain: PainOf(definitions, body),
                OnDamaged: body.Json.TryGetProperty("on_damaged", out _) ? definitions.Reference(body, "$.on_damaged") : null,
                DropPickups: body.Json.TryGetProperty("drop_pickups", out JsonElement dpEl) && dpEl.GetBoolean(),
                Waypoints: waypoints,
                InteractEvent: interactEvent,
                InteractLabel: interactLabel,
                InteractReach: interactReach,
                Corpse: keepCorpse,
                RagdollOnDeath: ragdollOnDeath));
            index++;
        }

        Dictionary<string, FactionRule> factions = new(StringComparer.Ordinal);
        if (tactics.Json.TryGetProperty("factions", out JsonElement factionsEl))
        {
            foreach (JsonProperty prop in factionsEl.EnumerateObject())
            {
                HashSet<string> hostile = new(StringComparer.Ordinal);
                if (prop.Value.TryGetProperty("hostile_to", out JsonElement hEl))
                {
                    foreach (JsonElement item in hEl.EnumerateArray()) hostile.Add(item.GetString()!);
                }

                HashSet<string> allies = new(StringComparer.Ordinal);
                if (prop.Value.TryGetProperty("allies", out JsonElement aEl))
                {
                    foreach (JsonElement item in aEl.EnumerateArray()) allies.Add(item.GetString()!);
                }

                factions[prop.Name] = new FactionRule(hostile, allies);
            }
        }

        double provocationRadius = tactics.Json.TryGetProperty("provocation_radius", out JsonElement prEl) ? Math.Max(0, prEl.GetDouble()) : 0;
        int corpseTtlMs = tactics.Json.TryGetProperty("corpse_ttl_ms", out JsonElement ctEl) ? Math.Max(0, ctEl.GetInt32()) : 0;
        bool dropUnlooted = tactics.Json.TryGetProperty("unlooted", out JsonElement unEl) && unEl.GetString() == "drop";
        decimal respawnDays = tactics.Json.TryGetProperty("respawn_days", out JsonElement rdEl) ? Math.Max(0m, rdEl.GetDecimal()) : 0m;
        int turnMovementMs = tactics.Json.TryGetProperty("turn_movement_ms", out JsonElement tmEl) ? Math.Max(100, tmEl.GetInt32()) : 2000;

        List<EncounterSpawner> spawners = [];
        if (tactics.Json.TryGetProperty("spawns", out JsonElement spawnsEl))
        {
            int sIdx = 0;
            foreach (JsonElement sp in spawnsEl.EnumerateArray())
            {
                string sid = sp.GetProperty("id").GetString()!;
                IDefinition sBody = definitions.Reference(tactics, $"$.spawns[{sIdx}].body");
                string sName = sp.TryGetProperty("name", out JsonElement snEl) ? snEl.GetString()! : sBody.Json.GetProperty("name").GetString()!;
                JsonElement pEl = sp.GetProperty("pos");
                SpatialVec3 center = new(pEl[0].GetDouble(), pEl[1].GetDouble(), pEl[2].GetDouble());
                double radius = sp.TryGetProperty("radius", out JsonElement srEl) ? Math.Max(0, srEl.GetDouble()) : 0;
                double yaw = sp.TryGetProperty("yaw", out JsonElement syEl) ? ContinuousAreaConfig.NormalizeYaw(syEl.GetDouble()) : 0;
                int minCount = sp.TryGetProperty("min_count", out JsonElement minEl) ? Math.Max(0, minEl.GetInt32()) : 1;
                int maxCount = sp.TryGetProperty("max_count", out JsonElement maxEl) ? Math.Max(minCount, maxEl.GetInt32()) : minCount;
                IDefinition? behavior = sp.TryGetProperty("behavior", out _) ? definitions.Reference(tactics, $"$.spawns[{sIdx}].behavior") : null;
                IDefinition? onDefeat = sp.TryGetProperty("on_defeat", out _) ? definitions.Reference(tactics, $"$.spawns[{sIdx}].on_defeat") : null;
                int? sCorpse = sp.TryGetProperty("corpse_ttl_ms", out JsonElement scEl) ? scEl.GetInt32() : null;
                IDefinition? sInteract = sp.TryGetProperty("scene", out _)
                    ? definitions.Reference(tactics, $"$.spawns[{sIdx}].scene")
                    : sp.TryGetProperty("event", out _)
                        ? definitions.Reference(tactics, $"$.spawns[{sIdx}].event")
                        : null;
                string? sLabel = sp.TryGetProperty("label", out JsonElement slEl) && slEl.ValueKind == JsonValueKind.String ? slEl.GetString() : null;
                double? sReach = sp.TryGetProperty("reach", out JsonElement srchEl) && srchEl.ValueKind == JsonValueKind.Number ? srchEl.GetDouble() : null;
                List<SpatialVec3> sWaypoints = ReadWaypoints(sp);
                List<MemberPlacement> members = ReadSpawnerMembers(definitions, tactics, sp, sIdx, sid);
                spawners.Add(new EncounterSpawner(sid, sBody, sName, center, radius, yaw, minCount, maxCount, behavior, members, onDefeat, sCorpse, sWaypoints, sInteract, sLabel, sReach));
                sIdx++;
            }
        }

        TacticsCompanionsConfig? companions = ReadCompanions(definitions, tactics, "$.companions")
            ?? (area.Json.TryGetProperty("continuous", out JsonElement contEl) && contEl.ValueKind == JsonValueKind.Object
                ? ReadCompanions(definitions, area, "$.continuous.companions", contEl)
                : null);

        Dictionary<string, IReadOnlyList<SpatialVec3>> navPoints = new(StringComparer.Ordinal);
        if (tactics.Json.TryGetProperty("nav_points", out JsonElement navPtsEl) && navPtsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in navPtsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                List<SpatialVec3> pts = [];
                foreach (JsonElement pt in prop.Value.EnumerateArray())
                {
                    if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                    {
                        pts.Add(new SpatialVec3(
                            pt[0].GetDouble(),
                            pt[1].GetDouble(),
                            pt.GetArrayLength() >= 3 ? pt[2].GetDouble() : 0.0));
                    }
                }

                navPoints[prop.Name] = pts;
            }
        }

        return new TacticsArea(definitions, tactics, area, placements, factions, provocationRadius, corpseTtlMs, respawnDays, turnMovementMs, spawners, companions, areaRagdollOnDeath, dropUnlooted, Person("body"), Person("behavior"), navPoints);

        IDefinition? Person(string field) =>
            tactics.Json.TryGetProperty("people", out JsonElement people) && people.TryGetProperty(field, out _) ? definitions.Reference(tactics, $"$.people.{field}") : null;
    }

    private static BodyPainRule? PainOf(IDefinitionLookup definitions, IDefinition body)
    {
        if (!body.Json.TryGetProperty("pain", out JsonElement pain) || pain.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new BodyPainRule(
            Math.Clamp(pain.GetProperty("chance").GetDouble(), 0.0, 1.0),
            !pain.TryGetProperty("interrupt", out JsonElement interrupt) || interrupt.GetBoolean(),
            pain.TryGetProperty("force_interrupt", out JsonElement force) && force.GetBoolean(),
            pain.TryGetProperty("condition", out _) ? definitions.Reference(body, "$.pain.condition") : null,
            pain.TryGetProperty("duration_ms", out JsonElement duration) ? Math.Max(0, duration.GetInt32()) : null);
    }

    private static TacticsCompanionsConfig? ReadCompanions(IDefinitionLookup definitions, IDefinition owner, string path, JsonElement? parentOverride = null)
    {
        JsonElement parent = parentOverride ?? owner.Json;
        if (!parent.TryGetProperty("companions", out JsonElement compEl) || compEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool enabled = compEl.TryGetProperty("enabled", out JsonElement enEl) && enEl.GetBoolean();
        IDefinition? defaultBehavior = compEl.TryGetProperty("default_behavior", out _)
            ? definitions.Reference(owner, $"{path}.default_behavior")
            : null;
        IDefinition? body = compEl.TryGetProperty("body", out _)
            ? definitions.Reference(owner, $"{path}.body")
            : null;
        List<(double Lateral, double Back)> slots = [];
        if (compEl.TryGetProperty("slots", out JsonElement slotsEl) && slotsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in slotsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2)
                {
                    slots.Add((item[0].GetDouble(), item[1].GetDouble()));
                }
            }
        }

        return new TacticsCompanionsConfig(enabled, defaultBehavior, body, slots);
    }

    private static List<SpatialVec3> ReadWaypoints(JsonElement owner)
    {
        if (!owner.TryGetProperty("waypoints", out JsonElement wpEl) || wpEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<SpatialVec3> result = [];
        foreach (JsonElement pt in wpEl.EnumerateArray())
        {
            if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
            {
                double x = pt[0].GetDouble();
                double y = pt[1].GetDouble();
                double z = pt.GetArrayLength() >= 3 ? pt[2].GetDouble() : 0.0;
                result.Add(new SpatialVec3(x, y, z));
            }
        }

        return result;
    }

    private static List<MemberPlacement> ReadSpawnerMembers(IDefinitionLookup definitions, IDefinition tactics, JsonElement sp, int spawnerIndex, string spawnerId)
    {
        if (!sp.TryGetProperty("members", out JsonElement membersEl))
        {
            return [];
        }

        List<MemberPlacement> list = [];
        int mIdx = 0;
        foreach (JsonElement entry in membersEl.EnumerateArray())
        {
            IDefinition template = definitions.Reference(tactics, $"$.spawns[{spawnerIndex}].members[{mIdx}].character");
            string name = entry.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString()! : template.Json.GetProperty("name").GetString()!;
            int count = entry.TryGetProperty("count", out JsonElement cEl) ? cEl.GetInt32() : 1;
            for (int k = 0; k < count; k++)
            {
                int slot = list.Count + 1;
                list.Add(new MemberPlacement($"{spawnerId}.{slot}", count > 1 ? $"{name} {k + 1}" : name, template));
            }

            mIdx++;
        }

        return list;
    }
}
