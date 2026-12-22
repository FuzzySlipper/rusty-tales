using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A persisted record of a witnessed fault (theft, trespass, door-forcing, pickpocketing, attack/kill).</summary>
public sealed record FaultRecord(
    string FaultKind,
    string AreaId,
    int X,
    int Y,
    string Owner,
    string? ActorId,
    IReadOnlyList<string> Witnesses);

/// <summary>Emitted when an observable fault occurs, carrying the resolving witness list.</summary>
public sealed record FaultFact(
    string FaultKind,
    string AreaId,
    int X,
    int Y,
    string Owner,
    string? ActorId,
    IReadOnlyList<string> Witnesses) : PlayFact
{
    public override string Kind => "world.fault";

    public override string Describe() => Witnesses.Count > 0
        ? $"Fault '{FaultKind}' at ({X},{Y}) (owner {Owner}) witnessed by {string.Join(", ", Witnesses)}."
        : $"Fault '{FaultKind}' at ({X},{Y}) (owner {Owner}) went unseen.";
}

/// <summary>Emitted when an area actor's behavior state, sprite override, or turn cadence changes.</summary>
public sealed record ActorStateChangedFact(
    string ActorId,
    string ActorName,
    string AreaId,
    string BehaviorState,
    string? SpriteId,
    int? ActsEveryTurns) : PlayFact
{
    public override string Kind => "actor_state_changed";

    public override string Describe() => $"{ActorName} ({ActorId}) state is now '{BehaviorState}'.";
}

/// <summary>Emitted when the party is pushed across grid cells by an actor, hazard, or script operation.</summary>
public sealed record PartyPushedFact(
    string Direction,
    int FromX,
    int FromY,
    int ToX,
    int ToY,
    int CellsMoved) : PlayFact
{
    public override string Kind => "party_pushed";

    public override string Describe() => $"You are pushed {Direction} to ({ToX},{ToY}).";
}

/// <summary>
/// An area's NPC actors: where each stands, how it wanders, patrols, chases
/// or keeps its schedule, talking to it, its <c>on_contact</c> event and the
/// <c>move_actor</c> event kind. Its section saves the places actors have
/// moved to. Without it a module set declares no area actors.
/// </summary>
public sealed class ActorsDomain : ITalesDomain
{
    /// <summary>Where the area actors stand, saved.</summary>
    public static ActorsSection Section { get; } = new();

    /// <summary>The move_actor event: moves or parks an area actor.</summary>
    public static DefinitionType MoveActor { get; } = new(
        "move_actor",
        "Moves or parks a named actor in the current area (or another named area) to the party's current cell or explicit [x, y] coordinates, persisted across turns and saves.",
        [
            new("actor", new TextKind(), true, "The actor ID declared in or scheduled to visit the target area."),
            new("area", new ReferenceKind("area"), false, "Optional target area; omit to move an actor in the current area."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional destination [x, y] cell; omit to park the actor at the party's current cell (requires the target area to be the current area)."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "park_ship", "kind": "move_actor", "actor": "ship", "next": "on_shore" }""");

    /// <summary>The observe event: resolves perceiving witnesses of an act and branches on observed vs unseen.</summary>
    public static DefinitionType Observe { get; } = new(
        "observe",
        "Evaluates which present, aware actors in the current area witness an act (respecting schedule presence, awareness radius, and optional line of sight), emits a world.fault fact, records witnessed faults and optional witness memory, triggers each witness's on_witness event, and runs on_observed or on_unseen.",
        [
            new("fault", new EnumKind(["theft", "trespass", "door_force", "pickpocket", "attack", "kill", "custom"]), true, "The category of fault being observed."),
            new("owner", new TextKind(), false, "Optional owner string of the affected property or victim (for example \"faction:britain\" or \"actor:smith\")."),
            new("actor", new TextKind(), false, "Optional subject actor ID (for example the pickpocketed or attacked NPC)."),
            new("radius", new IntegerKind(), false, "Maximum witness distance in Manhattan cells (default 8; each actor's awareness_radius caps its own perception)."),
            new("los", new BooleanKind(), false, "Whether unobstructed line of sight is required to witness the act (default true)."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional [x, y] cell where the act happened; defaults to the party's current cell."),
            new("witness_state", new TextKind(), false, "Optional per-actor memory key incremented by 1 on each witnessing actor (and on owner when given), persisted across saves."),
            new("on_observed", new ReferenceKind("event"), false, "Optional event run when one or more actors witness the act (for example karma loss, fine, or arrest)."),
            new("on_unseen", new ReferenceKind("event"), false, "Optional event run when no actor witnesses the act."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "watch_theft", "kind": "observe", "fault": "theft", "owner": "faction:britain", "radius": 6, "los": true, "witness_state": "witnessed_thefts", "on_observed": "lose_karma" }""");

    /// <summary>The set_actor_state event: writes a persistent per-actor or per-faction memory key.</summary>
    public static DefinitionType SetActorState { get; } = new(
        "set_actor_state",
        "Sets a persistent per-actor or per-faction memory value (for example suspicion, wanted level, or remembered crime), readable via actor_state(id, key), actor_flag(id, key), and actor_note(id, key).",
        [
            new("actor", new TextKind(), true, "Actor ID or faction key (for example \"guard_north\" or \"faction:britain\")."),
            new("key", new TextKind(), true, "Memory key name (for example \"suspicion\" or \"wanted\")."),
            new("value", new ExpressionKind(null, Roots.Campaign | Roots.Area), true, "Boolean, numeric, or text expression to store."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "mark_wanted", "kind": "set_actor_state", "actor": "faction:britain", "key": "wanted", "value": "actor_state('faction:britain', 'wanted') + 1" }""");

    /// <summary>The move_roaming_party event: relocates a persistent roaming party across areas.</summary>
    public static DefinitionType MoveRoamingParty { get; } = new(
        "move_roaming_party",
        "Relocates a persistent campaign roaming party to a named area and [x, y] cell (and optional route stop index), persisted across saves.",
        [
            new("party", new TextKind(), true, "Roaming party ID declared in campaign.roaming_parties."),
            new("area", new ReferenceKind("area"), true, "Destination area."),
            new("at", new ListKind(new IntegerKind(), 2), true, "Destination [x, y] cell in that area."),
            new("route_index", new IntegerKind(), false, "Optional 0-based route stop index to resume from."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "reroute_patrol", "kind": "move_roaming_party", "party": "umpani_patrol", "area": "world:road", "at": [3, 2] }""");

    /// <summary>The set_roaming_state event: updates a persistent roaming party's status, hostility, passability, or faction.</summary>
    public static DefinitionType SetRoamingState { get; } = new(
        "set_roaming_state",
        "Updates a persistent campaign roaming party's lifecycle state (roaming, waiting, departed, defeated, joined), hostility, passability, or faction.",
        [
            new("party", new TextKind(), true, "Roaming party ID declared in campaign.roaming_parties."),
            new("state", new EnumKind(["roaming", "waiting", "departed", "defeated", "joined"]), false, "Optional new lifecycle state."),
            new("hostile", new BooleanKind(), false, "Optional new hostility flag."),
            new("passable", new BooleanKind(), false, "Optional passability flag; when true the party can walk through this roaming party's cell while still talking to it."),
            new("faction", new TextKind(), false, "Optional new faction ID."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "dismiss_patrol", "kind": "set_roaming_state", "party": "umpani_patrol", "state": "departed" }""");

    public string Id => "actors";

    public string Description => "Area actors (NPCs): where they stand, wandering, patrols, chasing and schedules, talking to them, on_contact, move_actor, witness observation, and per-actor memory.";

    /// <summary>Where the area actors of a running campaign stand.</summary>
    public static ActorPlaces StateOf(DomainState state) => state.Get(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.TargetProvider(new Systemic.AreaActorTargetProvider());
        domain.Command(new GridTalkCommand());
        domain.Kind(new DefinitionKind("event", MoveActor, RunMoveActor));
        domain.Kind(new DefinitionKind("event", Observe, RunObserve));
        domain.Kind(new DefinitionKind("event", SetActorState, RunSetActorState));
        domain.Kind(new DefinitionKind("event", MoveRoamingParty, RunMoveRoamingParty));
        domain.Kind(new DefinitionKind("event", SetRoamingState, RunSetRoamingState));
        domain.Simulation(AreaActors.Roaming);
        domain.ClockPassage(new ClockPassageObserver("scheduled-actors", (context, _) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Actors.SnapScheduled(campaign.Campaign.Area);
        }));
        const string roamingSliceType = "{ id: string; name: string; area: string; x: number; y: number; location: string | null; target_location: string | null; activity: string; health: number; route_index: number; wait_remaining: number; state: string; faction: string | null; hostile: boolean; passable: boolean; members: string[]; items: string[]; currency: string | null; currency_amount: number; log: string[] }[]";
        domain.ProjectionSlice(new ProjectionSlice("roaming_parties", context => CampaignContext.Of(context).Runner.Actors.ProjectRoamingParties(), roamingSliceType));
        domain.EventPoint(RpgHooks.ActorTurn);
        domain.HookPoint(RpgHooks.RoamingTurn);
        domain.Fact("world.fault", "An observable fault (theft, trespass, door-forcing, pickpocketing, attack/kill) with its resolving witness list.");
        domain.Fact("actor_state_changed", "An area actor's behavior state, sprite override, or turn cadence changed.");
        domain.Fact("party_pushed", "The party was pushed across grid cells by an actor, hazard, or script operation.");
        domain.SetCheck("event.move-actor", CheckMoveActor);
        domain.SetCheck("campaign.roaming-parties", CheckRoamingParties);
        domain.MovementStep(new MovementStep(MovementPhase.Actors, "actors.step", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            CampaignState state = campaign.Campaign;
            if (state.Ended
                || runner.IsAwaitingInput()
                || runner.EvaluateClock(state.Area).RunsClock
                || runner.IsPerActionTurnMode())
            {
                return MovementOutcome.Continue;
            }

            if (runner.Actors.Step(context.Dice, campaign.FactSink))
            {
                move.SuppressEncounters = true;
            }

            return MovementOutcome.Continue;
        }));
    }

    private sealed class GridTalkCommand : Command<string?>
    {
        public override string Verb => "talk";

        public override IReadOnlyList<string> Syntax => ["talk [direction|name]"];

        public override string Description => "Starts a conversation with a nearby grid-area actor by facing, direction, or name.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = null;
            if (words.Count == 0 || !words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (ContinuousWorldDomain.IsActive(campaign.Campaign))
            {
                return false;
            }

            string? target = words.Count > 1 ? string.Join(" ", words.Skip(1)) : null;
            if (!campaign.Runner.Actors.HasTalkTarget(target))
            {
                return false;
            }

            payload = target;
            return true;
        }

        public override void Run(DomainContext context, string? target)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Actors.Talk(target, campaign.Dice, campaign.FactSink);
            campaign.EnsureEmptyPartyWipeFallback();
        }
    }

    private static IDefinition? RunMoveActor(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Actors.MoveByEvent((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunObserve(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Actors.RunObserve((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunSetActorState(DomainContext context, IDefinition evt) =>
        CampaignContext.Of(context).Runner.Actors.RunSetActorState((Definition)evt);

    private static IDefinition? RunMoveRoamingParty(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition def = (Definition)evt;
        string partyId = def.Json.GetProperty("party").GetString()!;
        Definition targetArea = campaign.Rules.Reference(def, "$.area");
        JsonElement atEl = def.Json.GetProperty("at");
        int? routeIndex = def.Json.TryGetProperty("route_index", out JsonElement ri) ? ri.GetInt32() : null;
        campaign.Runner.Actors.MoveRoamingParty(partyId, targetArea, atEl[0].GetInt32(), atEl[1].GetInt32(), routeIndex, campaign.FactSink);
        return campaign.Runner.Chain.Next(def, "$.next");
    }

    private static IDefinition? RunSetRoamingState(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition def = (Definition)evt;
        string partyId = def.Json.GetProperty("party").GetString()!;
        string? nextState = def.Json.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
        bool? hostile = def.Json.TryGetProperty("hostile", out JsonElement hEl) && hEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? hEl.GetBoolean() : null;
        bool? passable = def.Json.TryGetProperty("passable", out JsonElement pEl) && pEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? pEl.GetBoolean() : null;
        string? faction = def.Json.TryGetProperty("faction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
        campaign.Runner.Actors.SetRoamingPartyState(partyId, nextState, hostile, faction, campaign.FactSink, passable);
        return campaign.Runner.Chain.Next(def, "$.next");
    }

    private static void CheckRoamingParties(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition campaign in rules.OfType(DefinitionTypes.Campaign))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = campaign.DiagnosticLocation(path);
                report(new ModuleDiagnostic("campaign.roaming-parties", message, module, file, jsonPath));
            }

            if (campaign.Json.TryGetProperty("roaming_turn_minutes", out JsonElement turn) && turn.GetDecimal() <= 0m)
            {
                Error("$.roaming_turn_minutes", "roaming_turn_minutes must be more than 0. To move roaming parties only from scripts, set roaming_auto_advance to false.");
            }

            if (!campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
            {
                continue;
            }

            HashSet<string> seenIds = new(StringComparer.Ordinal);
            for (int i = 0; i < partiesEl.GetArrayLength(); i++)
            {
                JsonElement party = partiesEl[i];
                string partyPath = $"$.roaming_parties[{i}]";
                string id = party.GetProperty("id").GetString()!;
                if (string.IsNullOrWhiteSpace(id))
                {
                    Error($"{partyPath}.id", "Roaming party id must be non-empty.");
                }
                else if (!seenIds.Add(id))
                {
                    Error($"{partyPath}.id", $"Duplicate roaming party id '{id}'.");
                }

                JsonElement route = party.GetProperty("route");
                if (route.GetArrayLength() == 0)
                {
                    Error($"{partyPath}.route", $"Roaming party '{id}' needs at least one route stop.");
                    continue;
                }

                for (int r = 0; r < route.GetArrayLength(); r++)
                {
                    JsonElement stop = route[r];
                    string stopPath = $"{partyPath}.route[{r}]";
                    if (stop.TryGetProperty("wait", out JsonElement waitEl) && waitEl.GetInt32() < 1)
                    {
                        Error($"{stopPath}.wait", "Route stop wait must be at least 1 turn.");
                    }

                    if (rules.References.TryGetValue((campaign, $"{stopPath}.area"), out Definition? stopArea))
                    {
                        JsonElement at = stop.GetProperty("at");
                        int x = at[0].GetInt32();
                        int y = at[1].GetInt32();
                        AreaMap map = AutoTiler.MapOf(rules, stopArea);
                        if (!map.Contains(x, y))
                        {
                            Error($"{stopPath}.at", $"Route stop [{x}, {y}] is outside area '{stopArea.QualifiedId}' ({map.Width}×{map.Height}).");
                        }
                    }
                }
            }
        }
    }

    private static void CheckMoveActor(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == MoveActor.Name))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic("event.move-actor", message, module, file, jsonPath));
            }

            string actorId = definition.Json.GetProperty("actor").GetString()!;
            if (string.IsNullOrWhiteSpace(actorId))
            {
                Error("$.actor", "A move_actor event needs the ID of an actor declared on the target area.");
                continue;
            }

            if (!rules.References.TryGetValue((definition, "$.area"), out Definition? area))
            {
                continue;
            }

            if (!AreaActors.CanAppearIn(rules, area, actorId))
            {
                Error("$.actor", $"Actor '{actorId}' is not declared in or scheduled to visit area '{area.QualifiedId}'.");
            }

            if (definition.Json.TryGetProperty("at", out JsonElement at))
            {
                int x = at[0].GetInt32();
                int y = at[1].GetInt32();
                AreaMap map = AutoTiler.MapOf(rules, area);
                if (!map.Contains(x, y))
                {
                    Error("$.at", $"Destination [{x}, {y}] is outside area '{area.QualifiedId}' ({map.Width}×{map.Height}).");
                }
            }
        }
    }
}

/// <summary>
/// Where area actors stand, keyed by area qualified ID then actor ID: the
/// cell each has moved to, a patrolling actor's next waypoint, and the
/// station a scheduled actor has settled at. An actor not listed stands at
/// its authored place.
/// </summary>
public sealed class ActorPlaces
{
    public Dictionary<string, Dictionary<string, (int X, int Y)>> Positions { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, int>> Waypoints { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, (int X, int Y)>> Stations { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted behavior state name per area and actor ID (overrides area.actors[].initial_state).</summary>
    public Dictionary<string, Dictionary<string, string>> BehaviorStates { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted live sprite asset override per area and actor ID (qualified module:id).</summary>
    public Dictionary<string, Dictionary<string, string>> SpriteOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted acts_every_turns cadence override per area and actor ID.</summary>
    public Dictionary<string, Dictionary<string, int>> ActsEveryOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted remaining turns until this actor acts again, per area and actor ID.</summary>
    public Dictionary<string, Dictionary<string, int>> TurnCountdowns { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted runtime tag overrides per area and actor ID (null entry means inherit authored tags).</summary>
    public Dictionary<string, Dictionary<string, HashSet<string>>> Tags { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent per-actor or per-faction memory values (actorId or "faction:&lt;id&gt;" -&gt; key -&gt; Value).</summary>
    public Dictionary<string, Dictionary<string, Value>> Memory { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent log of witnessed faults across the campaign.</summary>
    public List<FaultRecord> Faults { get; } = [];

    /// <summary>Persistent state of campaign-level roaming NPC parties keyed by roaming party ID.</summary>
    public Dictionary<string, RoamingPartyState> RoamingParties { get; } = new(StringComparer.Ordinal);

    /// <summary>If a live combat was started against a roaming party, its ID so victory marks it defeated.</summary>
    public string? ActiveRoamingCombatId { get; set; }

    /// <summary>
    /// The end of the last rest that kept roaming parties still: they take no turn that comes due up to then.
    /// A time rather than a flag, so it holds for as long as the rest's time takes to pass, even when a failed
    /// wake stops it partway and it goes on after a reload.
    /// </summary>
    public long? RoamingHeldUntilMs { get; set; }

    public Value? GetMemory(string entity, string key) =>
        Memory.TryGetValue(entity, out Dictionary<string, Value>? entries) && entries.TryGetValue(key, out Value value)
            ? value
            : null;

    public void SetMemory(string entity, string key, Value value) => For(Memory, entity)[key] = value;

    public decimal IncrementMemory(string entity, string key, decimal delta = 1m)
    {
        decimal current = GetMemory(entity, key) is { Type: ExprType.Number } v ? v.Number : 0m;
        decimal next = current + delta;
        SetMemory(entity, key, Value.Of(next));
        return next;
    }

    public int CountFaults(string? filter = null)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return Faults.Count;
        }

        return Faults.Count(f =>
            string.Equals(f.FaultKind, filter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.Owner, filter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.ActorId, filter, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The cell <paramref name="actorId"/> stands in, or its authored <paramref name="home"/>.</summary>
    public (int X, int Y) PositionOf(Definition area, string actorId, (int X, int Y) home) =>
        Positions.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? actors) && actors.TryGetValue(actorId, out (int X, int Y) at)
            ? at
            : home;

    public void SetPosition(Definition area, string actorId, int x, int y) => For(Positions, area.QualifiedId)[actorId] = (x, y);

    /// <summary>The index of the waypoint a patrolling actor heads for next (0 when it has none saved).</summary>
    public int WaypointOf(Definition area, string actorId) =>
        Waypoints.TryGetValue(area.QualifiedId, out Dictionary<string, int>? actors) && actors.TryGetValue(actorId, out int index) ? index : 0;

    public void SetWaypoint(Definition area, string actorId, int index) => For(Waypoints, area.QualifiedId)[actorId] = index;

    /// <summary>The station a scheduled actor has settled at, or null while it walks.</summary>
    public (int X, int Y)? StationOf(Definition area, string actorId) =>
        Stations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? actors) && actors.TryGetValue(actorId, out (int X, int Y) at)
            ? at
            : null;

    public void SetStation(Definition area, string actorId, int x, int y) => For(Stations, area.QualifiedId)[actorId] = (x, y);

    public void ClearStation(Definition area, string actorId)
    {
        if (Stations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? actors) && actors.Remove(actorId) && actors.Count == 0)
        {
            Stations.Remove(area.QualifiedId);
        }
    }

    public string? BehaviorStateOf(Definition area, string actorId) =>
        BehaviorStates.TryGetValue(area.QualifiedId, out Dictionary<string, string>? actors) && actors.TryGetValue(actorId, out string? state)
            ? state
            : null;

    public void SetBehaviorState(Definition area, string actorId, string state) => For(BehaviorStates, area.QualifiedId)[actorId] = state;

    public string? SpriteOverrideOf(Definition area, string actorId) =>
        SpriteOverrides.TryGetValue(area.QualifiedId, out Dictionary<string, string>? actors) && actors.TryGetValue(actorId, out string? sprite)
            ? sprite
            : null;

    public void SetSpriteOverride(Definition area, string actorId, string? spriteId)
    {
        if (string.IsNullOrWhiteSpace(spriteId))
        {
            if (SpriteOverrides.TryGetValue(area.QualifiedId, out Dictionary<string, string>? actors) && actors.Remove(actorId) && actors.Count == 0)
            {
                SpriteOverrides.Remove(area.QualifiedId);
            }

            return;
        }

        For(SpriteOverrides, area.QualifiedId)[actorId] = spriteId;
    }

    public int? ActsEveryOf(Definition area, string actorId) =>
        ActsEveryOverrides.TryGetValue(area.QualifiedId, out Dictionary<string, int>? actors) && actors.TryGetValue(actorId, out int cadence)
            ? cadence
            : null;

    public void SetActsEvery(Definition area, string actorId, int turns) => For(ActsEveryOverrides, area.QualifiedId)[actorId] = Math.Max(1, turns);

    public int? TurnCountdownOf(Definition area, string actorId) =>
        TurnCountdowns.TryGetValue(area.QualifiedId, out Dictionary<string, int>? actors) && actors.TryGetValue(actorId, out int remaining)
            ? remaining
            : null;

    public void SetTurnCountdown(Definition area, string actorId, int remaining) => For(TurnCountdowns, area.QualifiedId)[actorId] = Math.Max(1, remaining);

    public HashSet<string>? TagsOf(Definition area, string actorId) =>
        Tags.TryGetValue(area.QualifiedId, out Dictionary<string, HashSet<string>>? actors) && actors.TryGetValue(actorId, out HashSet<string>? tags)
            ? tags
            : null;

    public void SetTags(Definition area, string actorId, IEnumerable<string> tags) =>
        For(Tags, area.QualifiedId)[actorId] = new HashSet<string>(tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()), StringComparer.Ordinal);

    private static Dictionary<string, T> For<T>(Dictionary<string, Dictionary<string, T>> map, string area)
    {
        if (!map.TryGetValue(area, out Dictionary<string, T>? actors))
        {
            actors = new Dictionary<string, T>(StringComparer.Ordinal);
            map[area] = actors;
        }

        return actors;
    }
}

/// <summary>
/// <c>{ "&lt;module:area&gt;": { "&lt;actor&gt;": { "at"?: [x, y], "waypoint"?: n,
/// "station"?: [x, y] } } }</c>, each actor left out when it has nothing saved.
/// An entry whose area or actor the modules no longer have, whose cell is
/// off the area's map, or that isn't in this shape is dropped with a
/// warning, and that actor stands at its authored place.
/// </summary>
public sealed class ActorsSection : StateSection<ActorPlaces>
{
    private static readonly string[] Fields = ["at", "waypoint", "station", "state", "sprite", "acts_every_turns", "turns_until_act", "tags"];

    public override string Id => "actors";

    public override int Version => 1;

    public override ActorPlaces Create() => new();

    public override void Write(Utf8JsonWriter writer, ActorPlaces state)
    {
        IEnumerable<string> areas = state.Positions.Keys
            .Concat(state.Waypoints.Keys)
            .Concat(state.Stations.Keys)
            .Concat(state.BehaviorStates.Keys)
            .Concat(state.SpriteOverrides.Keys)
            .Concat(state.ActsEveryOverrides.Keys)
            .Concat(state.TurnCountdowns.Keys)
            .Concat(state.Tags.Keys)
            .Distinct()
            .Order(StringComparer.Ordinal);
        foreach (string area in areas)
        {
            Dictionary<string, (int X, int Y)>? positions = state.Positions.GetValueOrDefault(area);
            Dictionary<string, int>? waypoints = state.Waypoints.GetValueOrDefault(area);
            Dictionary<string, (int X, int Y)>? stations = state.Stations.GetValueOrDefault(area);
            Dictionary<string, string>? behaviorStates = state.BehaviorStates.GetValueOrDefault(area);
            Dictionary<string, string>? spriteOverrides = state.SpriteOverrides.GetValueOrDefault(area);
            Dictionary<string, int>? actsEvery = state.ActsEveryOverrides.GetValueOrDefault(area);
            Dictionary<string, int>? countdowns = state.TurnCountdowns.GetValueOrDefault(area);
            Dictionary<string, HashSet<string>>? actorTags = state.Tags.GetValueOrDefault(area);
            List<string> actors =
            [
                .. Keys(positions)
                    .Concat(Keys(waypoints))
                    .Concat(Keys(stations))
                    .Concat(Keys(behaviorStates))
                    .Concat(Keys(spriteOverrides))
                    .Concat(Keys(actsEvery))
                    .Concat(Keys(countdowns))
                    .Concat(Keys(actorTags))
                    .Distinct()
                    .Order(StringComparer.Ordinal),
            ];
            if (actors.Count == 0)
            {
                continue;
            }

            writer.WriteStartObject(area);
            foreach (string actor in actors)
            {
                writer.WriteStartObject(actor);
                if (positions?.TryGetValue(actor, out (int X, int Y) at) == true)
                {
                    WriteCell(writer, "at", at);
                }

                if (waypoints?.TryGetValue(actor, out int waypoint) == true)
                {
                    writer.WriteNumber("waypoint", waypoint);
                }

                if (stations?.TryGetValue(actor, out (int X, int Y) station) == true)
                {
                    WriteCell(writer, "station", station);
                }

                if (behaviorStates?.TryGetValue(actor, out string? behaviorState) == true)
                {
                    writer.WriteString("state", behaviorState);
                }

                if (spriteOverrides?.TryGetValue(actor, out string? spriteOverride) == true)
                {
                    writer.WriteString("sprite", spriteOverride);
                }

                if (actsEvery?.TryGetValue(actor, out int cadence) == true)
                {
                    writer.WriteNumber("acts_every_turns", cadence);
                }

                if (countdowns?.TryGetValue(actor, out int countdown) == true)
                {
                    writer.WriteNumber("turns_until_act", countdown);
                }

                if (actorTags?.TryGetValue(actor, out HashSet<string>? tags) == true)
                {
                    writer.WriteStartArray("tags");
                    foreach (string tag in tags.Order(StringComparer.Ordinal))
                    {
                        writer.WriteStringValue(tag);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.Memory.Count > 0)
        {
            writer.WriteStartObject("$memory");
            foreach ((string entity, Dictionary<string, Value> entries) in state.Memory.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (entries.Count == 0)
                {
                    continue;
                }

                writer.WriteStartObject(entity);
                foreach ((string key, Value val) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    switch (val.Type)
                    {
                        case ExprType.Number:
                            writer.WriteNumber(key, val.Number);
                            break;
                        case ExprType.Boolean:
                            writer.WriteBoolean(key, val.Boolean);
                            break;
                        default:
                            writer.WriteString(key, val.Text);
                            break;
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.Faults.Count > 0)
        {
            writer.WriteStartArray("$faults");
            foreach (FaultRecord fault in state.Faults)
            {
                writer.WriteStartObject();
                writer.WriteString("fault", fault.FaultKind);
                writer.WriteString("area", fault.AreaId);
                writer.WriteNumber("x", fault.X);
                writer.WriteNumber("y", fault.Y);
                writer.WriteString("owner", fault.Owner);
                if (fault.ActorId is not null)
                {
                    writer.WriteString("actor", fault.ActorId);
                }

                writer.WriteStartArray("witnesses");
                foreach (string w in fault.Witnesses)
                {
                    writer.WriteStringValue(w);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.RoamingParties.Count > 0)
        {
            writer.WriteStartObject("$roaming");
            foreach ((string id, RoamingPartyState rp) in state.RoamingParties.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(id);
                writer.WriteString("area", rp.AreaId);
                writer.WriteNumber("x", rp.X);
                writer.WriteNumber("y", rp.Y);
                writer.WriteNumber("route_index", rp.RouteIndex);
                writer.WriteNumber("wait_remaining", rp.WaitRemaining);
                writer.WriteString("state", rp.Status);
                writer.WriteBoolean("hostile", rp.Hostile);
                if (rp.Passable)
                {
                    writer.WriteBoolean("passable", true);
                }

                if (rp.Faction is not null)
                {
                    writer.WriteString("faction", rp.Faction);
                }

                if (rp.CarriedItems.Count > 0)
                {
                    writer.WriteStartArray("items");
                    foreach (string itemId in rp.CarriedItems)
                    {
                        writer.WriteStringValue(itemId);
                    }

                    writer.WriteEndArray();
                }

                if (rp.CurrencyId is not null)
                {
                    writer.WriteString("currency", rp.CurrencyId);
                    writer.WriteNumber("currency_amount", rp.CurrencyAmount);
                }

                if (rp.Location is not null)
                {
                    writer.WriteString("location", rp.Location);
                }

                if (rp.TargetLocation is not null)
                {
                    writer.WriteString("target_location", rp.TargetLocation);
                }

                if (!string.IsNullOrEmpty(rp.Activity))
                {
                    writer.WriteString("activity", rp.Activity);
                }

                if (rp.Health != 0m)
                {
                    writer.WriteNumber("health", rp.Health);
                }

                if (rp.Log.Count > 0)
                {
                    writer.WriteStartArray("log");
                    foreach (string logEntry in rp.Log)
                    {
                        writer.WriteStringValue(logEntry);
                    }

                    writer.WriteEndArray();
                }

                if (rp.Data.Count > 0)
                {
                    writer.WriteStartObject("data");
                    foreach ((string k, Kernel.Expressions.Value v) in rp.Data.OrderBy(e => e.Key, StringComparer.Ordinal))
                    {
                        switch (v.Type)
                        {
                            case Kernel.Expressions.ExprType.Boolean:
                                writer.WriteBoolean(k, v.Boolean);
                                break;
                            case Kernel.Expressions.ExprType.Number:
                                writer.WriteNumber(k, v.Number);
                                break;
                            default:
                                writer.WriteString(k, v.Text);
                                break;
                        }
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.RoamingHeldUntilMs is long held)
        {
            writer.WriteNumber("$roaming_held_until", held);
        }

        if (state.ActiveRoamingCombatId is not null)
        {
            writer.WriteString("$active_roaming_combat", state.ActiveRoamingCombatId);
        }
    }

    public override ActorPlaces Read(JsonElement json, StateReadContext context)
    {
        ActorPlaces state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The actors state must be an object mapping area IDs to their actors.");
            return state;
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        foreach (JsonProperty areaEntry in json.EnumerateObject())
        {
            if (areaEntry.Name == "$memory")
            {
                ReadMemory(areaEntry.Value, state, context);
                continue;
            }

            if (areaEntry.Name == "$faults")
            {
                ReadFaults(areaEntry.Value, state, context);
                continue;
            }

            if (areaEntry.Name == "$roaming")
            {
                ReadRoaming(areaEntry.Value, state, context);
                continue;
            }

            if (areaEntry.Name == "$roaming_held_until")
            {
                state.RoamingHeldUntilMs = areaEntry.Value.GetInt64();
                continue;
            }

            if (areaEntry.Name == "$active_roaming_combat")
            {
                if (areaEntry.Value.ValueKind == JsonValueKind.String)
                {
                    state.ActiveRoamingCombatId = areaEntry.Value.GetString();
                }

                continue;
            }

            string areaPath = $"$.{areaEntry.Name}";
            if (rules.Find(DefinitionTypes.Area, areaEntry.Name, out string? problem) is not Definition area)
            {
                context.Dropped(areaPath, problem!);
                continue;
            }

            if (areaEntry.Value.ValueKind != JsonValueKind.Object)
            {
                context.Dropped(areaPath, "An area's entry must be an object mapping its actor IDs to their places.");
                continue;
            }

            AreaMap map = AutoTiler.MapOf(rules, area);
            foreach (JsonProperty actorEntry in areaEntry.Value.EnumerateObject())
            {
                ReadActor(actorEntry, $"{areaPath}.{actorEntry.Name}", rules, area, map, state, context);
            }
        }

        return state;
    }

    private static void ReadActor(JsonProperty entry, string path, RuleSet rules, Definition area, AreaMap map, ActorPlaces state, StateReadContext context)
    {
        string actor = entry.Name;
        if (!AreaActors.CanAppearIn(rules, area, actor))
        {
            context.Dropped(path, $"'{actor}' is not an actor of area '{area.QualifiedId}'.");
            return;
        }

        if (entry.Value.ValueKind != JsonValueKind.Object)
        {
            context.Dropped(path, "An actor's place must be an object { \"at\"?, \"waypoint\"?, \"station\"? }.");
            return;
        }

        foreach (JsonProperty property in entry.Value.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Dropped($"{path}.{property.Name}", $"'{property.Name}' is not an actor place field. Fields: {string.Join(", ", Fields)}.");
        }

        if (entry.Value.TryGetProperty("at", out JsonElement at))
        {
            if (Cell(at, map) is (int x, int y))
            {
                state.SetPosition(area, actor, x, y);
            }
            else
            {
                context.Dropped($"{path}.at", $"at must be [x, y] inside area '{area.QualifiedId}'.");
            }
        }

        if (entry.Value.TryGetProperty("waypoint", out JsonElement waypoint))
        {
            if (waypoint.ValueKind == JsonValueKind.Number && waypoint.TryGetInt32(out int index) && index >= 0)
            {
                state.SetWaypoint(area, actor, index);
            }
            else
            {
                context.Dropped($"{path}.waypoint", "waypoint must be a nonnegative whole number.");
            }
        }

        if (entry.Value.TryGetProperty("station", out JsonElement station))
        {
            if (Cell(station, map) is (int x, int y))
            {
                state.SetStation(area, actor, x, y);
            }
            else
            {
                context.Dropped($"{path}.station", $"station must be [x, y] inside area '{area.QualifiedId}'.");
            }
        }

        if (entry.Value.TryGetProperty("state", out JsonElement behaviorEl))
        {
            if (behaviorEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(behaviorEl.GetString()))
            {
                state.SetBehaviorState(area, actor, behaviorEl.GetString()!);
            }
            else
            {
                context.Dropped($"{path}.state", "state must be a non-empty string.");
            }
        }

        if (entry.Value.TryGetProperty("sprite", out JsonElement spriteEl))
        {
            if (spriteEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(spriteEl.GetString()))
            {
                state.SetSpriteOverride(area, actor, spriteEl.GetString()!);
            }
            else
            {
                context.Dropped($"{path}.sprite", "sprite must be a non-empty asset ID string.");
            }
        }

        if (entry.Value.TryGetProperty("acts_every_turns", out JsonElement cadenceEl))
        {
            if (cadenceEl.ValueKind == JsonValueKind.Number && cadenceEl.TryGetInt32(out int cadence) && cadence >= 1)
            {
                state.SetActsEvery(area, actor, cadence);
            }
            else
            {
                context.Dropped($"{path}.acts_every_turns", "acts_every_turns must be a whole number >= 1.");
            }
        }

        if (entry.Value.TryGetProperty("turns_until_act", out JsonElement countdownEl))
        {
            if (countdownEl.ValueKind == JsonValueKind.Number && countdownEl.TryGetInt32(out int remaining) && remaining >= 1)
            {
                state.SetTurnCountdown(area, actor, remaining);
            }
            else
            {
                context.Dropped($"{path}.turns_until_act", "turns_until_act must be a whole number >= 1.");
            }
        }

        if (entry.Value.TryGetProperty("tags", out JsonElement tagsEl))
        {
            if (tagsEl.ValueKind == JsonValueKind.Array)
            {
                List<string> loadedTags = [];
                foreach (JsonElement t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    {
                        loadedTags.Add(t.GetString()!.Trim());
                    }
                }

                state.SetTags(area, actor, loadedTags);
            }
            else
            {
                context.Dropped($"{path}.tags", "tags must be an array of strings.");
            }
        }
    }

    private static (int X, int Y)? Cell(JsonElement json, AreaMap map) =>
        json.ValueKind == JsonValueKind.Array
        && json.GetArrayLength() == 2
        && json[0].ValueKind == JsonValueKind.Number
        && json[1].ValueKind == JsonValueKind.Number
        && json[0].TryGetInt32(out int x)
        && json[1].TryGetInt32(out int y)
        && map.Contains(x, y)
            ? (x, y)
            : null;

    private static void ReadMemory(JsonElement json, ActorPlaces state, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.$memory", "$memory must be an object mapping actor/faction IDs to key-value maps.");
            return;
        }

        foreach (JsonProperty entity in json.EnumerateObject())
        {
            if (entity.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (JsonProperty entry in entity.Value.EnumerateObject())
            {
                Value? parsed = entry.Value.ValueKind switch
                {
                    JsonValueKind.Number when entry.Value.TryGetDecimal(out decimal num) => Value.Of(num),
                    JsonValueKind.True => Value.Of(true),
                    JsonValueKind.False => Value.Of(false),
                    JsonValueKind.String => Value.Of(entry.Value.GetString()!),
                    _ => null,
                };
                if (parsed is Value val)
                {
                    state.SetMemory(entity.Name, entry.Name, val);
                }
            }
        }
    }

    private static void ReadFaults(JsonElement json, ActorPlaces state, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Array)
        {
            context.Dropped("$.$faults", "$faults must be an array of fault records.");
            return;
        }

        foreach (JsonElement item in json.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string kind = item.TryGetProperty("fault", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString()! : "custom";
            string area = item.TryGetProperty("area", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString()! : "";
            int x = item.TryGetProperty("x", out JsonElement xEl) && xEl.TryGetInt32(out int xv) ? xv : 0;
            int y = item.TryGetProperty("y", out JsonElement yEl) && yEl.TryGetInt32(out int yv) ? yv : 0;
            string owner = item.TryGetProperty("owner", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String ? oEl.GetString()! : "none";
            string? actor = item.TryGetProperty("actor", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.String ? acEl.GetString() : null;
            List<string> witnesses = [];
            if (item.TryGetProperty("witnesses", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement w in wEl.EnumerateArray())
                {
                    if (w.ValueKind == JsonValueKind.String)
                    {
                        witnesses.Add(w.GetString()!);
                    }
                }
            }

            state.Faults.Add(new FaultRecord(kind, area, x, y, owner, actor, witnesses));
        }
    }

    private static void ReadRoaming(JsonElement json, ActorPlaces state, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.$roaming", "$roaming must be an object mapping roaming party IDs to their state.");
            return;
        }

        foreach (JsonProperty entry in json.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            JsonElement obj = entry.Value;
            string area = obj.TryGetProperty("area", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString()! : "";
            int x = obj.TryGetProperty("x", out JsonElement xEl) && xEl.TryGetInt32(out int xv) ? xv : 0;
            int y = obj.TryGetProperty("y", out JsonElement yEl) && yEl.TryGetInt32(out int yv) ? yv : 0;
            int routeIndex = obj.TryGetProperty("route_index", out JsonElement riEl) && riEl.TryGetInt32(out int riv) ? riv : 0;
            int waitRemaining = obj.TryGetProperty("wait_remaining", out JsonElement wEl) && wEl.TryGetInt32(out int wv) ? wv : 1;
            string status = obj.TryGetProperty("state", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString()! : "roaming";
            bool hostile = obj.TryGetProperty("hostile", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.True;
            string? faction = obj.TryGetProperty("faction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
            bool passable = obj.TryGetProperty("passable", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.True;
            List<string> items = [];
            if (obj.TryGetProperty("items", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement it in iEl.EnumerateArray())
                {
                    if (it.ValueKind == JsonValueKind.String)
                    {
                        items.Add(it.GetString()!);
                    }
                }
            }

            string? currencyId = obj.TryGetProperty("currency", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            decimal currencyAmount = obj.TryGetProperty("currency_amount", out JsonElement caEl) && caEl.TryGetDecimal(out decimal cav) ? cav : 0m;
            string? location = obj.TryGetProperty("location", out JsonElement locEl) && locEl.ValueKind == JsonValueKind.String ? locEl.GetString() : null;
            string? targetLocation = obj.TryGetProperty("target_location", out JsonElement tlocEl) && tlocEl.ValueKind == JsonValueKind.String ? tlocEl.GetString() : null;
            string activity = obj.TryGetProperty("activity", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String ? actEl.GetString()! : string.Empty;
            decimal health = obj.TryGetProperty("health", out JsonElement hlthEl) && hlthEl.TryGetDecimal(out decimal hv) ? hv : 0m;
            List<string> log = [];
            if (obj.TryGetProperty("log", out JsonElement logEl) && logEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement le in logEl.EnumerateArray())
                {
                    if (le.ValueKind == JsonValueKind.String)
                    {
                        log.Add(le.GetString()!);
                    }
                }
            }

            Dictionary<string, Kernel.Expressions.Value> data = new(StringComparer.Ordinal);
            if (obj.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty dp in dataEl.EnumerateObject())
                {
                    data[dp.Name] = dp.Value.ValueKind switch
                    {
                        JsonValueKind.True => Kernel.Expressions.Value.Of(true),
                        JsonValueKind.False => Kernel.Expressions.Value.Of(false),
                        JsonValueKind.Number when dp.Value.TryGetDecimal(out decimal dv) => Kernel.Expressions.Value.Of(dv),
                        JsonValueKind.String => Kernel.Expressions.Value.Of(dp.Value.GetString()!),
                        _ => Kernel.Expressions.Value.Of(dp.Value.GetRawText()),
                    };
                }
            }

            state.RoamingParties[entry.Name] = new RoamingPartyState
            {
                AreaId = area,
                X = x,
                Y = y,
                RouteIndex = routeIndex,
                WaitRemaining = waitRemaining,
                Status = status,
                Hostile = hostile,
                Passable = passable,
                Faction = faction,
                Location = location,
                TargetLocation = targetLocation,
                Activity = activity,
                Health = health,
                CarriedItems = items,
                CurrencyId = currencyId,
                CurrencyAmount = currencyAmount,
                Log = log,
                Data = data,
            };
        }
    }

    private static IEnumerable<string> Keys<T>(Dictionary<string, T>? actors) => actors?.Keys ?? Enumerable.Empty<string>();

    private static void WriteCell(Utf8JsonWriter writer, string name, (int X, int Y) cell)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(cell.X);
        writer.WriteNumberValue(cell.Y);
        writer.WriteEndArray();
    }
}
