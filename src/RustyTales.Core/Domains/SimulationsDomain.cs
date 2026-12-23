using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>
/// Groups of the distant world, woken when they are due: the clock work that wakes them, the
/// <c>simulations</c> save section, and the operations that start, stop and message them. The
/// groups' own rules belong to the modules and domains that declare the simulations.
/// </summary>
public sealed class SimulationsDomain : ITalesDomain
{
    private static readonly Field SimulationField = new("simulation", new TypeNameKind("SimulationName", "a simulation: one of this module's by name, a directly required module's as module:name, or one of Tales' own that take messages, such as actors:roaming", JsonValueKind.String), true, "The simulation the group belongs to.");

    private static readonly Field GroupField = new("group", new TextKind(), true, "The group's ID, unique in its simulation.");

    /// <summary>Script operation <c>{ "op": "start_group", "simulation": text, "group": text, "state": record, "next"?: ms }</c>.</summary>
    public static DefinitionType StartGroupOp { get; } = new(
        "start_group",
        "Starts a group of a simulation (scripts.simulations) with its first state. Tales wakes it at next; without next it sleeps until a message comes.",
        [
            SimulationField,
            GroupField,
            new("state", new TypeNameKind("GroupState", "a record that fits the simulation's state"), true, "The group's first state."),
            new("next", new NumberKind(), false, "When to wake it first: a calendar time (campaign.game_ms) later than now."),
            new("areas", new ListKind(new ReferenceKind("area")), false, "Areas it is tied to. It is woken as the player enters one, to hand over who is there, and told who is still there when the player leaves."),
        ],
        """{ "op": "start_group", "simulation": "floors", "group": "cellar", "state": { "food": 300 }, "next": 86400000 }""");

    /// <summary>Script operation <c>{ "op": "stop_group", "simulation": text, "group": text }</c>.</summary>
    public static DefinitionType StopGroupOp { get; } = new(
        "stop_group",
        "Stops a group for good. Its state and whatever is waiting for it are gone.",
        [SimulationField, GroupField],
        """{ "op": "stop_group", "simulation": "floors", "group": "cellar" }""");

    /// <summary>Script operation <c>{ "op": "send", "simulation": text, "group": text, "at"?: ms, "message": value }</c>.</summary>
    public static DefinitionType SendOp { get; } = new(
        "send",
        "Sends a group a message, which wakes it when the message is due. send({ ... }) is the same operation, and the form a wake may use without asking for a reply.",
        [
            SimulationField,
            GroupField,
            new("at", new NumberKind(), false, "When it is due: a calendar time (campaign.game_ms), now or later. Default now."),
            new("message", new TypeNameKind("GroupMessageBody", "a value that fits the simulation's message", null), true, "What it says."),
        ],
        """{ "op": "send", "simulation": "floors", "group": "cellar", "message": { "kind": "stolen", "food": 100 } }""");

    /// <summary>Script operation <c>{ "op": "settle_moment" }</c>.</summary>
    public static DefinitionType SettleMomentOp { get; } = new(
        "settle_moment",
        "Wakes any simulation groups (and chained due clock work) already due at the current moment without advancing the clock, printing time-advance text, or raising clock.jumped. Preserves the approved pass order and deterministic scheduled dice.",
        [],
        """{ "op": "settle_moment" }""");

    private const string DirectsWhom = "A group directs a character, or a party that travels together as one; a party whose members go their own ways is each of its living members.";

    private static readonly Field ClaimedCharacter = new("character", new TextKind(), false, "The character's ID. Give this or party.");

    private static readonly Field ClaimedParty = new("party", new TextKind(), false, "The party's ID.");

    private static readonly Field SplitField = new("split", new BooleanKind(), false, "Whether the character leaves the party they travel with in the same step. Without it, someone in such a party can't be named alone.");

    private static readonly Field CargoField = new("cargo", new ListKind(new TextKind()), false, "Places of item copies that go with them, as items_in gives them: into the character's own pack, or what the party carries in common.");

    private static Field OptionalSimulation(string whose) => new("simulation", new TypeNameKind("SimulationName", "a simulation of this module by name, or a directly required module's as module:name", JsonValueKind.String), false, $"The simulation of {whose}. In a group's request, that group's when it is left out.");

    private static Field OptionalGroup(string whose) => new("group", new TextKind(), false, $"The ID of {whose}. In a group's request, that group when it is left out.");

    /// <summary>Script operation <c>claim</c>: a group begins to direct someone nobody directs.</summary>
    public static DefinitionType ClaimOp { get; } = new(
        "claim",
        "Has a group direct a character or party, which nobody else does: from then on only its requests move them, no schedule or route does, and they take no part in the area being played. " + DirectsWhom + " Their wounds and belongings stay as they are. Refused for the player's own, the dead, anyone in a fight or waiting for the player, anyone directed already, and when they would still be in the area being played. All of it happens, or nothing.",
        [
            ClaimedCharacter,
            ClaimedParty,
            OptionalSimulation("the group that directs them"),
            OptionalGroup("the group that directs them"),
            new("position", new OrNullKind(Placing.Kind), false, "Where they are from then on, outside the area being played; null takes them off the map. Without it they stay where they are."),
            new("timers", new EnumKind(["run", "hold"]), false, "hold makes the timers of their conditions, and of those on what they wear and carry, wait until the claim ends. Default run."),
            SplitField,
            CargoField,
        ],
        """{ "op": "claim", "party": "tale.party.repair_crew", "simulation": "journeys", "group": "gate", "position": null }""");

    /// <summary>Script operation <c>transfer_claim</c>: another group directs someone from now on.</summary>
    public static DefinitionType TransferClaimOp { get; } = new(
        "transfer_claim",
        "Has another group direct someone a group directs already, in one step: a capture, or a change of plans. " + DirectsWhom + " They stay where they are. The group that didn't ask for it is told. A group that passes on its own people asks for this in a request of its own, and its wake is run after the others due at that moment.",
        [
            ClaimedCharacter,
            ClaimedParty,
            OptionalSimulation("the group that directs them from now on"),
            OptionalGroup("the group that directs them from now on"),
            new("timers", new EnumKind(["run", "hold"]), false, "Whether the timers of their conditions go on or wait. Without it, as before."),
            SplitField,
            CargoField,
        ],
        """{ "op": "transfer_claim", "character": "tale.osk", "split": true, "simulation": "gangs", "group": "river" }""");

    /// <summary>Script operation <c>hand_over</c>: nobody directs someone any more.</summary>
    public static DefinitionType HandOverOp { get; } = new(
        "hand_over",
        "Ends the claim on someone, and says where they are: also in the area being played, where they are live in the same step. " + DirectsWhom + " In a group's request, it must be the one that directs them; the request must be for this operation itself, not for an action that uses it, and the wake is run after the others due at that moment, so it has heard of whoever was lost.",
        [
            ClaimedCharacter,
            ClaimedParty,
            OptionalSimulation("the group that directs them"),
            OptionalGroup("the group that directs them"),
            new("position", new OrNullKind(Placing.Kind), false, "Where they are now, as set_position takes it; null is on no map. Without it they stay where they are."),
            SplitField,
            CargoField,
        ],
        """{ "op": "hand_over", "party": "tale.party.repair_crew", "position": { "area": "tale:sluice", "at": [4, 2] } }""");

    public string Id => "simulations";

    public string Description => "Simulations: groups of the distant world that modules and domains declare, each woken when it is due, with messages between them.";

    /// <summary>Whether a failed wake has stopped time in <paramref name="state"/>'s game.</summary>
    public static GroupFailure? FailureIn(DomainState state) => state.Find(SimulationsSection.Instance)?.Failure;

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(SimulationsSection.Instance);
        domain.ClockWork(new ClockWork(
            "simulations.groups",
            ClockPhase.Events,
            context => Groups.NextDueMs(context) is long at ? new ClockDeadline(ClockTimeBasis.Calendar, at) : null,
            Groups.WakeNext,
            Groups.InPass));
        domain.ScriptOperation(new ScriptOperation(StartGroupOp, ApplyStart));
        domain.ScriptOperation(new ScriptOperation(StopGroupOp, ApplyStop));
        domain.ScriptOperation(new ScriptOperation(SendOp, ApplySend));
        domain.ScriptOperation(new ScriptOperation(SettleMomentOp, ApplySettleMoment));
        domain.ScriptOperation(new ScriptOperation(ClaimOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            GroupState group = GroupNamed(context, json) ?? throw new ScriptValueException("claim needs simulation and group, the group that directs them, outside a group's request");
            IReadOnlyList<Directed> who = Named(campaign, json, out bool split);
            CharacterPosition? to = PositionIn(campaign, "claim", json, out bool placed);
            SharedOperation.Refused(campaign.Runner.Claims.Claim(group, who, json.OptionalText("timers") == "hold", split, placed, to, Cargo(campaign, json), campaign.Dice, campaign.FactSink));
        }));
        domain.ScriptOperation(new ScriptOperation(TransferClaimOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            GroupState group = GroupNamed(context, json) ?? throw new ScriptValueException("transfer_claim needs simulation and group, the group that directs them from now on, outside a group's request");
            IReadOnlyList<Directed> who = Named(campaign, json, out bool split);
            if (group != context.State.Get(SimulationsSection.Instance).Requester)
            {
                AskedDirectly(campaign, TransferClaimOp, who);
            }

            SharedOperation.Refused(campaign.Runner.Claims.Transfer(group, who, json.OptionalText("timers") is string timers ? timers == "hold" : null, split, Cargo(campaign, json), campaign.Dice, campaign.FactSink));
        }, PassesOn));
        domain.ScriptOperation(new ScriptOperation(HandOverOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            GroupState? group = GroupNamed(context, json);
            IReadOnlyList<Directed> who = Named(campaign, json, out bool split);
            AskedDirectly(campaign, HandOverOp, who);
            CharacterPosition? to = PositionIn(campaign, "hand_over", json, out bool placed);
            SharedOperation.Refused(campaign.Runner.Claims.HandOver(group, who, split, placed, to, Cargo(campaign, json), campaign.Dice, campaign.FactSink));
        }, (_, _) => true));
        domain.Fact("claim", "A group began to direct a character or party, passed them on or handed them over, or their death ended it.");
        domain.Fact("people_absent", "The player came where a group's people might have been, and the group couldn't be woken to say who is there.");
        domain.Fact("group_failed", "A group's wake failed: nothing it did was kept, and time stopped there until `simulation retry` or `simulation set_aside`.");
        domain.ProjectionSlice(new ProjectionSlice(
            "simulations",
            Project,
            "{ readonly groups: readonly { readonly simulation: string; readonly group: string; readonly next: number | null; readonly settled: number; readonly waiting: number; readonly running: boolean; readonly directs: readonly string[] }[]; readonly failure: { readonly simulation: string; readonly group: string; readonly at: number; readonly date: string; readonly cause: string } | null } | null"));
    }

    /// <summary>Whether a <c>transfer_claim</c> that <paramref name="wake"/> asks for gives someone to another group. One that takes them doesn't wait: it is a loss to the other.</summary>
    private static bool PassesOn(GroupWake wake, JsonElement json)
    {
        string own = wake.Simulation;
        string? named = json.OptionalText("simulation");
        string? simulation = named is null || named.Contains(':', StringComparison.Ordinal) ? named : $"{own[..own.IndexOf(':', StringComparison.Ordinal)]}:{named}";
        return simulation is not null && (simulation != own || json.OptionalText("group") != wake.Id);
    }

    /// <summary>
    /// Refuses a group that gives up its people through an action or event it asked for. Only a request for
    /// <paramref name="operation"/> itself can wait until the group has heard what else happens at that moment.
    /// </summary>
    private static void AskedDirectly(CampaignContext campaign, DefinitionType operation, IReadOnlyList<Directed> who)
    {
        SimulationsState all = campaign.Campaign.Domains.Get(SimulationsSection.Instance);
        if (all.Requester is GroupState group && all.Requested != operation && who.Any(one => all.DirectorOf(one.Id) == group || (one.Character is Character character && campaign.Runner.Claims.DirectorOf(character) == group)))
        {
            throw new ScriptRefusedException($"{operation.Name} gives up people the group directs, so it needs a group.request of its own, not one inside an action or event. Then the group hears first of whoever is lost at the same moment.");
        }
    }

    private static void ApplyStart(DomainContext context, JsonElement json)
    {
        Simulation simulation = OwnedByModule(context, SimulationOf(context, json));
        string id = json.GetProperty("group").GetString()!;
        CampaignContext campaign = CampaignContext.Of(context);
        IReadOnlyList<string> areas = json.TryGetProperty("areas", out JsonElement tied)
            ? [.. tied.EnumerateArray().Select(area => Placing.AreaNamed(campaign, "start_group", area.GetString()!).QualifiedId).Distinct(StringComparer.Ordinal)]
            : [];
        SharedOperation.Refused(Groups.Start(context, simulation, id, Fitting(json.GetProperty("state"), simulation.State, "state"), TimeOf(json, "next"), areas));
    }

    private static void ApplyStop(DomainContext context, JsonElement json)
    {
        SharedOperation.Refused(CampaignContext.Of(context).Runner.Claims.Stop(OwnedByModule(context, SimulationOf(context, json)).Id, json.GetProperty("group").GetString()!));
    }

    /// <summary>The group an operation about people names, else the one whose request it is, else null.</summary>
    private static GroupState? GroupNamed(DomainContext context, JsonElement json)
    {
        SimulationsState all = context.State.Get(SimulationsSection.Instance);
        string? id = json.OptionalText("group");
        if (id is null != json.OptionalText("simulation") is null)
        {
            throw new ScriptValueException("give both simulation and group, or neither");
        }

        if (id is null)
        {
            return all.Requester;
        }

        Simulation simulation = SimulationOf(context, json);
        if (context.Domains!.Simulations.Contains(simulation))
        {
            throw new ScriptValueException($"{simulation.Id} is Tales' own, and its groups direct nobody");
        }

        return all.Find(simulation.Id, id) ?? throw new ScriptRefusedException($"{simulation.Id} has no group \"{id}\".");
    }

    /// <summary>Whom an operation about people names, and whether they leave the party they travel with for it.</summary>
    private static IReadOnlyList<Directed> Named(CampaignContext campaign, JsonElement json, out bool split)
    {
        split = false;
        string? characterId = json.OptionalText("character");
        string? partyId = json.OptionalText("party");
        if (characterId is null == partyId is null)
        {
            throw new ScriptValueException("give character or party, one of them");
        }

        if (partyId is not null)
        {
            CharacterParty party = campaign.Runner.Parties.Find(partyId) ?? throw new ScriptRefusedException($"no party has the ID '{partyId}'.");
            if (campaign.Runner.Parties.IsPlayers(party))
            {
                throw new ScriptRefusedException("no group directs the player's party.");
            }

            if (party.Together)
            {
                return [new Directed(null, party)];
            }

            List<Directed> living = [.. party.Members.Where(member => !member.Durable.Dead).Select(member => new Directed(member, null))];
            return living.Count > 0 ? living : throw new ScriptRefusedException($"nobody in {party.Name} is alive.");
        }

        Character character = campaign.Campaign.Characters.AllCharacters.Find(characterId!) ?? throw new ScriptRefusedException($"no character has the ID '{characterId}'.");
        if (campaign.Campaign.Party.Contains(character))
        {
            throw new ScriptRefusedException($"{character.Name} is one of the player's own.");
        }

        if (character.Party is { Together: true } theirs)
        {
            split = json.OptionalBoolean("split") is true
                ? true
                : throw new ScriptRefusedException($"{character.Name} travels with {theirs.Name} ({theirs.Id}); name the party, or give split: true to take them out of it.");
        }

        return [new Directed(character, null)];
    }

    private static CharacterPosition? PositionIn(CampaignContext campaign, string operation, JsonElement json, out bool given)
    {
        given = json.TryGetProperty("position", out JsonElement position);
        if (!given || position.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (!position.TryGetProperty("area", out _) && campaign.Runner.Claims.LiveArea is null)
        {
            throw new ScriptRefusedException($"{operation}: position needs an area: the player's party is on a journey.");
        }

        return Placing.Resolve(campaign, position, area => Placing.AreaNamed(campaign, operation, area), out string? nowhere) ?? throw new ScriptRefusedException($"{operation}: {nowhere}");
    }

    private static IReadOnlyList<ResolvedItemPlace> Cargo(CampaignContext campaign, JsonElement json)
    {
        if (!json.TryGetProperty("cargo", out JsonElement places))
        {
            return [];
        }

        List<ResolvedItemPlace> cargo = [];
        foreach (string key in places.EnumerateArray().Select(place => place.GetString()!))
        {
            ResolvedItemPlace item = ItemPlaceResolver.TryResolve(campaign.Runner, key) ?? throw new ScriptRefusedException($"no item is at '{key}'.");
            if (cargo.Any(taken => Within(taken.Place.Key, item.Place.Key) || Within(item.Place.Key, taken.Place.Key)))
            {
                throw new ScriptRefusedException($"cargo names what is at '{key}' twice.");
            }

            cargo.Add(item);
        }

        return cargo;

        // What is in a container goes with it: its place begins with the container's.
        static bool Within(string outer, string inner) => inner == outer || (inner.StartsWith(outer, StringComparison.Ordinal) && !char.IsDigit(inner[outer.Length]));
    }

    private static void ApplySend(DomainContext context, JsonElement json)
    {
        Simulation simulation = SimulationOf(context, json);
        if (simulation.Message is not ScriptSchemaType shape)
        {
            throw new ScriptValueException($"{simulation.Id} takes no messages; declare their shape as \"message\" in its scripts.simulations entry");
        }

        SharedOperation.Refused(Groups.Send(context, simulation.Id, json.GetProperty("group").GetString()!, TimeOf(json, "at"), Fitting(json.GetProperty("message"), shape, "message")));
    }

    private static Simulation SimulationOf(DomainContext context, JsonElement json)
    {
        return context.Scripts!.SimulationFor(context.OperatingModule!, json.GetProperty("simulation").GetString()!);
    }

    private static Simulation OwnedByModule(DomainContext context, Simulation simulation) =>
        context.Domains!.Simulations.Contains(simulation)
            ? throw new ScriptValueException($"{simulation.Id} is Tales' own, which starts and stops its groups itself; scripts can only message and read them")
            : simulation;

    private static JsonElement Fitting(JsonElement value, ScriptSchemaType shape, string field)
    {
        List<string> wrong = [];
        JsonElement? fitted = ScriptSchema.NormalizeJson(value, shape, field, (path, message) => wrong.Add($"{path}: {message}"));
        return fitted ?? throw new ScriptValueException(string.Join(" ", wrong));
    }

    /// <summary>A calendar time, taken up to the next whole millisecond so nothing is early.</summary>
    private static long? TimeOf(JsonElement json, string field)
    {
        if (!json.TryGetProperty(field, out JsonElement value))
        {
            return null;
        }

        decimal ms = value.GetDecimal();
        return ms is >= 0 and <= long.MaxValue
            ? (long)Math.Ceiling(ms)
            : throw new ScriptValueException($"{field} must be a calendar time in milliseconds, 0 or more, not {ms}");
    }

    private static void ApplySettleMoment(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Runner.TimeRefusal is string refusal)
        {
            throw new ScriptRefusedException(refusal);
        }

        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("settle_moment cannot run while a turn-based combat is active.");
        }

        campaign.Runner.SettleCurrentMoment(context.Dice?.Random ?? Kernel.Random.DeterministicRandom.Shared, campaign.FactSink);
    }

    /// <summary>Which groups there are, when each is next due and what stopped time, without their states.</summary>
    private static JsonNode? Project(DomainContext context)
    {
        SimulationsState state = context.State.Get(SimulationsSection.Instance);
        if (state.Simulations.Count == 0)
        {
            return null;
        }

        JsonArray groups = [];
        foreach (GroupState group in state.All)
        {
            groups.Add((JsonNode)new JsonObject
            {
                ["simulation"] = group.Simulation,
                ["group"] = group.Id,
                ["next"] = group.NextMs,
                ["settled"] = group.SettledMs,
                ["waiting"] = group.Inbox.Count,
                ["running"] = !group.SetAside,
                ["directs"] = new JsonArray([.. group.Directs.Keys.Select(id => (JsonNode)id)]),
            });
        }

        return new JsonObject
        {
            ["groups"] = groups,
            ["failure"] = state.Failure is not GroupFailure failure ? null : new JsonObject
            {
                ["simulation"] = failure.Simulation,
                ["group"] = failure.Group,
                ["at"] = failure.AtMs,
                ["date"] = context.CalendarText(failure.AtMs),
                ["cause"] = failure.Cause,
            },
        };
    }
}
