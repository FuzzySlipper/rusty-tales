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
/// <param name="By">The ID of the character who did it, or null for the party.</param>
/// <param name="Subject">The ID of the character it was done to, or null.</param>
/// <param name="Witnesses">The IDs of those who saw it when it happened.</param>
public sealed record FaultRecord(
    string FaultKind,
    string AreaId,
    int X,
    int Y,
    string Owner,
    string? By,
    string? Subject,
    IReadOnlyList<string> Witnesses);

/// <summary>Emitted when an observable fault occurs, carrying the resolving witness list.</summary>
public sealed record FaultFact(
    string FaultKind,
    string AreaId,
    int X,
    int Y,
    string Owner,
    string? By,
    string? Subject,
    IReadOnlyList<string> Witnesses) : PlayFact
{
    public override string Kind => "world.fault";

    public override string Describe() => Witnesses.Count > 0
        ? $"Fault '{FaultKind}' at ({X},{Y}) (owner {Owner}) witnessed by {string.Join(", ", Witnesses)}."
        : $"Fault '{FaultKind}' at ({X},{Y}) (owner {Owner}) went unseen.";
}

/// <summary>What a character is doing, the figure it is drawn with, or how often it acts was changed.</summary>
public sealed record BehaviorChangedFact(string Character, string Name, string State, string? Sprite, int ActsEveryTurns) : PlayFact
{
    public override string Kind => "behavior_changed";

    public override string Describe() => $"{Name} is '{State}' now.";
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
/// What characters do by themselves on a map: how they wander, patrol, chase and keep their schedules
/// (<see cref="Behavior"/>), talking to them, and what they witness and remember. Its section keeps what isn't one
/// character's own: what factions remember, the offences seen, and the roaming parties.
/// </summary>
public sealed class ActorsDomain : ITalesDomain
{
    /// <summary>What factions remember, offences seen and roaming parties, saved.</summary>
    public static ActorsSection Section { get; } = new();

    /// <summary>What each character does by itself.</summary>
    public static BehaviorCapability Behavior { get; } = new();

    /// <summary>The observe event: resolves perceiving witnesses of an act and branches on observed vs unseen.</summary>
    public static DefinitionType Observe { get; } = new(
        "observe",
        "Evaluates which aware people in the current area, the party's members included, witness an act (respecting schedule presence, awareness radius, and optional line of sight), emits a world.fault fact, records witnessed faults and optional witness memory, triggers each witness's on_witness event, and runs on_observed or on_unseen.",
        [
            new("fault", new EnumKind(["theft", "trespass", "door_force", "pickpocket", "attack", "kill", "custom"]), true, "The category of fault being observed."),
            new("owner", new TextKind(), false, "Optional owner string of the affected property or victim (for example \"faction:britain\" or \"character:town.square.smith\")."),
            new("by", new TextKind(), false, "The ID of the character who did it; without it, the party did. Whoever did it is no witness, nor are its companions when the party or one of it did."),
            new("subject", new TextKind(), false, "The ID of the character it was done to, such as the one pickpocketed or attacked."),
            new("radius", new IntegerKind(), false, "Maximum witness distance in cells, counted in steps on a grid and straight in a continuous area (default 8; each one's own awareness_radius caps it)."),
            new("los", new BooleanKind(), false, "Whether unobstructed line of sight is required to witness the act (default true)."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional [x, y] cell where the act happened; defaults to the party's current cell."),
            new("witness_state", new TextKind(), false, "A name under which each witness, and the owner when given, remembers one more (see set_memory)."),
            new("on_observed", new ReferenceKind("event"), false, "Optional event run when anyone witnesses the act (for example karma loss, fine, or arrest)."),
            new("on_unseen", new ReferenceKind("event"), false, "Optional event run when nobody witnesses the act."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "watch_theft", "kind": "observe", "fault": "theft", "owner": "faction:britain", "radius": 6, "los": true, "witness_state": "witnessed_thefts", "on_observed": "lose_karma" }""");

    /// <summary>The set_memory event: a character or a faction remembers something.</summary>
    public static DefinitionType SetMemory { get; } = new(
        "set_memory",
        "Has a character or a faction remember a value under a name, such as a suspicion or a crime. Expressions read it with memory(who, key), memory_flag(who, key) and memory_note(who, key).",
        [
            new("who", new TextKind(), true, "The character's ID, or \"faction:<id>\"."),
            new("key", new TextKind(), true, "What it is remembered under, for example \"suspicion\"."),
            new("value", new ExpressionKind(null, Roots.Campaign | Roots.Area), true, "The number, text or boolean to remember."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "mark_wanted", "kind": "set_memory", "who": "faction:britain", "key": "wanted", "value": "memory('faction:britain', 'wanted') + 1" }""");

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

    public string Description => "What characters do by themselves on a map: wandering, patrols, chasing and schedules, talking to them, and what they witness and remember; and roaming parties.";

    /// <summary>What a running campaign's factions remember, the offences seen and its roaming parties.</summary>
    public static ActorPlaces StateOf(DomainState state) => state.Get(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.CharacterCapability(Behavior);
        domain.Command(new GridTalkCommand());
        domain.Command(new ServiceCommand());
        domain.Kind(new DefinitionKind("event", Observe, RunObserve));
        domain.Kind(new DefinitionKind("event", SetMemory, RunSetMemory));
        domain.Kind(new DefinitionKind("event", MoveRoamingParty, RunMoveRoamingParty));
        domain.Kind(new DefinitionKind("event", SetRoamingState, RunSetRoamingState));
        domain.Simulation(AreaActors.Roaming);
        domain.ClockPassage(new ClockPassageObserver("schedules", (context, _) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Actors.SnapScheduled(campaign.Campaign.Area);
        }));
        const string roamingSliceType = "{ id: string; name: string; area: string; x: number; y: number; location: string | null; target_location: string | null; activity: string; health: number; route_index: number; wait_remaining: number; next_stop: number; state: string; faction: string | null; hostile: boolean; passable: boolean; members: string[]; items: string[]; currency: string | null; currency_amount: number; log: string[] }[]";
        domain.ProjectionSlice(new ProjectionSlice("roaming_parties", context => CampaignContext.Of(context).Runner.Actors.ProjectRoamingParties(), roamingSliceType));
        domain.EventPoint(RpgHooks.CharacterTurn);
        domain.HookPoint(RpgHooks.RoamingTurn);
        domain.Fact("world.fault", "An observable fault (theft, trespass, door-forcing, pickpocketing, attack/kill) with its resolving witness list.");
        domain.Fact("behavior_changed", "What a character is doing, the figure it is drawn with, or how often it acts was changed.");
        domain.Fact("party_pushed", "The party was pushed across grid cells by an actor, hazard, or script operation.");
        domain.Fact("service_set", "A character's service was turned on or off, or its goods or money are kept somewhere else.");
        domain.CharacterView(Services.View);
        domain.SetCheck("character.behavior", BehaviorChecks.Check);
        domain.SetCheck("character.services", Services.Check);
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

        public override string Description => "Starts a conversation with someone nearby on a grid, by facing, direction or name.";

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

    private sealed class ServiceCommand : Command<string?>
    {
        public override string Verb => "service";

        public override IReadOnlyList<string> Syntax => ["service [name] [service]"];

        public override string Description => "Uses a service someone nearby offers, such as a trade, or lists what they offer.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count > 1 ? string.Join(" ", words.Skip(1)) : null;
            return words.Count > 0 && words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, string? asked)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Actors.UseService(asked, campaign.Dice, campaign.FactSink);
            campaign.EnsureEmptyPartyWipeFallback();
        }
    }

    private static IDefinition? RunObserve(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Actors.RunObserve((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunSetMemory(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Actors.RunSetMemory((Definition)evt, campaign.FactSink);
    }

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
}

/// <summary>What factions and roaming parties remember, the offences seen, and where the roaming parties are.</summary>
public sealed class ActorPlaces
{
    /// <summary>What each faction (<c>faction:&lt;id&gt;</c>) and roaming party remembers, by name. A character's memory is its own.</summary>
    public SortedDictionary<string, SortedDictionary<string, Value>> Memory { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent log of witnessed faults across the campaign.</summary>
    public List<FaultRecord> Faults { get; } = [];

    /// <summary>Persistent state of campaign-level roaming character parties keyed by roaming party ID.</summary>
    public Dictionary<string, RoamingPartyState> RoamingParties { get; } = new(StringComparer.Ordinal);

    /// <summary>If a live combat was started against a roaming party, its ID so victory marks it defeated.</summary>
    public string? ActiveRoamingCombatId { get; set; }

    /// <summary>
    /// The end of the last rest that kept roaming parties still: they take no turn that comes due up to then.
    /// A time rather than a flag, so it holds for as long as the rest's time takes to pass, even when a failed
    /// wake stops it partway and it goes on after a reload.
    /// </summary>
    public long? RoamingHeldUntilMs { get; set; }

    /// <summary>What <paramref name="who"/> remembers, to read or add to.</summary>
    public SortedDictionary<string, Value> MemoryOf(string who)
    {
        if (!Memory.TryGetValue(who, out SortedDictionary<string, Value>? memory))
        {
            memory = new SortedDictionary<string, Value>(StringComparer.Ordinal);
            Memory[who] = memory;
        }

        return memory;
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
            || string.Equals(f.Subject, filter, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// <c>{ "memory"?, "faults"?, "roaming"?, "roaming_held_until"?, "active_roaming_combat"? }</c>. Where a character
/// stands, what it is doing and what it remembers are saved with the character.
/// </summary>
public sealed class ActorsSection : StateSection<ActorPlaces>
{
    public override string Id => "actors";

    public override int Version => 3;

    public override ActorPlaces Create() => new();

    public override void Write(Utf8JsonWriter writer, ActorPlaces state)
    {
        if (state.Memory.Values.Any(memory => memory.Count > 0))
        {
            writer.WriteStartObject("memory");
            foreach ((string who, SortedDictionary<string, Value> memory) in state.Memory.Where(entry => entry.Value.Count > 0))
            {
                writer.WriteStartObject(who);
                BehaviorCapability.WriteMemory(writer, memory);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.Faults.Count > 0)
        {
            writer.WriteStartArray("faults");
            foreach (FaultRecord fault in state.Faults)
            {
                writer.WriteStartObject();
                writer.WriteString("fault", fault.FaultKind);
                writer.WriteString("area", fault.AreaId);
                writer.WriteNumber("x", fault.X);
                writer.WriteNumber("y", fault.Y);
                writer.WriteString("owner", fault.Owner);
                if (fault.By is not null)
                {
                    writer.WriteString("by", fault.By);
                }

                if (fault.Subject is not null)
                {
                    writer.WriteString("subject", fault.Subject);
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
            writer.WriteStartObject("roaming");
            foreach ((string id, RoamingPartyState rp) in state.RoamingParties.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(id);
                writer.WriteString("area", rp.AreaId);
                writer.WriteNumber("x", rp.X);
                writer.WriteNumber("y", rp.Y);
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
            writer.WriteNumber("roaming_held_until", held);
        }

        if (state.ActiveRoamingCombatId is not null)
        {
            writer.WriteString("active_roaming_combat", state.ActiveRoamingCombatId);
        }
    }

    public override ActorPlaces Read(JsonElement json, StateReadContext context)
    {
        ActorPlaces state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The actors state must be an object.");
            return state;
        }

        foreach (JsonProperty entry in json.EnumerateObject())
        {
            switch (entry.Name)
            {
                case "memory" when entry.Value.ValueKind == JsonValueKind.Object:
                    foreach (JsonProperty who in entry.Value.EnumerateObject().Where(who => who.Value.ValueKind == JsonValueKind.Object))
                    {
                        BehaviorCapability.ReadMemory(who.Value, state.MemoryOf(who.Name));
                    }

                    break;
                case "faults":
                    ReadFaults(entry.Value, state, context);
                    break;
                case "roaming":
                    ReadRoaming(entry.Value, state, context);
                    break;
                case "roaming_held_until" when entry.Value.ValueKind == JsonValueKind.Number:
                    state.RoamingHeldUntilMs = entry.Value.GetInt64();
                    break;
                case "active_roaming_combat" when entry.Value.ValueKind == JsonValueKind.String:
                    state.ActiveRoamingCombatId = entry.Value.GetString();
                    break;
                default:
                    context.Dropped($"$.{entry.Name}", $"'{entry.Name}' is not part of the actors state, or isn't in its shape.");
                    break;
            }
        }

        return state;
    }

    private static void ReadFaults(JsonElement json, ActorPlaces state, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Array)
        {
            context.Dropped("$.faults", "faults must be an array of fault records.");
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
            string? actor = item.TryGetProperty("subject", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.String ? acEl.GetString() : null;
            string? by = item.TryGetProperty("by", out JsonElement byEl) && byEl.ValueKind == JsonValueKind.String ? byEl.GetString() : null;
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

            state.Faults.Add(new FaultRecord(kind, area, x, y, owner, by, actor, witnesses));
        }
    }

    private static void ReadRoaming(JsonElement json, ActorPlaces state, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.roaming", "roaming must be an object mapping roaming party IDs to their state.");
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
}
