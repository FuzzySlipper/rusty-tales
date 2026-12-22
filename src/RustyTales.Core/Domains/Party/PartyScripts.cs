using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>What scripts read of a party beside its members, and how they make parties and change them.</summary>
internal static class PartyScripts
{
    private static readonly Field PartyId = new("party", new TextKind(), true, "The party's ID.");

    /// <summary>What create_party and set_party both take.</summary>
    private static readonly IReadOnlyList<Field> Settings =
    [
        new("name", new TextKind(), false, "What the party is called."),
        new("leader", new TextKind(), false, "ID of the member who leads it, instead of the first."),
        new("together", new BooleanKind(), false, "Whether it travels as one. Those who gather do so where their leader is; those who part stand where the party was."),
        new("fallen", new EnumKind([PartyFields.Carried, PartyFields.Left]), false, "Whether it carries its dead along or leaves them where they fell. Leaving them begins with the next to die."),
        new("formation", new OrNullKind(new ReferenceKind("formation")), false, "The formation its members stand in when they fight on boards, or null for none."),
        new("location", new OrNullKind(new TextKind()), false, "Where it is in the module's own idea of the world, or null. No rule reads it."),
        new("target_location", new OrNullKind(new TextKind()), false, "Where it is going in the module's own idea of the world, or null."),
        new("on_route", new BooleanKind(), false, "Whether it follows its definition's route. While false it stays where it is put, and roaming.turn is still asked."),
    ];

    private static readonly DefinitionType CreateParty = new(
        "create_party",
        "Makes a party. Its ID is the one party_id(key, definition) gives, so it is known in advance; a key can be used once. With a definition it starts as that says, with its own members made. It is on no map unless position or the definition says where, except that the first member of a new party who stands somewhere brings it there.",
        [
            new("key", new TextKind(), true, "What tells it from others this module makes: lowercase letters, digits, underscores and hyphens, starting with a letter."),
            new("definition", new ReferenceKind("party"), false, "The party definition to make it from."),
            new("members", new ListKind(new TextKind()), false, "IDs of characters who join it, in order, after those its definition makes. Each leaves the party they were in."),
            new("position", new OrNullKind(Placing.Kind), false, "Where it starts, as set_position takes it."),
            .. Settings,
        ],
        """{ "op": "create_party", "key": "repair_crew", "name": "Repair crew", "members": ["tale.mira", "tale.osk"], "position": { "area": "tale:sluice", "at": [4, 2] } }""");

    private static readonly DefinitionType SetParty = new(
        "set_party",
        "Changes a party: its name, leader, formation, order, whether it travels as one, what it does with its dead, and where it is in the module's own idea of the world. What isn't given stays. set_position moves it on the map.",
        [
            PartyId,
            new("order", new ListKind(new TextKind()), false, "Every member's ID, in the new order."),
            .. Settings,
        ],
        """{ "op": "set_party", "party": "tale.party.repair_crew", "location": "crossroads", "fallen": "left" }""");

    private static readonly DefinitionType JoinParty = new(
        "join_party",
        "Adds a character to a party. They leave the party they were in, and bring everything they have. The player's party takes people up to its campaign maximum.",
        [
            PartyId,
            new("character", new TextKind(), true, "ID of who joins."),
            new("at", new IntegerKind(), false, "Their place in its order, from 1. Without it, last."),
        ],
        """{ "op": "join_party", "party": "tale.party.repair_crew", "character": "tale.mira" }""");

    private static readonly DefinitionType LeaveParty = new(
        "leave_party",
        "Takes a character out of their party. They stay standing where it is now, and the others go on with what it carries in common. When the last member leaves, the party ends: its stash is put down there, or goes to them when they are on no map.",
        [new("character", new TextKind(), true, "ID of who leaves.")],
        """{ "op": "leave_party", "character": "tale.mira" }""");

    /// <summary>What <c>party(id)</c> gives beside the ID, leader and members.</summary>
    public static IReadOnlyList<CharacterField> Fields { get; } =
    [
        Field(new("name", ExprType.Text, "What the party is called."), (_, party) => ScriptArg.Of(party.Name)),
        Field(new("definition", ExprType.Text, "Qualified ID of the definition it was made from, or null.", Nullable: true), (_, party) => TextOrNull(party.Definition?.QualifiedId)),
        Field(new("together", ExprType.Boolean, "Whether it travels as one, with one position for all its members."), (_, party) => ScriptArg.Of(party.Together)),
        Field(ScriptField.RecordOf("position", ScriptCharacters.Position, "Where it is while it travels together, or null when it is on no map or its members travel apart.", nullable: true), (campaign, party) =>
            ScriptCharacters.PositionRecord(campaign.Runner.Parties.At(party))),
        Field(ScriptField.RecordOf("director", ScriptCharacters.Director, "The group that directs it as one, or null. In a party whose members travel apart, each has their own.", nullable: true), (campaign, party) =>
            campaign.Runner.Claims.DirectorOf(party) is GroupState group ? ScriptCharacters.DirectorRecord(group, group.Directs[party.Id]) : ScriptArg.Null),
        Field(new("fallen", ExprType.Text, "What happens to its dead: \"carried\" or \"left\"."), (_, party) => ScriptArg.Of(PartyFields.Fallen(party))),
        Field(new("formation", ExprType.Text, "Qualified ID of its formation, or null.", Nullable: true), (_, party) => TextOrNull(party.Formation?.QualifiedId)),
        Field(new("location", ExprType.Text, "Where it is in the module's own idea of the world, or null.", Nullable: true), (_, party) => TextOrNull(party.Location)),
        Field(new("target_location", ExprType.Text, "Where it is going in the module's own idea of the world, or null.", Nullable: true), (_, party) => TextOrNull(party.TargetLocation)),
        Field(new("on_route", ExprType.Boolean, "Whether it follows its definition's route, when it has one."), (_, party) => ScriptArg.Of(party.OnRoute)),
        Field(new("balances", ExprType.Number, "The money it holds in common by currency ID. The player's characters each hold their own.", Map: true), (_, party) =>
            ScriptArg.Record([.. party.Balances.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => (entry.Key, ScriptArg.Of(entry.Value)))])),
    ];

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptOperation(new ScriptOperation(CreateParty, Create));
        domain.ScriptOperation(new ScriptOperation(SetParty, Set));
        domain.ScriptOperation(new ScriptOperation(JoinParty, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CharacterParty party = Named(campaign, "join_party", json);
            Character character = Someone(campaign, "join_party", json.GetProperty("character").GetString()!);
            Refuse("join_party", campaign.Runner.Parties.Join(party, character, json.OptionalInt32("at") - 1, campaign.FactSink));
        }));
        domain.ScriptOperation(new ScriptOperation(LeaveParty, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            Refuse("leave_party", campaign.Runner.Parties.Leave(Someone(campaign, "leave_party", json.GetProperty("character").GetString()!), campaign.FactSink));
        }));
        domain.Fact("party_created", "A script made a party: its ID and name.");
    }

    /// <summary>What gives a party made by <paramref name="module"/> its ID.</summary>
    internal static CharacterSource SourceOf(string module, Definition? definition, string key) => new(definition?.QualifiedId ?? $"{module}:party", KeyedBy: module, Key: key);

    private static void Create(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string module = context.OperatingModule ?? throw new ScriptValueException("create_party runs only as a script's op");
        Definition? definition = json.OptionalText("definition") is string id ? DefinitionNamed(campaign, "create_party", id) : null;
        List<Character> members = json.TryGetProperty("members", out JsonElement list) ? [.. list.EnumerateArray().Select(member => Someone(campaign, "create_party", member.GetString()!))] : [];
        if (definition is null && members.Count == 0)
        {
            throw new ScriptValueException("create_party needs members, or a definition that has some.");
        }

        CharacterPosition? position = null;
        bool placed = json.TryGetProperty("position", out JsonElement place);
        if (placed && place.ValueKind != JsonValueKind.Null)
        {
            position = Placing.Resolve(campaign, place, area => Placing.AreaNamed(campaign, "create_party", area), out string? nowhere) ?? throw new ScriptRefusedException($"create_party: {nowhere}");
        }

        // Everything that could refuse it comes first, since the key can be used only once.
        List<string> everyone = [.. definition is null ? [] : PartyFields.Written(campaign.Rules, campaign.Campaign, definition), .. members.Select(member => member.Id)];
        Refuse("create_party", everyone.GroupBy(id => id).FirstOrDefault(named => named.Count() > 1) is { } twice ? $"{twice.Key} would be in it twice." : campaign.Runner.Parties.WhyNotFree(members));
        FormationNamed(campaign, "create_party", json);
        if (json.OptionalText("leader") is string leader && !everyone.Contains(leader))
        {
            throw new ScriptRefusedException($"create_party: '{leader}' isn't one of its members.");
        }

        Claims claims = campaign.Runner.Claims;
        Refuse("create_party", json.OptionalBoolean("together") is false ? null : claims.GatherRefusal("the party", members));
        Refuse("create_party", placed ? claims.MoveRefusal(members, position) : null);
        if (definition is not null
            && (definition.Json.TryGetProperty("members", out _) || definition.Json.TryGetProperty("position", out _))
            && members.FirstOrDefault(member => claims.DirectorOf(member) is not null) is Character directed)
        {
            Refuse("create_party", $"{directed.Name} is directed by a group, and {definition.QualifiedId} has members or a position of its own, which that group doesn't direct.");
        }

        CharacterSource source = SourceOf(module, definition, json.GetProperty("key").GetString()!);
        if (PartyFields.Make(campaign.Rules, campaign.Campaign, source, definition, json.OptionalText("name") ?? definition?.Name ?? "Party", out string problem) is not CharacterParty party)
        {
            throw new ScriptRefusedException($"create_party: {problem}");
        }

        campaign.Emit(new PartyCreatedFact(party.Id, party.Name));
        Parties parties = campaign.Runner.Parties;
        if (json.OptionalBoolean("together") is false)
        {
            Refuse("create_party", parties.SetTogether(party, false));
        }

        foreach (Character member in members)
        {
            Refuse("create_party", parties.Join(party, member, null, campaign.FactSink));
        }

        Change(campaign, "create_party", party, json);
        if (placed)
        {
            parties.Place(party, position);
        }
        else
        {
            campaign.Runner.Actors.ScheduleRoute(party);
        }
    }

    private static void Set(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Change(campaign, "set_party", Named(campaign, "set_party", json), json);
    }

    private static void Change(CampaignContext campaign, string operation, CharacterParty party, JsonElement json)
    {
        Parties parties = campaign.Runner.Parties;
        Refuse(operation, json.OptionalBoolean("together") is true && !party.Together ? campaign.Runner.Claims.GatherRefusal(party.Name, party.Members) : null);
        if (json.TryGetProperty("order", out JsonElement order))
        {
            List<string> ids = [.. order.EnumerateArray().Select(id => id.GetString()!)];
            if (!ids.Order(StringComparer.Ordinal).SequenceEqual(party.Members.Ids.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                throw new ScriptRefusedException($"{operation}: order must have each member of {party.Id} once: {string.Join(", ", party.Members.Ids)}.");
            }

            party.Members.Arrange(ids);
        }

        if (json.OptionalText("leader") is string leader)
        {
            party.LeaderId = party.Members.Ids.Contains(leader) ? leader : throw new ScriptRefusedException($"{operation}: '{leader}' is no member of {party.Id}.");
        }

        if (json.OptionalBoolean("together") is bool together)
        {
            if (parties.IsPlayers(party) && !together)
            {
                throw new ScriptRefusedException($"{operation}: the player's party travels together.");
            }

            Refuse(operation, parties.SetTogether(party, together));
        }

        party.Name = json.OptionalText("name") ?? party.Name;
        party.LeavesFallen = json.OptionalText("fallen") is string fallen ? fallen == PartyFields.Left : party.LeavesFallen;
        party.OnRoute = json.OptionalBoolean("on_route") ?? party.OnRoute;
        if (json.TryGetProperty("location", out JsonElement location))
        {
            party.Location = location.GetString();
        }

        if (json.TryGetProperty("target_location", out JsonElement target))
        {
            party.TargetLocation = target.GetString();
        }

        if (json.TryGetProperty("formation", out _))
        {
            party.Formation = FormationNamed(campaign, operation, json);
        }

        campaign.Runner.Actors.ScheduleRoute(party);
    }

    private static Definition? FormationNamed(CampaignContext campaign, string operation, JsonElement json) =>
        json.OptionalText("formation") is string id
            ? campaign.Rules.Find(TacticsFormations.Formation, id, out string? problem) ?? throw new ScriptValueException($"{operation}: {problem}")
            : null;

    internal static Definition DefinitionNamed(CampaignContext campaign, string call, string id) =>
        campaign.Rules.Find(DefinitionTypes.Party, id, out string? problem) ?? throw new ScriptValueException($"{call}: {problem}");

    private static CharacterParty Named(CampaignContext campaign, string operation, JsonElement json)
    {
        string id = json.GetProperty("party").GetString()!;
        return campaign.Runner.Parties.Find(id) ?? throw new ScriptRefusedException($"{operation}: no party has the ID '{id}'.");
    }

    private static Character Someone(CampaignContext campaign, string operation, string id) =>
        campaign.Campaign.Characters.AllCharacters.Find(id) ?? throw new ScriptRefusedException($"{operation}: no character has the ID '{id}'.");

    private static void Refuse(string operation, string? problem)
    {
        if (problem is not null)
        {
            throw new ScriptRefusedException($"{operation}: {problem}");
        }
    }

    private static ScriptArg TextOrNull(string? text) => text is null ? ScriptArg.Null : ScriptArg.Of(text);

    private static CharacterField Field(ScriptField shape, Func<CampaignContext, CharacterParty, ScriptArg> read) => new(shape, (context, id) =>
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return read(campaign, campaign.Runner.Parties.Find(id) ?? throw new ScriptValueException($"party(\"{id}\"): no party has that ID"));
    });
}

/// <summary>A script made a party with <c>create_party</c>.</summary>
public sealed record PartyCreatedFact(string Party, string Name) : PlayFact
{
    public override string Kind => "party_created";

    public override string Describe() => $"{Name} ({Party}) is a party now.";

    public override (string Key, object Value)? Details => ("party", new { id = Party, name = Name });
}
