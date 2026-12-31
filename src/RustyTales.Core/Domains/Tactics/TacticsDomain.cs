using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The real-time tactical domain on the logical grid: bodies that take time to
/// step, turn and dodge, reserve the cell they step into, share cells by slot
/// layouts and are pushed by knockback. It assumes no party: a tactics
/// definition may name one body as the party (or a single avatar), and every
/// other body stands still or walks a route. Rules about what a body is for
/// (combat, AI, formations) belong to later parts of the domain and to modules.
/// </summary>
public sealed class TacticsDomain : ITalesDomain
{
    /// <summary>The domain's saved state.</summary>
    public static TacticsSection Section { get; } = new();

    /// <summary>The continuous inputs <c>hold</c> takes for a party body, in the order they are tried.</summary>
    public static IReadOnlyList<string> HeldInputs { get; } = ["forward", "back", "strafe-left", "strafe-right", "left", "right"];

    /// <summary><c>{ "op": "step_body", "body": "party", "direction": "forward", "speed_ms": 150 }</c>.</summary>
    public static DefinitionType StepBodyOp { get; } = new(
        "step_body",
        "Starts a grid-legal timed step for a tactical body on the game clock, obeying walls, doors and occupancy (refusing via script_refused if blocked).",
        [
            new("body", new TextKind(), true, "The tactical body ID (such as \"party\")."),
            new("direction", new EnumKind(["forward", "back", "left", "right", "north", "east", "south", "west"]), true, "Direction to step: relative to body facing (forward/back/left/right) or cardinal (north/east/south/west)."),
            new("speed_ms", new IntegerKind(), false, "Optional step duration override in milliseconds (>= 1; defaults to the body's step_ms)."),
            new("ignore_lock", new BooleanKind(), false, "If true, bypasses tactics.may_move movement locks (for script-driven maneuvers like a charge that lock manual player movement)."),
        ],
        """{ "op": "step_body", "body": "party", "direction": "forward", "speed_ms": 150 }""");

    /// <summary><c>{ "op": "interrupt_action", "actor": "tale.ada" }</c>.</summary>
    public static DefinitionType InterruptActionOp { get; } = new(
        "interrupt_action",
        "Interrupts an actor's (or a whole body's) interruptible timed action in the current tactical area, as an order.",
        [
            new("actor", new TextKind(), false, "Who to interrupt: a character ID, or the ID of a body acting as itself."),
            new("body", new TextKind(), false, "Tactical body ID whose actors should be interrupted when actor is omitted."),
        ],
        """{ "op": "interrupt_action", "actor": "tale.ada" }""");

    /// <summary><c>{ "op": "set_tactics_pacing", "mode": "turn" }</c>.</summary>
    public static DefinitionType SetPacingOp { get; } = new(
        "set_tactics_pacing",
        "Switches live combat pacing between real time, recovery-ordered turns and simultaneous turns over the current tactical area.",
        [
            new("mode", new EnumKind(["turn", "simultaneous", "real_time", "toggle"]), true, "Target pacing mode: \"turn\" (one fighter at a time, by recovery), \"simultaneous\" (everyone is given an order, then all act at once), \"real_time\", or \"toggle\" (between real time and turns). A game starts in \"simultaneous\" when the ruleset's combat has turns \"simultaneous\", else in real time."),
        ],
        """{ "op": "set_tactics_pacing", "mode": "turn" }""");

    /// <summary><c>{ "op": "set_body_goal", "body": "party_member_chen", "goal": "nearest", "point_set": "cover" }</c>.</summary>
    public static DefinitionType SetBodyGoalOp { get; } = new(
        "set_body_goal",
        "Assigns or clears a continuous local-avoidance crowd movement goal on a non-party tactical body (persisted across save/load). Use goal \"auto\" to return control to the body's tactical_behavior.",
        [
            new("body", new TextKind(), true, "The tactical body ID (not the party body)."),
            new("goal", new EnumKind(["auto", "stand", "go", "go_and_face", "follow", "flee", "nearest"]), true, "Movement goal: auto (clear override), stand (hold position while stepping aside for passers-by), go (walk to pos), go_and_face (walk to pos and turn to yaw), follow (trail target_body along its path), flee (move away from target_body or pos), or nearest (route to cheapest reachable point in point_set)."),
            new("pos", new ListKind(new NumberKind(), 3), false, "World destination [x, y, z] in Tales coordinates (required for go and go_and_face; optional origin for flee)."),
            new("yaw", new NumberKind(), false, "Target clockwise facing yaw in degrees (0 north, 90 east) upon arrival for go_and_face."),
            new("target_body", new TextKind(), false, "Body ID to follow (defaults to party body for follow), flee from, or approach directly without braking around."),
            new("point_set", new TextKind(), false, "Named navigation point set ID (from tactics.nav_points or set_nav_points) for goal \"nearest\"."),
            new("distance", new NumberKind(), false, "Arrival radius in metres (default 0.45 for go/go_and_face/nearest; back distance default 1.5 for follow; safe distance default 6.0 for flee)."),
            new("right", new NumberKind(), false, "Lateral offset in metres to the right of target_body's path for goal \"follow\" (default 0)."),
            new("speed_scale", new NumberKind(), false, "Optional movement speed multiplier (> 0; default 1.0)."),
            new("at_full_speed", new BooleanKind(), false, "When true on go / go_and_face, brakes as late as acceleration allows instead of slowing smoothly near the point."),
            new("engage", new BooleanKind(), false, "Whether the body may still opportunistically act/shoot at visible hostile targets while carrying out this goal (default true)."),
            new("clear_on_arrive", new BooleanKind(), false, "When true, automatically clears the goal back to \"auto\" once arrived (after raising tactics.body_goal_arrived)."),
            new("ignore_nav_areas", new ListKind(new TextKind()), false, "Optional dynamic nav area IDs (from set_nav_area) that this body ignores while routing."),
        ],
        """{ "op": "set_body_goal", "body": "guard_1", "goal": "go_and_face", "pos": [8.5, 4.5, 0], "yaw": 180, "clear_on_arrive": true }""");

    /// <summary><c>{ "op": "set_nav_points", "id": "cover", "points": [[4.5, 6.5, 0], [8.5, 6.5, 0]] }</c>.</summary>
    public static DefinitionType SetNavPointsOp { get; } = new(
        "set_nav_points",
        "Registers, replaces, or clears a named set of 3D navigation destination points in the current tactical area for crowd nearest-point routing (persisted across save/load). Pass an empty points list to remove.",
        [
            new("id", new TextKind(), true, "Logical point set name in this area (e.g. \"cover\", \"flanks\", \"exits\")."),
            new("points", new ListKind(new ListKind(new NumberKind(), 3)), true, "List of [x, y, z] points in Tales world coordinates (empty list removes the set)."),
        ],
        """{ "op": "set_nav_points", "id": "cover", "points": [[4.5, 6.5, 0], [8.5, 6.5, 0]] }""");

    /// <summary><c>{ "op": "set_nav_area", "id": "firelane", "kind": "dear", "min": [4, 2, -1], "max": [10, 4, 2], "cost": 16 }</c>.</summary>
    public static DefinitionType SetNavAreaOp { get; } = new(
        "set_nav_area",
        "Creates, updates, or removes a named dynamic navigation cost or exclusion box in the current tactical area (persisted across save/load). Dear boxes raise path cost so walkers route around firelanes or hazards; closed and solid boxes block routes.",
        [
            new("id", new TextKind(), true, "Logical navigation area name in this area."),
            new("kind", new EnumKind(["dear", "closed", "solid", "remove"]), true, "Area kind: dear (multiplies traversal cost by cost), closed (impassable box), solid (rotated collision-like blocker), or remove (deletes this area)."),
            new("min", new ListKind(new NumberKind(), 3), false, "Minimum box corner [x, y, z] in Tales coordinates (required unless kind is \"remove\")."),
            new("max", new ListKind(new NumberKind(), 3), false, "Maximum box corner [x, y, z] in Tales coordinates (required unless kind is \"remove\")."),
            new("cost", new IntegerKind(), false, "Traversal cost multiplier for kind \"dear\" (>= 1; default 8)."),
            new("yaw", new NumberKind(), false, "Clockwise rotation in degrees around vertical center for kind \"solid\" (default 0)."),
        ],
        """{ "op": "set_nav_area", "id": "firelane", "kind": "dear", "min": [4, 2, -1], "max": [10, 4, 2], "cost": 16 }""");

    /// <summary><c>{ "op": "spawn_body", "body": "rules:skeleton_body", "character": "rules:skeleton", "pos": [12, 8, 0] }</c>.</summary>
    public static DefinitionType SpawnBodyOp { get; } = new(
        "spawn_body",
        "Spawns a runtime tactical body (wave reinforcement, ambush, pursuit unit, or hazard spawn) in the current tactical area and persists it across save/load.",
        [
            new("id", new TextKind(), false, "Optional explicit body ID (auto-generated as spawn_<n> when omitted)."),
            new("body", new ReferenceKind("body"), true, "The tactical body definition ID (module:id or local ID)."),
            new("name", new TextKind(), false, "Optional display name (defaults to the first character's or body's name)."),
            new("character", new ReferenceKind("character"), false, "Character definition ID to populate count copies when members is omitted."),
            new("count", new IntegerKind(), false, "Number of copies of character to spawn (>= 1; default 1)."),
            new("members", new ListKind(new TextKind()), false, "Optional list of character definition IDs forming the body's members."),
            new("pos", new ListKind(new NumberKind(), 3), false, "Optional continuous 3D world position [x, y, z] in Tales coordinates."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional grid cell [x, y] (used when pos is omitted)."),
            new("yaw", new NumberKind(), false, "Optional initial continuous yaw in degrees."),
            new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Optional initial grid facing (north, east, south, west)."),
            new("behavior", new ReferenceKind("tactical_behavior"), false, "Optional tactical_behavior definition ID."),
            new("on_defeat", new ReferenceKind("event"), false, "Optional event definition ID run when all members fall."),
            new("faction", new TextKind(), false, "Optional faction override (defaults to the body definition's faction or \"enemy\")."),
            new("corpse", new BooleanKind(), false, "Whether defeating this body leaves a corpse (default true)."),
            new("corpse_ttl_ms", new IntegerKind(), false, "Optional corpse lifetime in milliseconds."),
        ],
        """{ "op": "spawn_body", "id": "ambush_1", "body": "rules:skeleton_body", "character": "rules:skeleton", "count": 2, "pos": [12.5, 8.5, 0], "behavior": "rules:chaser" }""");

    /// <summary>An authored <c>spawn_body</c> event kind for spawning tactical bodies from campaign events.</summary>
    public static DefinitionType SpawnBodyEvent { get; } = new(
        "spawn_body",
        "Spawns a runtime tactical body in the current tactical area and persists it across save/load.",
        [
            .. SpawnBodyOp.Fields,
            new("text", new TextKind(), false, "Optional narration emitted when the body spawns."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "spawn_wave", "kind": "spawn_body", "body": "rules:skeleton_body", "character": "rules:skeleton", "at": [6, 4], "behavior": "rules:chaser" }""");

    public string Id => "tactics";

    public string Description => "Tactics on the grid, in a real-time or stepped area: bodies with timed steps, turns and dodges, reserved destination cells, facing, slot layouts for shared cells and knockback; actors' timed actions with windup, commit, effect and recovery, cooldowns, interrupts and follow-ups; the party's formation, with its screens, drafts and timed re-forming.";

    /// <summary>
    /// Binds each running action a save read to the item copy in the equipment slot it
    /// recorded, before anything in play can move that copy. Party actors are keyed by
    /// character ID; an actor with no such character keeps no item.
    /// </summary>
    internal static void BindItems(CampaignState state)
    {
        if (state.Domains.Find(Section) is not TacticsState tactics)
        {
            return;
        }

        foreach (TacticalBody body in tactics.Areas.Values.SelectMany(area => area.Values))
        {
            foreach ((string actor, ActorState acting) in body.Actors)
            {
                if (acting.Action?.Item is ItemBinding { Holder: null } binding)
                {
                    binding.Bind(state.Characters.AllCharacters.Find(actor));
                }
            }
        }
    }

    /// <summary>Whether <paramref name="actor"/> stands in a body here that is hostile to the party.</summary>
    internal static bool IsHostileToParty(CampaignRunner runner, ActiveActor actor) =>
        actor.HasBody
        && TacticsArea.Find(runner.Rules, runner.State.Area.QualifiedId) is TacticsArea setup
        && StateOf(runner.State.Domains) is TacticsState state
        && state.Areas.GetValueOrDefault(runner.State.Area.QualifiedId)?.GetValueOrDefault(actor.Id) is TacticalBody body
        && setup.ResolvePlacement(body.Id, state, runner.State) is BodyPlacement placement
        && setup.TowardParty(body, placement, runner.State) == Characters.Attitude.Hostile;

    public static TacticsState? Find(DomainState state) => state.Find(Section);

    public static TacticsState StateOf(DomainState state) => state.Get(Section);

    /// <summary>Where the active pointman stands in <see cref="CampaignState.Party"/>, from 0; the first member when nobody was chosen or who was has left.</summary>
    public static int ActiveLeaderIndex(CampaignState state) => LeaderIndex(state.Party, Find(state.Domains)?.ActiveLeaderId);

    internal static int LeaderIndex(IReadOnlyList<Characters.Character> party, string? leaderId)
    {
        for (int index = 0; index < party.Count; index++)
        {
            if (party[index].Id == leaderId)
            {
                return index;
            }
        }

        return 0;
    }

    /// <summary>Active pointman <see cref="Characters.Character"/> (defaults to <c>state.Party[0]</c>).</summary>
    public static Characters.Character? ActiveLeader(CampaignState state) =>
        state.Party.Count > 0 ? state.Party[ActiveLeaderIndex(state)] : null;

    /// <summary>
    /// Keeps tactical areas in step with where the party stands: drops any party body left
    /// in an area the party left, and opens the current area so its bodies, party body and
    /// members are placed before the first clock step or command.
    /// </summary>
    internal static void SyncArea(CampaignContext context)
    {
        if (context.State.Find(Section) is not TacticsState state)
        {
            return;
        }

        string current = context.Campaign.Area.QualifiedId;
        foreach ((string areaId, SortedDictionary<string, TacticalBody> bodies) in state.Areas)
        {
            if (areaId == current)
            {
                continue;
            }

            if (TacticsArea.Find(context.Definitions, areaId)?.Party is BodyPlacement oldParty)
            {
                bodies.Remove(oldParty.Id);
            }

            // Whoever stands there by themselves goes on by their schedule, and needs a body only where the party is.
            foreach (string person in bodies.Values.Where(body => body.IsPerson).Select(body => body.Id).ToList())
            {
                bodies.Remove(person);
            }
        }

        TacticalWorld.Open(context, state.Now(context.Campaign.Clock));
    }

    /// <summary>
    /// When the party's actors are all free again in the party's area: the latest end of the party
    /// body's motion and its members' timed actions in progress; null when none is busy (or the
    /// area has no party body).
    /// </summary>
    internal static long? PartyBusyUntil(CampaignContext context)
    {
        string areaId = context.Campaign.Area.QualifiedId;
        if (TacticsArea.Find(context.Definitions, areaId)?.Party is not BodyPlacement party
            || StateOf(context.State).Areas.GetValueOrDefault(areaId)?.GetValueOrDefault(party.Id) is not TacticalBody body)
        {
            return null;
        }

        long? until = StateOf(context.State).Pacing is { Phase: "landing" } pacing ? pacing.RoundEndsMs : null;
        until = body.Motion?.EndMs is long moving && !(until >= moving) ? moving : until;
        foreach (ActorState actor in body.Actors.Values)
        {
            if (actor.Action is RunningAction running && running.EndMs < long.MaxValue && (until is null || running.EndMs > until))
            {
                until = running.EndMs;
            }
        }

        return until;
    }

    /// <summary>Whether any actor in the current tactical area is holding a windup timed action waiting for <c>release</c>.</summary>
    internal static bool HasHoldingActor(CampaignState state)
    {
        if (Find(state.Domains) is not TacticsState tactics
            || !tactics.Areas.TryGetValue(state.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            return false;
        }

        return bodies.Values.Any(body => body.Actors.Values.Any(actor => actor.Action is { Holding: true, Phase: 0 }));
    }

    /// <summary>Whether the named <paramref name="actionId"/> in <paramref name="area"/> uses <c>hold_windup: true</c>.</summary>
    public static bool IsActionHoldWindup(RuleSet rules, Definition area, string? actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return false;
        }

        if (TacticsArea.Find(rules, area.QualifiedId)?.Party is BodyPlacement party)
        {
            TimedAction? match = TimedAction.Of(rules, party.Body).FirstOrDefault(a =>
                string.Equals(a.Definition.Id, actionId, StringComparison.Ordinal)
                || string.Equals(a.Definition.QualifiedId, actionId, StringComparison.Ordinal));
            if (match is not null)
            {
                return match.HoldWindup;
            }
        }

        if (rules.Find(TacticsActionTypes.TimedAction, actionId, out _, area.Module) is Definition def)
        {
            return def.Json.TryGetProperty("hold_windup", out JsonElement el) && el.GetBoolean();
        }

        return false;
    }

    /// <summary>
    /// Returns live windup hold state and charge fraction (<c>0..1</c>) for the active party leader
    /// (or first holding party actor) in the current tactical area.
    /// </summary>
    public static (bool Holding, double Charge) LeaderHoldState(CampaignRunner runner)
    {
        CampaignState state = runner.State;
        string areaId = state.Area.QualifiedId;
        if (Find(state.Domains) is not TacticsState tactics
            || !tactics.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies)
            || TacticsArea.Find(runner.Rules, areaId)?.Party is not BodyPlacement party
            || !bodies.TryGetValue(party.Id, out TacticalBody? partyBody))
        {
            return (false, 0.0);
        }

        RunningAction? holding = null;
        string? leaderId = ActiveLeader(state)?.Id;
        if (leaderId is not null
            && partyBody.Actors.TryGetValue(leaderId, out ActorState? leaderState)
            && leaderState.Action is { Holding: true, Phase: 0 } leaderHolding)
        {
            holding = leaderHolding;
        }
        else
        {
            holding = partyBody.Actors.Values
                .Select(a => a.Action)
                .FirstOrDefault(a => a is { Holding: true, Phase: 0 });
        }

        if (holding is null)
        {
            return (false, 0.0);
        }

        long heldMs = Math.Max(0L, state.Clock.PresentMs - holding.PhaseStartMs);
        double charge = holding.FullChargeMs > 0
            ? Math.Clamp((double)heldMs / holding.FullChargeMs, 0.0, 1.0)
            : 1.0;
        return (true, Math.Round(charge, 4));
    }

    /// <summary>
    /// Evaluates optional <c>timed_action.hold_move_speed_scale</c> across any party member
    /// currently holding a windup action in the active area (returns <c>1.0</c> when none).
    /// </summary>
    public static double ActiveHoldMoveSpeedScale(CampaignRunner runner)
    {
        CampaignState state = runner.State;
        string areaId = state.Area.QualifiedId;
        if (Find(state.Domains) is not TacticsState tactics
            || !tactics.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies)
            || TacticsArea.Find(runner.Rules, areaId)?.Party is not BodyPlacement party
            || !bodies.TryGetValue(party.Id, out TacticalBody? partyBody))
        {
            return 1.0;
        }

        double scale = 1.0;
        Evaluator? evaluator = null;
        foreach ((string actorName, ActorState actorState) in partyBody.Actors)
        {
            if (actorState.Action is not { Holding: true, Phase: 0 } running)
            {
                continue;
            }

            Definition? actionDef = runner.Rules.Find(TacticsActionTypes.TimedAction, running.Action, out _);
            if (actionDef is null || !actionDef.Json.TryGetProperty("hold_move_speed_scale", out _))
            {
                continue;
            }

            if (!runner.Rules.TryExpression(actionDef, "$.hold_move_speed_scale", out CompiledExpression? expr))
            {
                continue;
            }

            long heldMs = Math.Max(0L, state.Clock.PresentMs - running.PhaseStartMs);
            decimal charge = running.FullChargeMs > 0
                ? Math.Clamp((decimal)heldMs / running.FullChargeMs, 0m, 1m)
                : 1m;
            Character? ch = state.Characters.AllCharacters.Find(actorName);
            Creature? creature = ch?.ToCreature();
            ItemCopy? item = running.Item?.CurrentCopy;
            evaluator ??= new Evaluator(runner.Rules, null);
            Scope scope = runner.Operations.Scope(creature, null) with
            {
                Item = item,
                ActionCharge = charge,
                ActionHeldMs = heldMs,
            };
            decimal evaluated = evaluator.Evaluate(expr!, scope).Number;
            scale *= Math.Clamp((double)evaluated, 0.05, 2.0);
        }

        return scale;
    }

    public void Register(DomainRegistration domain)
    {
        domain.TargetProvider(new TacticsTargetProvider());
        domain.DefinitionType(TacticsTypes.SlotLayout);
        domain.DefinitionType(TacticsTypes.Body);
        domain.DefinitionType(TacticsTypes.Tactics);
        domain.DefinitionType(TacticsActionTypes.TimedAction);
        domain.ReadCheck(TacticsTypes.SlotLayout.Name, null, "slot_layout.slots", CheckLayout);
        domain.ReadCheck(TacticsTypes.Body.Name, null, "body.timing", CheckBody);
        domain.ReadCheck(TacticsTypes.Tactics.Name, null, "tactics.bodies", CheckTactics);
        domain.SetCheck("tactics.area", CheckAreas);
        domain.SetCheck("tactics.actions", CheckActions);
        domain.Kind(new DefinitionKind("event", TacticsTypes.Knockback, Knockback));
        domain.Kind(new DefinitionKind("event", TacticsActionTypes.Interrupt, InterruptEvent));
        domain.Kind(new DefinitionKind("event", SpawnBodyEvent, RunSpawnBodyEvent));
        domain.StateSection(Section);
        foreach (ICommand command in TacticsCommands.All)
        {
            domain.Command(command);
        }

        // A blow on the map defeats the party as it lands; this is for what no body did, such as a script's own damage.
        domain.ClockStep(new ClockStep(ClockPhase.Input, "tactics.party_fell", (context, _) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (TacticsArea.Find(campaign.Rules, campaign.Campaign.Area.QualifiedId) is not null)
            {
                campaign.Runner.PartyStatus.CheckNonCombatPartyDefeat(campaign.Dice, campaign.FactSink);
            }
        }));
        domain.ClockStep(new ClockStep(ClockPhase.Input, "tactics.held", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.EndMs - tick.StepMs)?.Held(tick.Held)));
        domain.ClockStep(new ClockStep(ClockPhase.Ai, "tactics.think", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.EndMs - tick.StepMs)?.Think()));
        domain.ClockStep(new ClockStep(ClockPhase.Ai, "tactics.routes", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.EndMs - tick.StepMs)?.WalkRoutes()));
        domain.ClockStep(new ClockStep(ClockPhase.Actions, "tactics.act", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.EndMs - tick.StepMs)?.Act(tick.EndMs)));
        domain.ClockStep(new ClockStep(ClockPhase.Movement, "tactics.move", (context, tick) => TacticalWorld.Open(CampaignContext.Of(context), tick.EndMs - tick.StepMs)?.Move(tick.EndMs)));
        domain.ClockActivity(new ClockActivityCheck("tactics.party_busy", context => PartyBusyUntil(CampaignContext.Of(context)) is not null));
        domain.ClockHold(new ClockHoldCheck("tactics.pacing", context =>
        {
            CampaignRunner runner = CampaignContext.Of(context).Runner;
            return !runner.InPacingAdvance && TacticsPacing.IsHoldingClock(runner);
        }));
        domain.ClockStep(new ClockStep(ClockPhase.Events, "tactics.meet", (context, _) => TacticsRounds.Meet(CampaignContext.Of(context))));
        // In simultaneous turns every action moves on at its exact moment, before whatever else is due then.
        domain.ClockWork(new ClockWork("tactics.moment", ClockPhase.Actions, context => TacticsRounds.NextMoment(CampaignContext.Of(context)), context =>
            TacticalWorld.Open(CampaignContext.Of(context), context.NowMs)?.PlayMoment(context.NowMs)));
        domain.ClockWork(new ClockWork("tactics.round_end", ClockPhase.Events, context => TacticsRounds.NextRoundEnd(CampaignContext.Of(context)), context =>
            TacticsRounds.EndRound(CampaignContext.Of(context))));
        domain.ClockWork(new ClockWork("tactics.corpse", ClockPhase.Effects, NextCorpseExpiry, context =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticalWorld.Open(campaign, context.NowMs)?.ExpireFallen(context.NowMs);
        }));
        domain.ClockWork(new ClockWork("tactics.respawn", ClockPhase.Effects, NextRespawn, context =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticalWorld.Open(campaign, context.NowMs);
        }));
        domain.Fact("body_motion", "A body starts a step, dodge, turn or knockback, or is displaced (moved aside at once from the cell the party takes): from and to (cell, facing, slots), start_ms and duration_ms in game milliseconds.");
        domain.Fact("body_arrived", "A body's step, dodge or turn committed at at_ms; it stands at its new cell, facing and slots.");
        domain.Fact("body_cancelled", "A body's motion was cut short before it committed (blocked, knockback, moved, displaced); it stays where it started.");
        domain.Fact("body_blocked", "A body walking a route waits for a cell another body holds, or a body in a continuous 3D area can't step because it is stuck inside solid geometry (reason says which); it stays where it is.");
        domain.Fact("bodies", "Where every body of the area stands, and what each is doing (the bodies command).");
        domain.Fact("action_phase", "An actor's timed action enters a phase (windup, commit, effect, recovery): start_ms and duration_ms in game milliseconds, and whether it is a follow-up.");
        domain.Fact("action_released", "An actor released a held windup at at_ms with its held duration and charge fraction (0 to 1).");
        domain.Fact("action_done", "An actor's timed action finished its recovery at at_ms.");
        domain.Fact("act_skipped", "act <action> all passed over an actor that lists the action but couldn't start it, with the reason act would have refused it.");
        domain.Fact("action_interrupted", "An actor's timed action was cut short in a phase (cause: action, knockback, event, order, item, or down when its member fell); it has no further effect.");
        domain.Fact("readiness", "What each actor is doing, and which of its actions it may start now or why not (the ready command).");
        domain.Fact("body_provoked", "A nearby faction ally was provoked into combat.");
        domain.Fact("corpse_dropped", "A defeated character body left a searchable corpse with loot.");
        domain.Fact("corpse_looted", "The party searched and looted a defeated character corpse.");
        domain.Fact("corpse_expired", "An unlooted corpse faded away on the game clock.");
        domain.Fact("area_respawned", "A tactical area respawned defeated encounters after multi-day absence.");
        domain.Fact("tactics_pacing", "Live combat pacing switched between real time, turns one by one and simultaneous turns, or advanced round/phase; in simultaneous turns' orders phase, current_actor names those still to be given one.");
        domain.Fact("round_order", "An order of a round of simultaneous turns was given, or was lost as it became impossible: reason says why, and what the fighter does instead.");
        domain.HookPoint(TacticsHooks.MayMove);
        domain.HookPoint(TacticsHooks.Interrupt);
        domain.HookPoint(TacticsHooks.FollowUp);
        domain.EventPoint(TacticsHooks.BodyMoved);
        domain.EventPoint(TacticsHooks.ActionCompleted);
        domain.EventPoint(TacticsHooks.WorldHit);
        domain.EventPoint(TacticsHooks.MemberDamaged);
        domain.EventPoint(TacticsHooks.BehaviorStateChanged);
        domain.EventPoint(TacticsHooks.BodyGoalArrived);
        domain.ScriptOperation(new ScriptOperation(StepBodyOp, ApplyStepBody));
        domain.ScriptOperation(new ScriptOperation(InterruptActionOp, ApplyInterruptAction));
        domain.ScriptOperation(new ScriptOperation(SetPacingOp, ApplySetPacing));
        domain.ScriptOperation(new ScriptOperation(SpawnBodyOp, ApplySpawnBody));
        domain.ScriptOperation(new ScriptOperation(SetBodyGoalOp, ApplySetBodyGoal));
        domain.ScriptOperation(new ScriptOperation(SetNavPointsOp, ApplySetNavPoints));
        domain.ScriptOperation(new ScriptOperation(SetNavAreaOp, ApplySetNavArea));
        domain.Hook(TacticsHooks.MayMove, "tactics.may_move.data", "Default movement rule: bodies may move unless a module script or domain hook locks movement.", (_, _) => new MayMoveAnswer(null));
        domain.Hook(TacticsHooks.Interrupt, "tactics.interrupt.data", "The action's data: cut short in a phase it lists as interruptible, by an action that lists it in interrupts.", (_, query) => new InterruptAnswer(query.ByData));
        domain.Hook(TacticsHooks.FollowUp, "tactics.follow_up.data", "The action's data: the first ready follow-up, in the order follow_ups lists them.", (_, query) => new FollowUpAnswer(query.Ready.Count > 0 ? query.Ready[0] : null));
        domain.ProjectionSlice(new ProjectionSlice("tactics", context => Project(CampaignContext.Of(context))));
        TacticsTargeting.Register(domain);
        TacticsFormations.Register(domain);
        TacticsBehaviors.Register(domain);
        TacticsMembers.Register(domain);
        TacticsSights.Register(domain);
        TacticsScriptQueries.Register(domain);
        AttitudeScripts.Register(domain);
        domain.CharacterView(new CharacterView("combat", "CharacterCombat", "The timed action it is running in a tactical area.",
        [
            new(new("busy", ExprType.Boolean, "Whether it is running a timed action."), (context, id) => ScriptArg.Of(ActionOf(context, id) is not null)),
            new(new("action", ExprType.Text, "Qualified ID of that action, or null.", Nullable: true), (context, id) => ActionOf(context, id) is RunningAction running ? ScriptArg.Of(running.Action) : ScriptArg.Null),
            new(new("phase", ExprType.Text, "Its phase (windup, commit, effect, recovery), or null.", Nullable: true), (context, id) => ActionOf(context, id) is RunningAction running ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
        ], (_, _) => true));
    }

    private static RunningAction? ActionOf(DomainContext context, string character) =>
        RpgScriptReads.FindPartyBody(CampaignContext.Of(context)) is TacticalBody body && body.Actors.TryGetValue(character, out ActorState? actor) ? actor.Action : null;

    private static ClockDeadline? NextCorpseExpiry(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        TacticsState? tactics = Find(context.State);
        if (tactics is null || TacticsArea.Find(context.Definitions, campaign.Campaign.Area.QualifiedId) is null)
        {
            return null;
        }

        long? earliest = null;
        foreach (FallenBody fallen in tactics.Fallen.Where(fallen => fallen.Area == campaign.Campaign.Area.QualifiedId))
        {
            earliest = earliest is null ? fallen.ExpiresAtMs : Math.Min(earliest.Value, fallen.ExpiresAtMs);
        }

        return earliest is long due ? new ClockDeadline(ClockTimeBasis.Simulation, due) : null;
    }

    private static ClockDeadline? NextRespawn(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string area = campaign.Campaign.Area.QualifiedId;
        TacticsArea? setup = TacticsArea.Find(context.Definitions, area);
        if (setup is null || setup.RespawnDays <= 0m || Find(context.State) is not TacticsState tactics
            || !tactics.Respawn.TryGetValue(area, out AreaRespawnState? respawn) || !respawn.Initialized)
        {
            return null;
        }

        long at = respawn.DueGameMs(setup.RespawnDays, campaign.Runner.Calendar);
        return new ClockDeadline(ClockTimeBasis.Calendar, at);
    }

    private static void ApplySpawnBody(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string? problem = SpawnBodyFromJson(campaign, json, owner: null);
        if (problem is not null)
        {
            throw new ScriptRefusedException(problem);
        }
    }

    private static void ApplySetBodyGoal(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        TacticsState tactics = StateOf(context.State);
        if (TacticalWorld.Open(campaign, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world)
        {
            throw new ScriptRefusedException("set_body_goal requires an active tactical area.");
        }

        string bodyId = json.GetProperty("body").GetString()!;
        string goalKind = json.GetProperty("goal").GetString()!;
        if (world.Body(bodyId) is not TacticalBody body)
        {
            throw new ScriptRefusedException($"set_body_goal: no tactical body '{bodyId}' in area '{campaign.Campaign.Area.QualifiedId}'.");
        }

        if (world.PlacementOf(body).Party)
        {
            throw new ScriptRefusedException("set_body_goal cannot be applied to the party body.");
        }

        if (goalKind == "auto")
        {
            body.ScriptGoal = null;
            body.CrowdArrivedEmitted = false;
            body.DesiredCrowdGoal = null;
            body.DesiredSpeedScale = 1.0;
            return;
        }

        SpatialVec3? pos = null;
        if (json.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
        {
            pos = new SpatialVec3(posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
        }

        double? yaw = json.TryGetProperty("yaw", out JsonElement yawEl) && yawEl.ValueKind == JsonValueKind.Number
            ? ContinuousAreaConfig.NormalizeYaw(yawEl.GetDouble())
            : null;
        string? targetBody = json.TryGetProperty("target_body", out JsonElement tbEl) && tbEl.ValueKind == JsonValueKind.String
            ? tbEl.GetString()
            : null;
        string? pointSet = json.TryGetProperty("point_set", out JsonElement psEl) && psEl.ValueKind == JsonValueKind.String
            ? psEl.GetString()
            : null;

        if (goalKind is "go" or "go_and_face" && pos is null)
        {
            throw new ScriptRefusedException($"set_body_goal: goal '{goalKind}' requires pos [x, y, z].");
        }

        if (goalKind == "go_and_face" && yaw is null)
        {
            throw new ScriptRefusedException("set_body_goal: goal 'go_and_face' requires yaw (degrees).");
        }

        if (goalKind == "nearest" && string.IsNullOrWhiteSpace(pointSet))
        {
            throw new ScriptRefusedException("set_body_goal: goal 'nearest' requires point_set.");
        }

        if (goalKind == "flee" && pos is null && string.IsNullOrWhiteSpace(targetBody))
        {
            throw new ScriptRefusedException("set_body_goal: goal 'flee' requires target_body or pos.");
        }

        if (goalKind == "follow" && string.IsNullOrWhiteSpace(targetBody))
        {
            targetBody = world.Setup.Party?.Id;
            if (string.IsNullOrWhiteSpace(targetBody))
            {
                throw new ScriptRefusedException("set_body_goal: goal 'follow' requires target_body when the area has no party body.");
            }
        }

        double defaultDist = goalKind switch
        {
            "follow" => 1.5,
            "flee" => 6.0,
            _ => 0.45,
        };
        double distance = json.TryGetProperty("distance", out JsonElement distEl) && distEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.0, distEl.GetDouble())
            : defaultDist;
        double right = json.TryGetProperty("right", out JsonElement rightEl) && rightEl.ValueKind == JsonValueKind.Number
            ? rightEl.GetDouble()
            : 0.0;
        double speedScale = json.TryGetProperty("speed_scale", out JsonElement spdEl) && spdEl.ValueKind == JsonValueKind.Number
            ? spdEl.GetDouble()
            : 1.0;
        if (speedScale <= 0.0)
        {
            throw new ScriptRefusedException("set_body_goal: speed_scale must be > 0.");
        }

        bool atFullSpeed = json.TryGetProperty("at_full_speed", out JsonElement fullEl) && fullEl.ValueKind == JsonValueKind.True;
        bool engage = !json.TryGetProperty("engage", out JsonElement engEl) || engEl.ValueKind != JsonValueKind.False;
        bool clearOnArrive = json.TryGetProperty("clear_on_arrive", out JsonElement clrEl) && clrEl.ValueKind == JsonValueKind.True;
        List<string>? ignoreAreas = null;
        if (json.TryGetProperty("ignore_nav_areas", out JsonElement igEl) && igEl.ValueKind == JsonValueKind.Array)
        {
            ignoreAreas = [];
            foreach (JsonElement item in igEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    ignoreAreas.Add(item.GetString()!);
                }
            }
        }

        body.ScriptGoal = new ScriptBodyGoal(
            goalKind,
            pos,
            yaw,
            targetBody,
            pointSet,
            distance,
            right,
            speedScale,
            atFullSpeed,
            engage,
            clearOnArrive,
            ignoreAreas);
        body.CrowdArrivedEmitted = false;
        body.FollowSettled = false;
        world.RefreshCrowdGoalFor(body);
    }

    private static void ApplySetNavPoints(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        TacticsState tactics = StateOf(context.State);
        string id = json.GetProperty("id").GetString()!;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ScriptRefusedException("set_nav_points: id must be non-empty.");
        }

        string areaId = campaign.Campaign.Area.QualifiedId;
        List<SpatialVec3> points = [];
        foreach (JsonElement pt in json.GetProperty("points").EnumerateArray())
        {
            points.Add(new SpatialVec3(pt[0].GetDouble(), pt[1].GetDouble(), pt[2].GetDouble()));
        }

        if (!tactics.NavPoints.TryGetValue(areaId, out SortedDictionary<string, List<SpatialVec3>>? areaSets))
        {
            areaSets = new SortedDictionary<string, List<SpatialVec3>>(StringComparer.Ordinal);
            tactics.NavPoints[areaId] = areaSets;
        }

        // Store even an empty list so scripts can clear an authored tactics.nav_points set.
        areaSets[id] = points;
        tactics.NavOverlaysRevision++;
    }

    private static void ApplySetNavArea(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        TacticsState tactics = StateOf(context.State);
        string id = json.GetProperty("id").GetString()!;
        string kind = json.GetProperty("kind").GetString()!;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ScriptRefusedException("set_nav_area: id must be non-empty.");
        }

        string areaId = campaign.Campaign.Area.QualifiedId;
        if (kind == "remove")
        {
            if (tactics.NavAreas.TryGetValue(areaId, out SortedDictionary<string, SavedNavArea>? existing))
            {
                existing.Remove(id);
                if (existing.Count == 0)
                {
                    tactics.NavAreas.Remove(areaId);
                }
            }

            tactics.NavOverlaysRevision++;
            return;
        }

        if (!json.TryGetProperty("min", out JsonElement minEl) || minEl.ValueKind != JsonValueKind.Array || minEl.GetArrayLength() != 3
            || !json.TryGetProperty("max", out JsonElement maxEl) || maxEl.ValueKind != JsonValueKind.Array || maxEl.GetArrayLength() != 3)
        {
            throw new ScriptRefusedException($"set_nav_area: kind '{kind}' requires min and max [x, y, z].");
        }

        SpatialVec3 rawMin = new(minEl[0].GetDouble(), minEl[1].GetDouble(), minEl[2].GetDouble());
        SpatialVec3 rawMax = new(maxEl[0].GetDouble(), maxEl[1].GetDouble(), maxEl[2].GetDouble());
        SpatialVec3 normMin = new(Math.Min(rawMin.X, rawMax.X), Math.Min(rawMin.Y, rawMax.Y), Math.Min(rawMin.Z, rawMax.Z));
        SpatialVec3 normMax = new(Math.Max(rawMin.X, rawMax.X), Math.Max(rawMin.Y, rawMax.Y), Math.Max(rawMin.Z, rawMax.Z));
        uint cost = 8;
        if (json.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Number)
        {
            int rawCost = costEl.GetInt32();
            if (rawCost < 1)
            {
                throw new ScriptRefusedException("set_nav_area: cost must be >= 1.");
            }

            cost = (uint)rawCost;
        }

        double yaw = json.TryGetProperty("yaw", out JsonElement yawEl) && yawEl.ValueKind == JsonValueKind.Number
            ? yawEl.GetDouble()
            : 0.0;

        if (!tactics.NavAreas.TryGetValue(areaId, out SortedDictionary<string, SavedNavArea>? areaNavs))
        {
            areaNavs = new SortedDictionary<string, SavedNavArea>(StringComparer.Ordinal);
            tactics.NavAreas[areaId] = areaNavs;
        }

        areaNavs[id] = new SavedNavArea(kind, normMin, normMax, cost, yaw);
        tactics.NavOverlaysRevision++;
    }

    private static IDefinition? RunSpawnBodyEvent(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (evt.Json.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            context.Emit(new TextFact(textEl.GetString()!));
        }

        string? problem = SpawnBodyFromJson(campaign, evt.Json, owner: (Definition)evt);
        if (problem is not null)
        {
            context.Emit(new RefusedFact(problem));
        }

        return campaign.Next((Definition)evt, "$.next");
    }

    private static string? SpawnBodyFromJson(CampaignContext campaign, JsonElement json, Definition? owner)
    {
        TacticsState tactics = StateOf(campaign.State);
        if (TacticalWorld.Open(campaign, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world)
        {
            return "there is no tactical area here to spawn a body in.";
        }

        RuleSet rules = campaign.Rules;
        string moduleHint = owner?.Module ?? campaign.Campaign.Area.Module;
        if (!json.TryGetProperty("body", out JsonElement bodyEl) || bodyEl.ValueKind != JsonValueKind.String)
        {
            return "spawn_body requires a \"body\" definition ID.";
        }

        Definition? bodyDef = owner is not null && rules.References.TryGetValue((owner, "$.body"), out Definition? refBody)
            ? refBody
            : rules.Find(TacticsTypes.Body, bodyEl.GetString()!, out _, moduleHint);
        if (bodyDef is null)
        {
            return $"spawn_body references unknown body '{bodyEl.GetString()}'.";
        }

        List<string> definitionIds = [];
        string? firstMemberName = null;
        if (json.TryGetProperty("members", out JsonElement membersEl) && membersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement mEl in membersEl.EnumerateArray())
            {
                string? mRef = mEl.ValueKind == JsonValueKind.String
                    ? mEl.GetString()
                    : mEl.ValueKind == JsonValueKind.Object && mEl.TryGetProperty("character", out JsonElement innerM) && innerM.ValueKind == JsonValueKind.String
                        ? innerM.GetString()
                        : null;
                if (string.IsNullOrWhiteSpace(mRef)) continue;
                Definition? mDef = rules.Find(DefinitionTypes.Character, mRef, out _, moduleHint);
                if (mDef is null)
                {
                    return $"spawn_body references unknown character '{mRef}'.";
                }

                firstMemberName ??= mDef.Name;
                definitionIds.Add(mDef.QualifiedId);
            }
        }
        else if (json.TryGetProperty("character", out JsonElement monEl) && monEl.ValueKind == JsonValueKind.String)
        {
            Definition? mDef = owner is not null && rules.References.TryGetValue((owner, "$.character"), out Definition? refMon)
                ? refMon
                : rules.Find(DefinitionTypes.Character, monEl.GetString()!, out _, moduleHint);
            if (mDef is null)
            {
                return $"spawn_body references unknown character '{monEl.GetString()}'.";
            }

            int count = json.TryGetProperty("count", out JsonElement countEl) && countEl.ValueKind == JsonValueKind.Number
                ? Math.Max(1, countEl.GetInt32())
                : 1;
            firstMemberName = mDef.Name;
            for (int i = 0; i < count; i++)
            {
                definitionIds.Add(mDef.QualifiedId);
            }
        }

        double x, y, z;
        bool hasContinuousPos = false;
        if (json.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
        {
            x = posEl[0].GetDouble();
            y = posEl[1].GetDouble();
            z = posEl[2].GetDouble();
            hasContinuousPos = true;
        }
        else if (json.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
        {
            int ax = atEl[0].GetInt32();
            int ay = atEl[1].GetInt32();
            if (world.IsContinuous)
            {
                x = ax + 0.5;
                y = ay + 0.5;
                z = campaign.Runner.Grid.GroundAt(campaign.Campaign.Area, x, y);
                hasContinuousPos = true;
            }
            else
            {
                x = ax;
                y = ay;
                z = 0;
            }
        }
        else
        {
            x = campaign.Campaign.X + (world.IsContinuous ? 0.5 : 0.0);
            y = campaign.Campaign.Y + (world.IsContinuous ? 0.5 : 0.0);
            z = world.IsContinuous ? campaign.Runner.Grid.GroundAt(campaign.Campaign.Area, x, y) : 0.0;
            hasContinuousPos = world.IsContinuous;
        }

        double yaw = json.TryGetProperty("yaw", out JsonElement yawEl) && yawEl.ValueKind == JsonValueKind.Number
            ? ContinuousAreaConfig.NormalizeYaw(yawEl.GetDouble())
            : 0.0;
        Facing facing = json.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String && Facings.TryParse(fEl.GetString()!, out Facing parsedF)
            ? parsedF
            : ContinuousAreaConfig.NearestFacing(yaw);
        if (!json.TryGetProperty("yaw", out _))
        {
            yaw = (int)facing * 90.0;
        }

        string? behaviorId = null;
        if (json.TryGetProperty("behavior", out JsonElement behEl) && behEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(behEl.GetString()))
        {
            Definition? behDef = owner is not null && rules.References.TryGetValue((owner, "$.behavior"), out Definition? refBeh)
                ? refBeh
                : rules.Find(TacticsBehaviors.Type, behEl.GetString()!, out _, moduleHint);
            if (behDef is null)
            {
                return $"spawn_body references unknown tactical_behavior '{behEl.GetString()}'.";
            }

            behaviorId = behDef.QualifiedId;
        }

        string? onDefeatId = null;
        if (json.TryGetProperty("on_defeat", out JsonElement odEl) && odEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(odEl.GetString()))
        {
            Definition? odDef = owner is not null && rules.References.TryGetValue((owner, "$.on_defeat"), out Definition? refOd)
                ? refOd
                : rules.Find(DefinitionTypes.Event, odEl.GetString()!, out _, moduleHint);
            if (odDef is null)
            {
                return $"spawn_body references unknown on_defeat event '{odEl.GetString()}'.";
            }

            onDefeatId = odDef.QualifiedId;
        }

        string faction = json.TryGetProperty("faction", out JsonElement facEl) && facEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(facEl.GetString())
            ? facEl.GetString()!
            : bodyDef.Json.TryGetProperty("faction", out JsonElement bodyFac) && bodyFac.ValueKind == JsonValueKind.String
                ? bodyFac.GetString()!
                : "enemy";
        string name = json.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!
            : firstMemberName ?? bodyDef.Name;
        bool corpse = !json.TryGetProperty("corpse", out JsonElement cEl) || cEl.ValueKind != JsonValueKind.False;
        int? corpseTtl = json.TryGetProperty("corpse_ttl_ms", out JsonElement ttlEl) && ttlEl.ValueKind == JsonValueKind.Number
            ? ttlEl.GetInt32()
            : null;
        string? explicitId = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString())
            ? idEl.GetString()
            : null;
        if (explicitId?.Trim().StartsWith(TacticsArea.CompanionBodyPrefix, StringComparison.Ordinal) == true)
        {
            return $"spawn_body can't use the ID '{explicitId}': IDs starting with '{TacticsArea.CompanionBodyPrefix}' are kept for the party's own bodies.";
        }

        DynamicBodyRecord rec = new(
            bodyDef.QualifiedId,
            name,
            faction,
            definitionIds,
            x,
            y,
            z,
            yaw,
            facing,
            hasContinuousPos,
            behaviorId,
            onDefeatId,
            corpseTtl,
            corpse);
        world.SpawnDynamicBody(rec, explicitId);
        return null;
    }

    private static void ApplyStepBody(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.State.Find(Section) is not TacticsState tactics
            || TacticalWorld.Open(campaign, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world)
        {
            throw new ScriptRefusedException("there is no tactical area here to step in.");
        }

        string body = json.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString()!
            : throw new ScriptValueException("step_body needs body, as text");
        string direction = json.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
            ? dirEl.GetString()!
            : throw new ScriptValueException("step_body needs direction, as text");
        int? speedMs = null;
        if (json.TryGetProperty("speed_ms", out JsonElement speedEl))
        {
            if (speedEl.ValueKind != JsonValueKind.Number || !speedEl.TryGetInt32(out int parsed))
            {
                throw new ScriptValueException("step_body speed_ms must be a whole number.");
            }

            speedMs = parsed;
        }

        bool ignoreLock = json.TryGetProperty("ignore_lock", out JsonElement ignoreEl) && ignoreEl.ValueKind == JsonValueKind.True;
        if ((TacticsCommands.RealTimeRefusal(campaign) ?? world.StepFromScript(body, direction, speedMs, ignoreLock)) is string refused)
        {
            throw new ScriptRefusedException(refused);
        }
    }

    private static void ApplyInterruptAction(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.State.Find(Section) is not TacticsState tactics
            || TacticalWorld.Open(campaign, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world)
        {
            throw new ScriptRefusedException("there is no tactical area here.");
        }

        string? actor = json.TryGetProperty("actor", out JsonElement actorEl) && actorEl.ValueKind == JsonValueKind.String
            ? actorEl.GetString()
            : null;
        string? body = json.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString()
            : null;
        if (world.InterruptFromScript(actor, body) is string refused)
        {
            throw new ScriptRefusedException(refused);
        }
    }

    private static void ApplySetPacing(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.State.Find(Section) is not TacticsState tactics
            || TacticalWorld.Open(campaign, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world)
        {
            throw new ScriptRefusedException("there is no tactical area here.");
        }

        string mode = json.TryGetProperty("mode", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString()!.ToLowerInvariant()
            : throw new ScriptValueException("set_tactics_pacing needs mode (\"turn\", \"simultaneous\", \"real_time\", or \"toggle\").");
        if (mode is not ("turn" or "simultaneous" or "real_time" or "toggle"))
        {
            throw new ScriptValueException($"invalid pacing mode '{mode}'.");
        }

        TacticsPacing.SetMode(world, campaign.Runner, mode, campaign.Dice!, campaign.FactSink);
    }

    private static JsonNode? Project(CampaignContext context)
    {
        string areaId = context.Campaign.Area.QualifiedId;
        if (!StateOf(context.State).Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies) || TacticsArea.Find(context.Definitions, areaId) is not TacticsArea setup)
        {
            return null;
        }

        TacticsState tacticsState = StateOf(context.State);
        TacticalWorld? readOnlyWorld = TacticalWorld.OpenReadOnly(context, tacticsState.Now(context.Campaign.Clock));
        ReadinessFact? readiness = readOnlyWorld?.PartyReadiness();
        TacticalBody? partyBody = setup.Party is BodyPlacement partyPlacementForSight
            && bodies.TryGetValue(partyPlacementForSight.Id, out TacticalBody? pb)
                ? pb
                : null;
        HashSet<string> vitalTrackIds = context.Rules.OfType(DefinitionTypes.Combat)
            .Select(combat => context.Rules.Reference(combat, "$.track").QualifiedId)
            .ToHashSet(StringComparer.Ordinal);
        double partyYawDeg = partyBody is null
            ? 0.0
            : (readOnlyWorld is not null ? readOnlyWorld.YawOf(partyBody) : (partyBody.Yaw ?? (int)partyBody.Facing * 90.0));
        SpatialVec3? partyWorldPos = partyBody is not null && readOnlyWorld is not null && readOnlyWorld.IsContinuous
            ? readOnlyWorld.WorldPosOf(partyBody)
            : null;
        double partyYawRad = partyYawDeg * (Math.PI / 180.0);
        double partyFwdX = Math.Sin(partyYawRad);
        double partyFwdY = -Math.Cos(partyYawRad);
        double partyRightX = Math.Cos(partyYawRad);
        double partyRightY = Math.Sin(partyYawRad);

        JsonArray list = [];
        foreach (TacticalBody body in bodies.Values)
        {
            BodyPlacement? placement = setup.ResolvePlacement(body.Id, tacticsState, context.Campaign);
            if (placement is null) continue;
            string disposition = Attitudes.Name(setup.TowardParty(body, placement, context.Campaign));
            JsonObject entry = new()
            {
                ["id"] = body.Id,
                ["name"] = placement.Name,
                ["party"] = placement.Party,
                ["faction"] = placement.Faction,
                ["disposition"] = disposition,
                ["hostile"] = !placement.Party && disposition == "hostile",
                ["x"] = body.X,
                ["y"] = body.Y,
                ["facing"] = Facings.Name(body.Facing),
                ["slots"] = new JsonArray(body.Slots.Select(slot => (JsonNode)slot).ToArray()),
            };
            if (body.HasWorldPose)
            {
                entry["pos"] = new JsonArray(body.WorldX!.Value, body.WorldY!.Value, body.WorldZ!.Value);
                entry["yaw"] = body.Yaw ?? 0.0;
            }

            if (!placement.Party && partyBody is not null && readOnlyWorld is not null)
            {
                bool inSight = readOnlyWorld.CanSeePartyTargetCached(partyBody, body);
                entry["inSight"] = inSight;
                double dx = partyWorldPos is SpatialVec3 pwp && body.HasWorldPose
                    ? body.WorldX!.Value - pwp.X
                    : (partyBody.HasWorldPose && body.HasWorldPose
                        ? body.WorldX!.Value - partyBody.WorldX!.Value
                        : body.X - partyBody.X);
                double dy = partyWorldPos is SpatialVec3 pwp2 && body.HasWorldPose
                    ? body.WorldY!.Value - pwp2.Y
                    : (partyBody.HasWorldPose && body.HasWorldPose
                        ? body.WorldY!.Value - partyBody.WorldY!.Value
                        : body.Y - partyBody.Y);
                double dz = partyWorldPos is SpatialVec3 pwp3 && body.HasWorldPose
                    ? body.WorldZ!.Value - pwp3.Z
                    : (partyBody.HasWorldPose && body.HasWorldPose
                        ? body.WorldZ!.Value - partyBody.WorldZ!.Value
                        : 0.0);
                double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                entry["distance"] = Math.Round(dist, 1);
                entry["bearing"] = RelativeBearing(dx, dy, partyFwdX, partyFwdY, partyRightX, partyRightY);
                if (dx * dx + dy * dy >= 0.01)
                {
                    double targetYaw = Math.Atan2(dx, -dy) * (180.0 / Math.PI);
                    double deltaYaw = ((targetYaw - partyYawDeg + 540.0) % 360.0) - 180.0;
                    entry["yawDelta"] = Math.Round(deltaYaw, 1);
                }

                (decimal curVital, decimal maxVital) = SumBodyVital(CampaignContext.Of(context), body, vitalTrackIds);
                if (maxVital > 0m)
                {
                    entry["vital"] = curVital;
                    entry["vitalMax"] = maxVital;
                }
            }

            if (placement.Flying)
            {
                entry["flying"] = true;
            }

            if (body.Provoked)
            {
                entry["provoked"] = true;
            }
            JsonArray actors = [];
            if (placement.Party && readOnlyWorld is not null)
            {
                IReadOnlyList<TimedAction> bodyActions = readOnlyWorld.ActionsOf(body);
                foreach (TacticalWorld.Actor worldActor in readOnlyWorld.ActorsOf(body))
                {
                    JsonObject actorEntry = new()
                    {
                        ["id"] = worldActor.Id,
                        ["name"] = worldActor.Name,
                    };
                    if (bodyActions.Count > 0)
                    {
                        List<string> eligibleIds = [];
                        List<string> readyIds = [];
                        ReadinessFact.Actor? readyInfo = readiness?.Actors.FirstOrDefault(a => a.Body == body.Id && a.Id == worldActor.Id);
                        foreach (TimedAction act in bodyActions)
                        {
                            if (!readOnlyWorld.IsEligible(worldActor, act, out _))
                            {
                                continue;
                            }

                            eligibleIds.Add(act.Definition.Id);
                            if (readyInfo?.Options.FirstOrDefault(o => o.Action == act.Id)?.Why is null)
                            {
                                readyIds.Add(act.Definition.Id);
                            }
                        }

                        actorEntry["actions"] = new JsonArray(eligibleIds.Select(id => (JsonNode)id).ToArray());
                        actorEntry["ready_actions"] = new JsonArray(readyIds.Select(id => (JsonNode)id).ToArray());
                    }

                    if (body.Actors.TryGetValue(worldActor.Id, out ActorState? actorState))
                    {
                        AppendActorRuntime(actorEntry, actorState);
                    }

                    actors.Add((JsonNode?)actorEntry);
                }
            }
            else
            {
                foreach ((string actorId, ActorState actor) in body.Actors)
                {
                    JsonObject actorEntry = new() { ["id"] = actorId };
                    AppendActorRuntime(actorEntry, actor);
                    actors.Add((JsonNode?)actorEntry);
                }
            }

            if (actors.Count > 0)
            {
                entry["actors"] = actors;
            }

            if (body.Motion is BodyMotion motion)
            {
                entry["motion"] = new JsonObject
                {
                    ["kind"] = motion.Kind,
                    ["x"] = motion.X,
                    ["y"] = motion.Y,
                    ["facing"] = Facings.Name(motion.Facing),
                    ["slots"] = new JsonArray(motion.Slots.Select(slot => (JsonNode)slot).ToArray()),
                    ["start_ms"] = motion.StartMs,
                    ["end_ms"] = motion.EndMs,
                };
            }

            list.Add((JsonNode?)entry);
        }

        SlotLayout layout = SlotLayout.For(context.Definitions, setup.Area, context.Campaign.Campaign);
        JsonArray partyActions = [];
        if (partyBody is not null
            && readOnlyWorld is not null
            && readiness is not null)
        {
            List<TacticalBody> playerBodies = [partyBody];
            foreach (TacticalBody candidate in bodies.Values)
            {
                if (candidate != partyBody
                    && TacticsArea.TryParseCompanionBodyId(candidate.Id, out _))
                {
                    playerBodies.Add(candidate);
                }
            }

            HashSet<string> playerBodyIds = playerBodies.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
            List<TacticalWorld.Actor> worldPartyActors = [];
            List<TimedAction> distinctActions = [];
            HashSet<string> seenActionIds = new(StringComparer.Ordinal);
            Dictionary<string, HashSet<string>> bodyActionIds = new(StringComparer.Ordinal);

            foreach (TacticalBody playerBody in playerBodies)
            {
                worldPartyActors.AddRange(readOnlyWorld.ActorsOf(playerBody));
                HashSet<string> allowedForBody = new(StringComparer.Ordinal);
                foreach (TimedAction candidateAction in readOnlyWorld.ActionsOf(playerBody))
                {
                    allowedForBody.Add(candidateAction.Id);
                    if (seenActionIds.Add(candidateAction.Id))
                    {
                        distinctActions.Add(candidateAction);
                    }
                }

                bodyActionIds[playerBody.Id] = allowedForBody;
            }

            List<ReadinessFact.Actor> partyActors = readiness.Actors.Where(a => playerBodyIds.Contains(a.Body)).ToList();
            foreach (TimedAction action in distinctActions)
            {
                List<string> eligibleActors = [];
                List<string> readyActors = [];
                List<TacticalWorld.Actor> readyWorldActors = [];
                string? firstCapReason = null;
                string? firstReadyReason = null;
                foreach (TacticalWorld.Actor worldActor in worldPartyActors)
                {
                    if (!bodyActionIds.TryGetValue(worldActor.Body.Id, out HashSet<string>? bodyActions)
                        || !bodyActions.Contains(action.Id))
                    {
                        continue;
                    }

                    bool isEligible = readOnlyWorld.IsEligible(worldActor, action, out string? capReason);
                    if (isEligible)
                    {
                        eligibleActors.Add(worldActor.Name);
                    }
                    else
                    {
                        firstCapReason ??= capReason;
                    }

                    ReadinessFact.Actor? readyInfo = partyActors.FirstOrDefault(a => a.Id == worldActor.Id);
                    ReadinessFact.Option? option = readyInfo?.Options.FirstOrDefault(o => o.Action == action.Id);
                    if (option is null)
                    {
                        continue;
                    }

                    if (option.Why is null)
                    {
                        readyActors.Add(worldActor.Name);
                        readyWorldActors.Add(worldActor);
                    }
                    else if (isEligible)
                    {
                        firstReadyReason ??= option.Why;
                    }
                    else
                    {
                        firstCapReason ??= option.Why;
                    }
                }

                string? failureReason = eligibleActors.Count > 0
                    ? firstReadyReason ?? firstCapReason
                    : firstCapReason ?? firstReadyReason;

                JsonObject actionJson = new()
                {
                    ["id"] = action.Definition.Id,
                    ["qualified_id"] = action.Id,
                    ["name"] = action.Name,
                    ["command"] = $"act {action.Definition.Id} all",
                    ["available"] = readyActors.Count > 0,
                    ["eligible_actors"] = new JsonArray(eligibleActors.Select(name => (JsonNode)name).ToArray()),
                    ["eligible_count"] = eligibleActors.Count,
                    ["ready_actors"] = new JsonArray(readyActors.Select(name => (JsonNode)name).ToArray()),
                    ["ready_count"] = readyActors.Count,
                    ["total_count"] = worldPartyActors.Count,
                };
                if (action.Target is TargetShape shape)
                {
                    actionJson["target_shape"] = shape.Shape;
                    if (shape.Range > 0)
                    {
                        actionJson["range"] = Math.Round(shape.Range, 2);
                    }

                    if (readyWorldActors.Count > 0)
                    {
                        List<string> reachableTargets = readyWorldActors
                            .SelectMany(readyActor => readOnlyWorld.Reaches(readyActor, shape))
                            .Where(reach => reach.Seen || !shape.Sight)
                            .Select(reach => reach.Body.Id)
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        actionJson["targets"] = new JsonArray(reachableTargets.Select(id => (JsonNode)id).ToArray());
                    }
                }

                if (readyActors.Count == 0 && failureReason is not null)
                {
                    actionJson["reason"] = failureReason;
                }

                partyActions.Add((JsonNode?)actionJson);
            }
        }

        JsonObject result = new()
        {
            ["area"] = areaId,
            ["slots"] = new JsonArray(layout.Slots.Select(slot => (JsonNode)new JsonObject { ["id"] = slot.Id, ["x"] = slot.X, ["y"] = slot.Y }).ToArray()),
            ["bodies"] = list,
        };
        if (partyActions.Count > 0)
        {
            result["actions"] = partyActions;
        }

        List<Projectile> areaProjectiles = tacticsState.Projectiles.Where(p => p.Area == areaId).ToList();
        if (areaProjectiles.Count > 0)
        {
            JsonArray projArray = [];
            foreach (Projectile proj in areaProjectiles)
            {
                double px = proj.Continuous ? proj.PosX : (proj.Next < proj.Path.Count ? proj.Path[proj.Next].X : proj.FromX);
                double py = proj.Continuous ? proj.PosY : (proj.Next < proj.Path.Count ? proj.Path[proj.Next].Y : proj.FromY);
                double pz = proj.Continuous ? proj.PosZ : 0.0;

                bool hostileProj = proj.FromEvent;
                if (proj.Body is string srcBodyId && setup.ResolvePlacement(srcBodyId, tacticsState, context.Campaign) is BodyPlacement srcPlacement)
                {
                    hostileProj = bodies.TryGetValue(srcBodyId, out TacticalBody? srcBody)
                        ? setup.TowardParty(srcBody, srcPlacement, context.Campaign) == Attitude.Hostile
                        : setup.FactionAttitude(srcPlacement.Faction, setup.Party?.Faction ?? Attitudes.PartyFaction) == Attitude.Hostile;
                }

                double dist = 0.0;
                bool inSight = true;
                bool incoming = false;
                if (partyBody is not null)
                {
                    double partyX = partyBody.HasWorldPose ? partyBody.WorldX!.Value : partyBody.X;
                    double partyY = partyBody.HasWorldPose ? partyBody.WorldY!.Value : partyBody.Y;
                    double partyZ = partyBody.HasWorldPose ? partyBody.WorldZ!.Value : 0.0;
                    double dx = px - partyX;
                    double dy = py - partyY;
                    double dz = pz - partyZ;
                    dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);

                    if (proj.Continuous && partyBody.HasWorldPose)
                    {
                        inSight = context.Runner.World.InSight(
                            new WorldPoint(areaId, partyX, partyY, partyZ + 1.2),
                            new WorldPoint(areaId, px, py, pz));
                        double toPartyX = -dx;
                        double toPartyY = -dy;
                        double horizLen = Math.Sqrt(toPartyX * toPartyX + toPartyY * toPartyY);
                        double headingDot = horizLen > 1e-4 ? (proj.DirX * toPartyX + proj.DirY * toPartyY) / horizLen : 1.0;
                        incoming = hostileProj && (proj.Aimed == partyBody.Id || (headingDot > 0.5 && dist <= 16.0));
                    }
                    else
                    {
                        SightLine trace = context.Runner.World.Trace(
                            new WorldPoint(areaId, partyBody.X, partyBody.Y),
                            new WorldPoint(areaId, (int)Math.Round(px), (int)Math.Round(py)));
                        inSight = !trace.Blocked;
                        incoming = hostileProj && (proj.Aimed == partyBody.Id || proj.Path.Skip(proj.Next).Any(cell => cell.X == partyBody.X && cell.Y == partyBody.Y));
                    }
                }

                JsonObject projJson = new()
                {
                    ["id"] = proj.Id,
                    ["source"] = proj.Source,
                    ["hostile"] = hostileProj,
                    ["incoming"] = incoming,
                    ["inSight"] = inSight,
                    ["distance"] = Math.Round(dist, 1),
                    ["pos"] = new JsonArray(Math.Round(px, 2), Math.Round(py, 2), Math.Round(pz, 2)),
                };
                if (proj.Body is not null)
                {
                    projJson["body"] = proj.Body;
                }

                if (proj.Aimed is not null)
                {
                    projJson["aimed"] = proj.Aimed;
                }

                projArray.Add((JsonNode?)projJson);
            }

            result["projectiles"] = projArray;
        }

        if (tacticsState.Pacing.TurnBased
            && TacticalWorld.OpenReadOnly(context, tacticsState.Now(context.Campaign.Clock)) is TacticalWorld pacingWorld)
        {
            result["pacing"] = TacticsPacing.ProjectPacing(pacingWorld, tacticsState, tacticsState.Now(context.Campaign.Clock));
        }

        List<(FallenBody Body, Character Who)> lying = tacticsState.Lying(context.Campaign).Where(entry => entry.Body.Area == areaId).ToList();
        if (lying.Count > 0)
        {
            result["corpses"] = new JsonArray(lying.Select(entry =>
            {
                SpatialVec3 at = entry.Body.Position;
                JsonObject obj = new()
                {
                    ["id"] = entry.Who.Id,
                    ["place"] = Conditions.EntityPlace.Character(entry.Who.Id).Key,
                    ["body"] = entry.Body.Body.Id,
                    ["name"] = entry.Body.NameOf(entry.Who),
                    ["x"] = at.X,
                    ["y"] = at.Y,
                    ["z"] = at.Z,
                    ["expires_at_ms"] = entry.Body.ExpiresAtMs,
                };
                List<Conditions.EnumeratedItemCopy> carried = Conditions.ItemPlaceResolver.EnumerateCarried(context.Rules, entry.Who).ToList();
                if (carried.Count > 0)
                {
                    obj["items"] = new JsonArray(carried.Select(item => (JsonNode)new JsonObject
                    {
                        ["place"] = item.Place.Key,
                        ["id"] = item.Copy.Item.QualifiedId,
                        ["local_id"] = item.Copy.Item.Id,
                        ["name"] = item.Copy.DisplayName,
                    }).ToArray());
                }

                return (JsonNode)obj;
            }).ToArray());
        }

        return result;
    }

    private static string RelativeBearing(double dx, double dy, double fwdX, double fwdY, double rightX, double rightY)
    {
        double dist2 = dx * dx + dy * dy;
        if (dist2 < 0.01)
        {
            return "here";
        }

        double fwd = dx * fwdX + dy * fwdY;
        double right = dx * rightX + dy * rightY;
        if (Math.Abs(fwd) >= Math.Abs(right))
        {
            return fwd >= 0 ? "ahead" : "behind";
        }

        return right >= 0 ? "right" : "left";
    }

    private static (decimal Current, decimal Max) SumBodyVital(CampaignContext context, TacticalBody body, HashSet<string> vitalTrackIds)
    {
        decimal cur = 0m;
        decimal max = 0m;
        foreach (Character member in body.Members.Values.Select(context.Campaign.Characters.AllCharacters.Find).OfType<Character>())
        {
            if (DefeatedRule.Holds(context.Rules, member))
            {
                continue;
            }

            bool matched = false;
            foreach (string trackId in vitalTrackIds)
            {
                if (member.Tracks.TryGetValue(trackId, out TrackValue? tv) && tv.Max is decimal m && m > 0m)
                {
                    cur += tv.Current ?? 0m;
                    max += m;
                    matched = true;
                    break;
                }
            }

            if (!matched && vitalTrackIds.Count == 0 && member.Tracks.Count > 0)
            {
                TrackValue first = member.Tracks.Values.First();
                if (first.Max is decimal m && m > 0m)
                {
                    cur += first.Current ?? 0m;
                    max += m;
                }
            }
        }

        return (cur, max);
    }

    private static void AppendActorRuntime(JsonObject actorEntry, ActorState actor)
    {
        if (actor.Action is RunningAction running)
        {
            actorEntry["action"] = new JsonObject
            {
                ["id"] = running.Action,
                ["phase"] = running.PhaseName,
                ["phase_start_ms"] = running.PhaseStartMs,
                ["phase_end_ms"] = running.PhaseEndMs,
                ["end_ms"] = running.EndMs,
            };
        }

        if (actor.Cooldowns.Count > 0)
        {
            JsonObject cooldowns = [];
            foreach ((string action, long until) in actor.Cooldowns)
            {
                cooldowns[action] = until;
            }

            actorEntry["cooldowns"] = cooldowns;
        }

        if (actor.ReadyMs > 0)
        {
            actorEntry["ready_ms"] = actor.ReadyMs;
        }
    }

    private static IDefinition? Knockback(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (DefinitionJson.Text(evt, "text") is string text)
        {
            context.Emit(new TextFact(text));
        }

        Facings.TryParse(DefinitionJson.Text(evt, "direction")!, out Facing direction);
        int duration = evt.Json.TryGetProperty("duration_ms", out JsonElement durationEl) ? durationEl.GetInt32() : 200;
        TacticsState state = StateOf(context.State);
        TacticalWorld.Open(campaign, state.Now(campaign.Campaign.Clock))?.Knockback(state.BodyNamed(DefinitionJson.Text(evt, "body")!), direction, duration);
        return campaign.Next((Definition)evt, "$.next");
    }

    private static IDefinition? InterruptEvent(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (DefinitionJson.Text(evt, "text") is string text)
        {
            context.Emit(new TextFact(text));
        }

        if (TacticalWorld.Open(campaign, StateOf(context.State).Now(campaign.Campaign.Clock)) is TacticalWorld world && world.Body(StateOf(context.State).BodyNamed(DefinitionJson.Text(evt, "body")!)) is TacticalBody body)
        {
            world.Interrupt(body, DefinitionJson.Text(evt, "actor"), "event", evt.QualifiedId);
        }

        return campaign.Next((Definition)evt, "$.next");
    }

    /// <summary>A body with no members acts as itself: it has no one to use an item or run operations on.</summary>
    private static void CheckActions(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (IDefinition tactics in definitions.OfType(TacticsTypes.Tactics.Name))
        {
            TacticsArea setup = TacticsArea.Read(definitions, tactics, definitions.Reference(tactics, "$.area"));
            for (int index = 0; index < setup.Placements.Count; index++)
            {
                BodyPlacement placement = setup.Placements[index];
                if (placement.Party || placement.Members.Count > 0)
                {
                    continue;
                }

                foreach (TimedAction action in TimedAction.Of(definitions, placement.Body).Where(action => action.Uses is not null || action.RunsOperations))
                {
                    (string module, string file, string jsonPath) = tactics.DiagnosticLocation($"$.bodies[{index}].body");
                    report(new ModuleDiagnostic(
                        "tactics.actions",
                        $"'{placement.Name}' has no members, so it acts as itself, but its body lists '{action.Id}', which {(action.Uses is not null ? $"uses a {action.Uses}" : "runs commit or effect operations")}. Give the body members, or actions without uses, commit or effect (an event can carry the effect).",
                        module,
                        file,
                        jsonPath));
                }
            }
        }
    }

    private static void CheckLayout(IDefinition layout, Action<string, string> report)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement slot in layout.Json.GetProperty("slots").EnumerateArray())
        {
            if (!ids.Add(slot.GetProperty("id").GetString()!))
            {
                report($"$.slots[{index}].id", "Another slot already has this ID; name each slot once.");
            }

            foreach (string axis in new[] { "x", "y" })
            {
                double offset = slot.GetProperty(axis).GetDouble();
                if (offset < -0.5 || offset > 0.5)
                {
                    report($"$.slots[{index}].{axis}", $"A slot's {axis} is an offset from the cell's centre, from -0.5 to 0.5; {offset} is outside the cell.");
                }
            }

            index++;
        }

        if (index == 0)
        {
            report("$.slots", "A slot layout needs at least one slot.");
        }

        if (!layout.Json.TryGetProperty("groups", out JsonElement groups))
        {
            return;
        }

        index = 0;
        foreach (JsonElement group in groups.EnumerateArray())
        {
            List<string> slots = group.GetProperty("slots").EnumerateArray().Select(slot => slot.GetString()!).ToList();
            if (slots.Count < 2 || slots.Distinct(StringComparer.Ordinal).Count() != slots.Count)
            {
                report($"$.groups[{index}].slots", "A group names two or more different slots.");
            }

            foreach (string slot in slots.Where(slot => !ids.Contains(slot)))
            {
                report($"$.groups[{index}].slots", $"The layout has no slot '{slot}'; a group names slots from its slots list.");
            }

            index++;
        }
    }

    private static void CheckBody(IDefinition body, Action<string, string> report)
    {
        foreach ((string field, int min) in new[] { ("size", 1), ("step_ms", 1), ("turn_ms", 0), ("dodge_ms", 1), ("corpse_ttl_ms", 0) })
        {
            if (body.Json.TryGetProperty(field, out JsonElement value) && value.GetInt32() < min)
            {
                report($"$.{field}", $"{field} is at least {min}.");
            }
        }

        foreach (string field in new[] { "move_speed", "radius", "height", "weight", "acceleration" })
        {
            if (body.Json.TryGetProperty(field, out JsonElement value) && value.GetDouble() <= 0)
            {
                report($"$.{field}", $"{field} must be > 0.");
            }
        }

        if (body.Json.TryGetProperty("room", out JsonElement roomEl) && roomEl.GetDouble() < 0)
        {
            report("$.room", "room must be >= 0.");
        }

        if (body.Json.TryGetProperty("narrows", out JsonElement narrowsEl) && (narrowsEl.GetDouble() < 0 || narrowsEl.GetDouble() > 1))
        {
            report("$.narrows", "narrows must be between 0 and 1.");
        }
    }

    private static void CheckTactics(IDefinition tactics, Action<string, string> report)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        int parties = 0;
        int index = 0;
        foreach (JsonElement entry in tactics.Json.GetProperty("bodies").EnumerateArray())
        {
            string path = $"$.bodies[{index}]";
            if (!ids.Add(entry.GetProperty("id").GetString()!))
            {
                report($"{path}.id", "Another body in these tactics already has this ID.");
            }

            if (entry.GetProperty("id").GetString() == TacticsTargeting.Struck)
            {
                report($"{path}.id", $"\"{TacticsTargeting.Struck}\" names the body a hit struck in knockback and interrupt events; give this body another ID.");
            }

            bool party = entry.TryGetProperty("party", out JsonElement partyEl) && partyEl.GetBoolean();
            if (party)
            {
                parties++;
                if (entry.TryGetProperty("at", out _) || entry.TryGetProperty("pos", out _) || entry.TryGetProperty("route", out _))
                {
                    report(path, "The party body stands where the party stands; leave out at and route (and pos).");
                }
            }
            else if (!entry.TryGetProperty("at", out _) && !entry.TryGetProperty("pos", out _))
            {
                report($"{path}.at", "Every body but the party's starts at a cell or world position: give at [x, y] or pos [x, y, z].");
            }

            if (entry.TryGetProperty("route", out JsonElement route) && entry.TryGetProperty("at", out JsonElement at))
            {
                List<(int X, int Y)> cells = route.EnumerateArray().Select(cell => (cell[0].GetInt32(), cell[1].GetInt32())).ToList();
                if (cells.Count < 2 || cells[0] != (at[0].GetInt32(), at[1].GetInt32()))
                {
                    report($"{path}.route", "A route is a loop of two or more cells that starts with the body's at.");
                }
                else
                {
                    for (int step = 0; step < cells.Count; step++)
                    {
                        (int X, int Y) from = cells[step];
                        (int X, int Y) to = cells[(step + 1) % cells.Count];
                        if (Math.Abs(from.X - to.X) + Math.Abs(from.Y - to.Y) != 1)
                        {
                            report($"{path}.route[{(step + 1) % cells.Count}]", $"[{to.X}, {to.Y}] isn't next to [{from.X}, {from.Y}]; each route cell is one step from the one before, and the last one step from the first.");
                        }
                    }
                }
            }

            CheckContinuousBodyOptions(entry, path, report);
            index++;
        }

        if (tactics.Json.TryGetProperty("spawns", out JsonElement spawns))
        {
            int sIdx = 0;
            foreach (JsonElement sp in spawns.EnumerateArray())
            {
                CheckContinuousBodyOptions(sp, $"$.spawns[{sIdx}]", report);
                sIdx++;
            }
        }

        if (parties > 1)
        {
            report("$.bodies", "At most one body is the party.");
        }
    }

    private static void CheckContinuousBodyOptions(JsonElement entry, string path, Action<string, string> report)
    {
        if (entry.TryGetProperty("scene", out _) && entry.TryGetProperty("event", out _))
        {
            report(path, "Specify at most one of \"scene\" or \"event\" on a tactical body.");
        }

        if (entry.TryGetProperty("reach", out JsonElement reachEl) && reachEl.ValueKind == JsonValueKind.Number && reachEl.GetDouble() <= 0)
        {
            report($"{path}.reach", "reach must be greater than 0.");
        }

        if (entry.TryGetProperty("waypoints", out JsonElement wpEl) && wpEl.ValueKind == JsonValueKind.Array)
        {
            int wi = 0;
            foreach (JsonElement pt in wpEl.EnumerateArray())
            {
                if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() is not (2 or 3))
                {
                    report($"{path}.waypoints[{wi}]", "Each continuous waypoint must be [x, y] or [x, y, z].");
                }

                wi++;
            }
        }
    }

    /// <summary>One tactics per area; every body fits the area's slot layout; bodies that start in one cell fit there together.</summary>
    private static void CheckAreas(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        HashSet<string> areas = new(StringComparer.Ordinal);
        IDefinition? campaignWithSlots = definitions.OfType(DefinitionTypes.Campaign.Name).FirstOrDefault(campaign => campaign.Json.TryGetProperty("cell_slots", out _));
        foreach (IDefinition tactics in definitions.OfType(TacticsTypes.Tactics.Name))
        {
            IDefinition area = definitions.Reference(tactics, "$.area");
            if (!areas.Add(area.QualifiedId))
            {
                Report(tactics, "$.area", $"Area '{area.QualifiedId}' already has tactics; an area has one.");
            }

            if (area.Json.TryGetProperty("clock", out JsonElement clock) && clock.TryGetProperty("mode", out JsonElement mode) && mode.GetString() is not (AreaClock.RealTime or AreaClock.Stepped or AreaClock.Superhot))
            {
                Report(tactics, "$.area", $"Area '{area.QualifiedId}' runs in turns; a tactical area needs \"clock\": {{ \"mode\": \"real_time\" }}, {{ \"mode\": \"superhot\" }}, or {{ \"mode\": \"stepped\" }}.");
            }

            TacticsArea setup = TacticsArea.Read(definitions, tactics, area);
            bool continuousArea = ContinuousAreaConfig.IsContinuous((Definition)area);
            SlotLayout layout = SlotLayout.For(definitions, area, campaignWithSlots);
            Dictionary<(int X, int Y), (HashSet<string> Taken, string Faction)> cells = [];
            for (int index = 0; index < setup.Placements.Count; index++)
            {
                BodyPlacement placement = setup.Placements[index];
                if (!layout.CanHold(placement.Size))
                {
                    Report(tactics, $"$.bodies[{index}].body", $"'{placement.Name}' takes {placement.Size} slots, and the slot layout '{layout.Id}' has no slot or group of {placement.Size}; give the layout such a group, or name a layout with cell_slots.");
                    continue;
                }

                if (continuousArea || placement.At is not (int X, int Y) at)
                {
                    continue;
                }

                (HashSet<string> Taken, string Faction) cell = cells.TryGetValue(at, out var held) ? held : (new HashSet<string>(StringComparer.Ordinal), placement.Faction);
                IReadOnlyList<string>? slots = cell.Faction == placement.Faction ? layout.Choose(placement.Size, [], cell.Taken) : null;
                if (slots is null)
                {
                    Report(tactics, $"$.bodies[{index}].at", $"'{placement.Name}' doesn't fit at [{at.X}, {at.Y}] with the bodies placed there before it: bodies of different factions never share a cell, and the layout '{layout.Id}' has no free slot for it.");
                    continue;
                }

                cell.Taken.UnionWith(slots);
                cells[at] = cell;
            }
        }

        void Report(IDefinition definition, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic("tactics.area", message, module, file, jsonPath));
        }
    }
}
