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
    /// <summary>The target shapes, facing-relative (plus ally for a member of the actor's own body).</summary>
    public static IReadOnlyList<string> Shapes { get; } = ["line", "lane", "cone", "area", "ally"];

    /// <summary>The data selection policies.</summary>
    public static IReadOnlyList<string> Policies { get; } = ["nearest", "farthest", "centre"];

    /// <summary>A body that names this in a knockback or interrupt event means the body a hit struck.</summary>
    public const string Struck = "target";

    private const Roots Reads = Roots.Self | Roots.Item | Roots.Campaign | Roots.Area;

    private static readonly string[] Operations = ["damage", "heal", "apply_condition", "remove_condition", "alter_stat", "check", "if"];

    private static readonly ListKind CellKind = new(new IntegerKind(), 2);

    private static readonly EnumKind FacingKind = new(["north", "east", "south", "west"]);

    /// <summary>The <c>target</c> field of a timed action.</summary>
    public static Field Target { get; } = new(
        "target",
        new ObjectKind(
        [
            new("shape", new EnumKind(Shapes), true, "Which cells or members it reaches: line (straight ahead), lane (ahead, within lanes cells to either side), cone (ahead, as far to the side as it is ahead), area (ahead within range and lanes to either side, striking every standing member in the reached cells), or ally (a member of the actor's own body)."),
            new("range", new IntegerKind(), false, "How many cells ahead it reaches (required and at least 1 for line, lane, cone and area; omitted for ally)."),
            new("lanes", new IntegerKind(), false, "For lane and area: how many cells to either side of straight ahead (default 1)."),
            new("depth", new IntegerKind(), false, "How deep in its group's formation an actor may stand and still use it: the most members who can be struck that may stand straight ahead of it on its board (toward lower y; default: any). 0 needs nobody standing ahead, as for a short blade; 1 reaches past one, as a pike does. A member behind a fallen one reaches as if nobody stood there."),
            new("hits", new EnumKind(["foes", "any"]), false, "Which targets it aims at: for spatial shapes, foes (another faction; default) or any body but the actor's own; for ally, standing members (default) or any member including downed ones (\"any\")."),
            new("sight", new BooleanKind(), false, "Whether the actor must see the body it aims at (default true): no wall and no body that blocks sight between them."),
            new("select", new EnumKind(Policies), false, "Which reachable body it aims at when no actor is named: nearest (fewest steps, then nearest straight ahead; default), farthest, or centre (nearest straight ahead, then fewest steps). Ties go to the body ID. The tactics.select_target hook may pick another."),
            new("cell_ms", new IntegerKind(), false, "A travelling shot (a bolt, an arrow): it leaves at the effect and crosses one cell every cell_ms milliseconds, striking the first body that blocks shots in the cell it enters. Without it the shot is hitscan: it strikes at once."),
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
        domain.Kind(new DefinitionKind("event", Projectile, LooseProjectile));
        domain.ClockStep(new ClockStep(ClockPhase.Movement, "tactics.fly", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.Step * tick.StepMs)?.Fly(tick.EndMs)));
        domain.Fact("action_aimed", "An actor's action aims at a body: when it starts, and again at the effect if the body it aimed at is out of reach.");
        domain.Fact("action_missed", "An actor's action struck nothing at its effect: no body in reach (no target), or a wall in the way (wall).");
        domain.Fact("body_hit", "A shot or blow struck a body (the party: which member) at at_ms: by which body and actor, with which action, and the projectile if it travelled.");
        domain.Fact("projectile_motion", "A shot leaves its cell at start_ms and would reach the last cell of its flight (to) duration_ms later; a body_hit or projectile_stopped ends it, in the same step's facts as whatever replaces it.");
        domain.Fact("projectile_stopped", "A shot stopped without striking a body: at a wall, or at the end of its range.");
        domain.Fact("targets", "The bodies an actor's action reaches now, where each is relative to it, whether it is seen, and which one it would aim at (the targets command).");
        domain.Fact("sight", "Whether one body sees another, and what is in the way: a wall or a body that blocks sight (the sight command).");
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

        return bodies.Values.Any(body => (body.X, body.Y) == (x, y) && setup.Placement(body.Id) is { Party: false });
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

        foreach ((string field, int min) in new[] { ("range", shape == "ally" ? 0 : 1), ("lanes", 0), ("depth", 0), ("cell_ms", 1) })
        {
            if (target.TryGetProperty(field, out JsonElement value) && value.GetInt32() < min)
            {
                report($"$.target.{field}", $"target.{field} is at least {min}.");
            }
        }

        if (target.TryGetProperty("lanes", out _) && shape is not ("lane" or "area"))
        {
            report("$.target.lanes", "lanes is for the lane and area shapes only.");
        }

        if (target.TryGetProperty("cell_ms", out _) && shape is "area" or "ally")
        {
            report("$.target.cell_ms", $"cell_ms is for line, lane and cone shots, not {shape}.");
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
}

/// <summary>An action's target shape, read from its <c>target</c>.</summary>
public sealed record TargetShape(string Shape, int Range, int Lanes, int? Depth, bool Foes, bool Sight, string Select, int? CellMs)
{
    public static TargetShape? Of(IDefinition action)
    {
        if (!action.Json.TryGetProperty("target", out JsonElement target))
        {
            return null;
        }

        string shape = target.GetProperty("shape").GetString()!;
        return new TargetShape(
            shape,
            target.TryGetProperty("range", out JsonElement range) ? range.GetInt32() : (shape == "ally" ? 0 : 1),
            target.TryGetProperty("lanes", out JsonElement lanes) ? lanes.GetInt32() : 1,
            target.TryGetProperty("depth", out JsonElement depth) ? depth.GetInt32() : null,
            !target.TryGetProperty("hits", out JsonElement hits) || hits.GetString() == "foes",
            !target.TryGetProperty("sight", out JsonElement sight) || sight.GetBoolean(),
            target.TryGetProperty("select", out JsonElement select) ? select.GetString()! : "nearest",
            target.TryGetProperty("cell_ms", out JsonElement cellMs) ? cellMs.GetInt32() : null);
    }

    public bool IsAlly => Shape == "ally";

    public bool IsArea => Shape == "area";

    /// <summary>Whether a cell <paramref name="ahead"/> cells ahead and <paramref name="side"/> to the side is inside the shape.</summary>
    public bool Reaches(int ahead, int side)
    {
        if (IsAlly || ahead < 1 || ahead > Range)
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
