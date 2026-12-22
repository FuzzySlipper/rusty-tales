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
/// character's own: what factions remember and the offences seen.
/// </summary>
public sealed class ActorsDomain : ITalesDomain
{
    /// <summary>What factions remember and offences seen, saved.</summary>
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

    public string Id => "actors";

    public string Description => "What characters do by themselves on a map: wandering, patrols, chasing and schedules, talking to them, and what they witness and remember; and parties that go round a route.";

    /// <summary>What a running campaign's factions remember, and the offences seen.</summary>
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
        domain.Simulation(AreaActors.Roaming);
        domain.ClockPassage(new ClockPassageObserver("schedules", (context, _) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Actors.SnapScheduled(campaign.Campaign.Area);
        }));
        domain.EventPoint(RpgHooks.CharacterTurn);
        domain.HookPoint(RpgHooks.RoamingTurn);
        domain.Fact("world.fault", "An observable fault (theft, trespass, door-forcing, pickpocketing, attack/kill) with its resolving witness list.");
        domain.Fact("behavior_changed", "What a character is doing, the figure it is drawn with, or how often it acts was changed.");
        domain.Fact("party_pushed", "The party was pushed across grid cells by an actor, hazard, or script operation.");
        domain.Fact("service_set", "A character's service was turned on or off, or its goods or money are kept somewhere else.");
        domain.CharacterView(Services.View);
        domain.SetCheck("character.behavior", BehaviorChecks.Check);
        domain.SetCheck("character.services", Services.Check);
        domain.SetCheck("campaign.roaming-turn", CheckRoamingTurn);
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

    private static void CheckRoamingTurn(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition campaign in CampaignContext.RulesOf(definitions).OfType(DefinitionTypes.Campaign))
        {
            if (campaign.Json.TryGetProperty("roaming_turn_minutes", out JsonElement turn) && turn.GetDecimal() <= 0m)
            {
                (string module, string file, string path) = campaign.DiagnosticLocation("$.roaming_turn_minutes");
                report(new ModuleDiagnostic("campaign.roaming-turn", "roaming_turn_minutes must be more than 0. To move parties along their routes only from scripts, set roaming_auto_advance to false.", module, file, path));
            }
        }
    }
}

/// <summary>What factions remember, the offences seen, and until when parties with a route stand still.</summary>
public sealed class ActorPlaces
{
    /// <summary>What each faction (<c>faction:&lt;id&gt;</c>) remembers, by name. A character's memory is its own.</summary>
    public SortedDictionary<string, SortedDictionary<string, Value>> Memory { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent log of witnessed faults across the campaign.</summary>
    public List<FaultRecord> Faults { get; } = [];

    /// <summary>
    /// The end of the last rest that kept parties with a route still: they take no turn that comes due up to then.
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
/// <c>{ "memory"?, "faults"?, "roaming_held_until"? }</c>. Where a character
/// stands, what it is doing and what it remembers are saved with the character.
/// </summary>
public sealed class ActorsSection : StateSection<ActorPlaces>
{
    public override string Id => "actors";

    public override int Version => 4;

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

        if (state.RoamingHeldUntilMs is long held)
        {
            writer.WriteNumber("roaming_held_until", held);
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
                case "roaming_held_until" when entry.Value.ValueKind == JsonValueKind.Number:
                    state.RoamingHeldUntilMs = entry.Value.GetInt64();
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
}
