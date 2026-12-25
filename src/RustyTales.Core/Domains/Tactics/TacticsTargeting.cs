using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// What an action can reach and see: facing-relative target shapes and the policy that
/// picks among the bodies they reach, sight that bodies block, and shots, hitscan or
/// travelling (projectiles), that strike the first body in their way. Registered with
/// the tactics domain (<see cref="TacticsDomain"/>), in its own file so the slices that
/// grow the domain stay apart.
/// </summary>
public static class TacticsTargeting
{
    /// <summary>The target shapes, facing-relative (plus sphere for 3D AoE and ally for a member of the actor's own body).</summary>
    public static IReadOnlyList<string> Shapes { get; } = ["line", "lane", "cone", "area", "sphere", "ally"];

    /// <summary>The data selection policies.</summary>
    public static IReadOnlyList<string> Policies { get; } = ["nearest", "farthest", "centre"];

    /// <summary>A body that names this in a knockback or interrupt event means the body a hit struck.</summary>
    public const string Struck = "target";

    internal const Roots Reads = Roots.Self | Roots.Item | Roots.Campaign | Roots.Area | Roots.Action;

    internal static readonly string[] Operations = ["damage", "heal", "kill", "revive", "set_attitude", "apply_condition", "remove_condition", "alter_stat", "check", "if"];

    private static readonly ListKind CellKind = new(new IntegerKind(), 2);

    private static readonly EnumKind FacingKind = new(["north", "east", "south", "west"]);

    /// <summary>The <c>target</c> field of a timed action.</summary>
    public static Field Target { get; } = new(
        "target",
        new ObjectKind(
        [
            new("shape", new EnumKind(Shapes), true, "Which cells, world volume, or members it reaches: line (straight ahead), lane (ahead within lanes), cone (ahead within cone_angle or grid cone), area (AoE ahead), sphere (3D spherical AoE within range/radius), or ally (a member of the actor's own body)."),
            new("range", new NumberKind(), false, "How far it reaches in grid cells or continuous 3D world units (required and > 0 for spatial shapes; omitted for ally)."),
            new("lanes", new IntegerKind(), false, "For lane and area: how many cells to either side of straight ahead (default 1)."),
            new("cone_angle", new NumberKind(), false, "For continuous 3D cone targeting: half-angle in degrees from the actor's yaw (default 45)."),
            new("radius", new NumberKind(), false, "For sphere AoE or splash projectiles: 3D blast radius in world units (defaults to range for sphere, 0 otherwise)."),
            new("elevation_tolerance", new NumberKind(), false, "For continuous 3D targeting: vertical elevation pitch tolerance in degrees (default 45)."),
            new("depth", new IntegerKind(), false, "How deep in its group's formation an actor may stand and still use it: the most members who can be struck that may stand straight ahead of it on its board (toward lower y; default: any). 0 needs nobody standing ahead, as for a short blade; 1 reaches past one, as a pike does. A member behind a fallen one reaches as if nobody stood there."),
            new("hits", new EnumKind(["foes", "any"]), false, "Which targets it aims at: for spatial shapes, foes (whom the actor is hostile to, and anyone else it is told to aim at who isn't a friend; default) or any body but the actor's own; for ally, standing members (default) or any member including downed ones (\"any\"). What the party's crosshair rests on, past any friends, counts as aimed at."),
            new("sight", new BooleanKind(), false, "Whether the actor must see the body it aims at (default true): no wall, no body that blocks sight and no smoke that hides it between them. A shot aimed along the way its shooter faces needs no one to be seen and strikes whoever stands there."),
            new("select", new EnumKind(Policies), false, "Which reachable body it aims at when no actor is named: nearest (fewest steps, then nearest straight ahead; default), farthest, or centre (nearest straight ahead, then fewest steps). Ties go to the body ID. The tactics.select_target hook may pick another."),
            new("cell_ms", new IntegerKind(), false, "A travelling shot (a bolt, an arrow): it leaves at the effect and crosses one cell every cell_ms milliseconds, striking the first body that blocks shots in the cell it enters. Without it (and without units_per_sec) the shot is hitscan: it strikes at once."),
            new("units_per_sec", new ExpressionKind(ExprType.Number, Reads), false, "Continuous 3D projectile launch speed in world units per second (> 0); accepts a number literal or an expression reading self, item, and action.charge."),
            new("gravity", new NumberKind(), false, "Optional downward gravitational acceleration along Z in world units/s² (>= 0; default 0 for straight-line projectiles)."),
            new("on_world_hit", new ReferenceKind("event"), false, "Optional event run when a continuous 3D projectile terminates on world geometry (walls/floors/ceilings); blast events without an explicit origin detonate at the impact point."),
            new("drop_item", new ReferenceKind("item"), false, "Optional item dropped at the world-hit location when a continuous 3D projectile strikes geometry (for example retrievable arrows)."),
            new("drop_break_chance", new NumberKind(), false, "Optional probability in [0, 1] (default 0) that drop_item breaks instead of dropping when striking geometry."),
            new("aim", new EnumKind(["auto", "crosshair"]), false, "How continuous 3D shots aim: \"auto\" (default: shape cone/line target selection) or \"crosshair\" (true 3D raycast from the actor's eye along (yaw, pitch) against world geometry and body bounding cylinders)."),
            new("require_target", new BooleanKind(), false, "Whether starting this action requires an acquired target in reach (default true). Set false for free-fire weapons that spend ammo, emit noise, and fire along the crosshair/facing ray even into open space or walls."),
            new("vertical_assist_deg", new NumberKind(), false, "Optional vertical auto-aim assist half-angle in degrees (0 to 90, default 0): when a shootable body lies along the yaw ray within ±vertical_assist_deg of the crosshair pitch with unobstructed LOS, snaps the shot pitch onto that body's vertical center."),
            new("pellets", new IntegerKind(), false, "Number of independent pellets/rays fired per shot (>= 1, default 1). Each pellet draws deterministic spread offsets via ITalesRandom and resolves hits independently."),
            new("spread_deg", new NumberKind(), false, "Horizontal half-spread angle in degrees (>= 0, default 0) for multi-pellet or imprecise shots."),
            new("spread_pitch_deg", new NumberKind(), false, "Vertical half-spread angle in degrees (>= 0, default 0) for multi-pellet or imprecise shots."),
        ]),
        false,
        "What the action aims at. It is aimed when it starts (`act <action> [actor] at <body>` names the body) and strikes at the effect: a line from the actor's cell to the aimed body's strikes the first body that blocks shots on the way (which may not be the one aimed at). Without target, the action aims at nothing.");

    /// <summary>The <c>hit</c> field: operations on the party member a hit strikes.</summary>
    public static Field Hit { get; } = new(
        "hit",
        new ListKind(new OperationKind(Reads, Operations)),
        false,
        "Operations run on the party member the shot strikes when it strikes the party (self is that member): its damage. A hit on another body runs only on_hit.");

    /// <summary>The <c>on_hit</c> field: an event run when the shot strikes a body.</summary>
    public static Field OnHit { get; } = new(
        "on_hit",
        new ReferenceKind("event"),
        false,
        "An event run when the shot strikes a body, after hit. A knockback or interrupt event in it whose body is \"target\" acts on the body struck.");

    /// <summary>The <c>blocks</c> field of a body.</summary>
    public static Field BodyBlocks { get; } = new(
        "blocks",
        new ListKind(new EnumKind(["sight", "shots"])),
        false,
        "What it stops when it stands between two cells: sight (nothing behind it is seen past it), shots (a shot crossing its cell strikes it). Default both; [] for a body nothing stops at, [\"shots\"] for a low one that is seen over.");

    /// <summary>A <c>blast</c> event: 3D LOS-occluded AoE explosion with distance falloff and FIFO chain detonation.</summary>
    public static DefinitionType Blast { get; } = new(
        "blast",
        "Triggers a 3D LOS-occluded area-of-effect blast (for example an exploding barrel, grenade, or fireball) with linear or flat distance falloff, armor absorption, and bounded FIFO chain detonation when struck bodies are defeated. "
        + "With a charge, in an area with flows.blasts, its front runs through the rooms instead and hurts, throws and breaks what it comes to, some moments later.",
        [
            new("origin", new ListKind(new NumberKind(), 3), false, "Optional world-space [x, y, z] blast center; when omitted, defaults to the most recently defeated or struck tactical body's position, else the party's position."),
            new("radius", new NumberKind(), true, "Blast radius in world units (> 0). Where the charge goes off, how far fallen pieces are woken."),
            Flows.BlastCharge.Field,
            new("damage", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Base damage expression applied at the center (for example \"128\" or \"6d6\")."),
            new("track", new ReferenceKind("track"), false, "Optional track damaged by the blast (defaults to the ruleset's primary combat track)."),
            new("damage_type", new TextKind(), false, "Optional damage type tag (for example \"explosive\" or \"fire\")."),
            new("falloff", new EnumKind(["linear", "none"]), false, "Distance falloff curve: \"linear\" (default: floor(damage * (1 - dist/radius))) or \"none\" (full damage throughout radius)."),
            new("sight", new BooleanKind(), false, "Whether unobstructed 3D CastSegment line of sight from origin to each body center is required (default true)."),
            new("hits_self", new BooleanKind(), false, "Whether the origin/party body may also be struck by the blast (default true)."),
            new("operations", new ListKind(new OperationKind(Reads, Operations)), false, "Optional additional operations run on each affected creature."),
            new("text", new TextKind(), false, "Optional narration emitted when the blast detonates."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "barrel_boom", "kind": "blast", "radius": 4.0, "damage": "128", "damage_type": "explosive", "falloff": "linear", "sight": true, "hits_self": true }""");

    /// <summary>A <c>projectile</c> event: a shot with no actor (a dart trap), from a cell toward a facing.</summary>
    public static DefinitionType Projectile { get; } = new(
        "projectile",
        "Looses a shot in the current tactical area from a cell toward a facing (a dart trap, a falling stone): it crosses one cell every cell_ms milliseconds and strikes the first body that blocks shots in a cell it enters, or stops at a wall or after range cells.",
        [
            new("from", CellKind, true, "The cell it starts in [x, y]; it strikes nothing there."),
            new("direction", FacingKind, true, "Which way it flies."),
            new("range", new IntegerKind(), true, "How many cells it crosses at most (at least 1)."),
            new("cell_ms", new IntegerKind(), true, "Milliseconds per cell (at least 1)."),
            new("hit", new ListKind(new OperationKind(Reads, Operations)), false, "Operations run on the party member it strikes, when it strikes the party (self is that member)."),
            new("on_hit", new ReferenceKind("event"), false, "An event run when it strikes a body, after hit; \"target\" names the body struck in its knockback or interrupt events."),
            new("text", new TextKind(), false, "Narration first."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "dart_trap", "kind": "projectile", "from": [0, 3], "direction": "north", "range": 4, "cell_ms": 100, "text": "Something clicks in the wall.", "hit": [ { "op": "damage", "amount": "2" } ] }""");

    internal static void Register(DomainRegistration domain)
    {
        domain.ReadCheck(TacticsActionTypes.TimedAction.Name, null, "timed_action.target", CheckTarget);
        domain.ReadCheck("event", Projectile.Name, "event.projectile", CheckProjectile);
        domain.ReadCheck("event", Blast.Name, "event.blast", Flows.Blows.CheckCharge);
        domain.Kind(new DefinitionKind("event", Projectile, LooseProjectile));
        domain.Kind(new DefinitionKind("event", Blast, RunBlast));
        domain.Fact("blast", "A 3D LOS-occluded blast detonated at origin, reporting its radius and struck body IDs. With kilograms, a charge went off there whose front is still on its way: a blast_hit follows for each body it comes to.");
        domain.ClockStep(new ClockStep(ClockPhase.Movement, "tactics.fly", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.EndMs - tick.StepMs)?.Fly(tick.EndMs)));
        domain.Fact("action_aimed", "An actor's action aims at a body: when it starts, and again at the effect if the body it aimed at is out of reach.");
        domain.Fact("action_missed", "An actor's action struck nothing at its effect: no body in reach (no target), or a wall in the way (wall).");
        domain.Fact("body_hit", "A shot or blow struck a body (the party: which member) at at_ms: by which body and actor, with which action, and the projectile if it travelled.");
        domain.Fact("projectile_motion", "A shot leaves its cell at start_ms and would reach the last cell of its flight (to) duration_ms later; a body_hit or projectile_stopped ends it, in the same step's facts as whatever replaces it.");
        domain.Fact("projectile_stopped", "A shot stopped without striking a body: at a wall, or at the end of its range.");
        domain.Fact("targets", "The bodies an actor's action reaches now, where each is relative to it, whether it is seen, and which one it would aim at (the targets command).");
        domain.Fact("sight", "Whether one body sees another, and what is in the way: a wall, a body that blocks sight or smoke (the sight command).");
        domain.HookPoint(TacticsHooks.SelectTarget);
        domain.Hook(TacticsHooks.SelectTarget, "tactics.select_target.data", "The action's data: the body its target.select policy picks.", (_, query) => new SelectTargetAnswer(query.ByData));
        foreach (ICommand command in TacticsCommands.Targeting)
        {
            domain.Command(command);
        }
    }

    /// <summary>Whether a body that isn't the party stands on (x, y) of <paramref name="area"/>: it weighs down a plate there (the party weighs as the party).</summary>
    public static bool BodyStandsAt(CampaignState state, IDefinitionLookup definitions, IDefinition area, int x, int y)
    {
        if (TacticsArea.Find(definitions, area.QualifiedId) is not TacticsArea setup
            || !TacticsDomain.StateOf(state.Domains).Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            return false;
        }

        return bodies.Values.Any(body => (body.X, body.Y) == (x, y) && body.Id != setup.Party?.Id);
    }

    private static void CheckTarget(IDefinition action, Action<string, string> report)
    {
        if (!action.Json.TryGetProperty("target", out JsonElement target))
        {
            foreach (string field in new[] { "hit", "on_hit" })
            {
                if (action.Json.TryGetProperty(field, out _))
                {
                    report($"$.{field}", $"{field} runs when the action's shot strikes a body, so it needs a target.");
                }
            }

            return;
        }

        string shape = target.GetProperty("shape").GetString()!;
        if (shape != "ally" && !target.TryGetProperty("range", out _))
        {
            report("$.target.range", $"target.range is required for the {shape} shape (at least 1).");
        }

        if (target.TryGetProperty("range", out JsonElement rangeVal))
        {
            double minRange = shape == "ally" ? 0 : 0.1;
            if (rangeVal.GetDouble() < minRange)
            {
                report("$.target.range", shape == "ally"
                    ? "target.range is at least 0."
                    : "target.range is at least 1 cell on a grid (or >= 0.1 world units).");
            }
        }

        foreach ((string field, int min) in new[] { ("lanes", 0), ("depth", 0), ("cell_ms", 1) })
        {
            if (target.TryGetProperty(field, out JsonElement value) && value.GetInt32() < min)
            {
                report($"$.target.{field}", $"target.{field} is at least {min}.");
            }
        }

        if (target.TryGetProperty("units_per_sec", out JsonElement upsEl) && upsEl.ValueKind == JsonValueKind.Number && upsEl.GetDouble() <= 0)
        {
            report("$.target.units_per_sec", "target.units_per_sec must be > 0.");
        }

        if (target.TryGetProperty("gravity", out JsonElement gravEl) && gravEl.GetDouble() < 0)
        {
            report("$.target.gravity", "target.gravity must be >= 0.");
        }

        if (target.TryGetProperty("drop_break_chance", out JsonElement brkEl) && (brkEl.GetDouble() < 0 || brkEl.GetDouble() > 1))
        {
            report("$.target.drop_break_chance", "target.drop_break_chance must be in [0, 1].");
        }

        if (target.TryGetProperty("cone_angle", out JsonElement caEl) && (caEl.GetDouble() <= 0 || caEl.GetDouble() > 180))
        {
            report("$.target.cone_angle", "target.cone_angle must be in (0, 180] degrees.");
        }

        if (target.TryGetProperty("radius", out JsonElement radEl) && radEl.GetDouble() < 0)
        {
            report("$.target.radius", "target.radius must be >= 0.");
        }

        if (target.TryGetProperty("pellets", out JsonElement pelEl) && pelEl.GetInt32() < 1)
        {
            report("$.target.pellets", "target.pellets is at least 1.");
        }

        if (target.TryGetProperty("vertical_assist_deg", out JsonElement vaEl) && (vaEl.GetDouble() < 0 || vaEl.GetDouble() > 90))
        {
            report("$.target.vertical_assist_deg", "target.vertical_assist_deg must be in [0, 90] degrees.");
        }

        if (target.TryGetProperty("spread_deg", out JsonElement sdEl) && sdEl.GetDouble() < 0)
        {
            report("$.target.spread_deg", "target.spread_deg must be >= 0.");
        }

        if (target.TryGetProperty("spread_pitch_deg", out JsonElement spdEl) && spdEl.GetDouble() < 0)
        {
            report("$.target.spread_pitch_deg", "target.spread_pitch_deg must be >= 0.");
        }

        if (target.TryGetProperty("lanes", out _) && shape is not ("lane" or "area"))
        {
            report("$.target.lanes", "lanes is for the lane and area shapes only.");
        }

        if ((target.TryGetProperty("cell_ms", out _) || target.TryGetProperty("units_per_sec", out _)) && shape is "area" or "sphere" or "ally")
        {
            report(target.TryGetProperty("cell_ms", out _) ? "$.target.cell_ms" : "$.target.units_per_sec", $"Projectile travel is for line, lane and cone shots, not {shape}.");
        }
    }

    private static void CheckProjectile(IDefinition evt, Action<string, string> report)
    {
        foreach (string field in new[] { "range", "cell_ms" })
        {
            if (evt.Json.GetProperty(field).GetInt32() < 1)
            {
                report($"$.{field}", $"{field} is at least 1.");
            }
        }
    }

    private static IDefinition? LooseProjectile(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (DefinitionJson.Text(evt, "text") is string text)
        {
            context.Emit(new Kernel.Facts.TextFact(text));
        }

        TacticsState state = TacticsDomain.StateOf(context.State);
        if (TacticalWorld.Open(campaign, state.Now(campaign.Campaign.Clock)) is TacticalWorld world)
        {
            JsonElement from = evt.Json.GetProperty("from");
            Facings.TryParse(DefinitionJson.Text(evt, "direction")!, out Facing direction);
            world.Loose((Definition)evt, (from[0].GetInt32(), from[1].GetInt32()), direction, evt.Json.GetProperty("range").GetInt32(), evt.Json.GetProperty("cell_ms").GetInt32());
        }

        return campaign.Next((Definition)evt, "$.next");
    }

    private static IDefinition? RunBlast(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (DefinitionJson.Text(evt, "text") is string text)
        {
            context.Emit(new Kernel.Facts.TextFact(text));
        }

        TacticsState state = TacticsDomain.StateOf(context.State);
        if (TacticalWorld.Open(campaign, state.Now(campaign.Campaign.Clock)) is TacticalWorld world)
        {
            world.ExecuteBlast((Definition)evt);
        }
        else
        {
            Flows.Blows.SetOffWithoutBodies(campaign, (Definition)evt);
        }

        return campaign.Next((Definition)evt, "$.next");
    }
}

/// <summary>An action's target shape, read from its <c>target</c>.</summary>
public sealed record TargetShape(
    string Shape,
    double Range,
    int Lanes,
    int? Depth,
    bool Foes,
    bool Sight,
    string Select,
    int? CellMs,
    double ConeAngle = 45.0,
    double Radius = 0.0,
    double ElevationTolerance = 45.0,
    double? UnitsPerSec = null,
    bool HasUnitsPerSec = false,
    string Aim = "auto",
    bool RequireTarget = true,
    double VerticalAssistDeg = 0.0,
    int Pellets = 1,
    double SpreadDeg = 0.0,
    double SpreadPitchDeg = 0.0,
    double Gravity = 0.0,
    double DropBreakChance = 0.0,
    bool HasOnWorldHit = false,
    bool HasDropItem = false)
{
    public static TargetShape? Of(IDefinition action)
    {
        if (!action.Json.TryGetProperty("target", out JsonElement target))
        {
            return null;
        }

        string shape = target.GetProperty("shape").GetString()!;
        double range = target.TryGetProperty("range", out JsonElement rangeEl) ? rangeEl.GetDouble() : (shape == "ally" ? 0 : 1);
        double radius = target.TryGetProperty("radius", out JsonElement radEl)
            ? radEl.GetDouble()
            : shape == "sphere" ? range : 0.0;
        bool hasUps = target.TryGetProperty("units_per_sec", out JsonElement upsEl);
        double? literalUps = hasUps && upsEl.ValueKind == JsonValueKind.Number ? upsEl.GetDouble() : null;
        return new TargetShape(
            shape,
            range,
            target.TryGetProperty("lanes", out JsonElement lanes) ? lanes.GetInt32() : 1,
            target.TryGetProperty("depth", out JsonElement depth) ? depth.GetInt32() : null,
            !target.TryGetProperty("hits", out JsonElement hits) || hits.GetString() == "foes",
            !target.TryGetProperty("sight", out JsonElement sight) || sight.GetBoolean(),
            target.TryGetProperty("select", out JsonElement select) ? select.GetString()! : "nearest",
            target.TryGetProperty("cell_ms", out JsonElement cellMs) ? cellMs.GetInt32() : null,
            ConeAngle: target.TryGetProperty("cone_angle", out JsonElement caEl) ? caEl.GetDouble() : 45.0,
            Radius: radius,
            ElevationTolerance: target.TryGetProperty("elevation_tolerance", out JsonElement etEl) ? etEl.GetDouble() : 45.0,
            UnitsPerSec: literalUps,
            HasUnitsPerSec: hasUps,
            Aim: target.TryGetProperty("aim", out JsonElement aimEl) ? aimEl.GetString()! : "auto",
            RequireTarget: !target.TryGetProperty("require_target", out JsonElement reqEl) || reqEl.GetBoolean(),
            VerticalAssistDeg: target.TryGetProperty("vertical_assist_deg", out JsonElement vaEl) ? vaEl.GetDouble() : 0.0,
            Pellets: target.TryGetProperty("pellets", out JsonElement pelEl) ? Math.Max(1, pelEl.GetInt32()) : 1,
            SpreadDeg: target.TryGetProperty("spread_deg", out JsonElement sdEl) ? Math.Max(0.0, sdEl.GetDouble()) : 0.0,
            SpreadPitchDeg: target.TryGetProperty("spread_pitch_deg", out JsonElement spdEl) ? Math.Max(0.0, spdEl.GetDouble()) : 0.0,
            Gravity: target.TryGetProperty("gravity", out JsonElement gravEl) ? Math.Max(0.0, gravEl.GetDouble()) : 0.0,
            DropBreakChance: target.TryGetProperty("drop_break_chance", out JsonElement brkEl) ? Math.Clamp(brkEl.GetDouble(), 0.0, 1.0) : 0.0,
            HasOnWorldHit: target.TryGetProperty("on_world_hit", out _),
            HasDropItem: target.TryGetProperty("drop_item", out _));
    }

    public bool IsCrosshair => string.Equals(Aim, "crosshair", StringComparison.Ordinal);

    public int RangeCells => Math.Max(0, (int)Math.Ceiling(Range));

    public bool IsAlly => Shape == "ally";

    public bool IsArea => Shape is "area" or "sphere";

    public bool IsSphere => Shape == "sphere";

    /// <summary>Whether a cell <paramref name="ahead"/> cells ahead and <paramref name="side"/> to the side is inside the shape.</summary>
    public bool Reaches(int ahead, int side)
    {
        if (IsAlly)
        {
            return false;
        }

        if (IsSphere)
        {
            return Math.Abs(ahead) + Math.Abs(side) <= RangeCells;
        }

        if (ahead < 1 || ahead > RangeCells)
        {
            return false;
        }

        return Shape switch
        {
            "line" => side == 0,
            "lane" or "area" => Math.Abs(side) <= Lanes,
            _ => Math.Abs(side) <= ahead,
        };
    }
}
