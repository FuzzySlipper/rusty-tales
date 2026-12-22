using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>A character was placed somewhere, or taken off the map (no area).</summary>
public sealed record CharacterPlacedFact(string Character, string Name, string? Area, int? X, int? Y) : PlayFact
{
    public override string Kind => "character_placed";

    public override string Describe() => Area is null ? $"{Name} is on no map now." : $"{Name} is at ({X},{Y}) in {Area} now.";

    public override (string Key, object Value)? Details => ("character", new { id = Character, name = Name, area = Area, at = Area is null ? null : new[] { X!.Value, Y!.Value } });
}

/// <summary>
/// Putting characters on the map and taking them off: the <c>position</c> a definition, <c>create_character</c> and
/// <c>set_position</c> all write alike, and the residents a campaign starts with.
/// </summary>
internal static class Placing
{
    /// <summary>A position as data writes it.</summary>
    internal static ObjectKind Kind { get; } = new(
    [
        new("area", new ReferenceKind("area"), false, "The area. set_position and create_character take the current one when it is left out."),
        new("at", new ListKind(new IntegerKind(), 2), false, "The cell [x, y]."),
        new("entry", new TextKind(), false, "One of the area's entries, instead of at."),
        new("pos", new ListKind(new NumberKind(), 3), false, "In a continuous area, the exact place [x, y, z], instead of at."),
        new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Which way it faces; an entry gives its own."),
    ]);

    private static readonly Field PositionField = new(
        "position",
        new OrNullKind(Kind),
        true,
        "Where it goes, with at, entry or pos; {} is where the player's party is, and null takes it off the map.");

    private static readonly Field CharacterField = new("character", new TextKind(), true, "The character's ID.");

    private const string About = "Places a character, moves it to another area or takes it off the map; nothing else about it changes. It leaves the tactics body it was in. Someone in the player's party goes where the party goes, so placing them is refused.";

    private static readonly DefinitionType Op = new(
        "set_position",
        About,
        [CharacterField, PositionField],
        """{ "op": "set_position", "character": "tale.porter", "position": { "area": "tale:sluice", "at": [4, 2] } }""");

    private static readonly DefinitionType EventKind = new(
        "set_position",
        About,
        [CharacterField, PositionField, EventTypes.Next],
        """{ "type": "event", "id": "porter_leaves", "kind": "set_position", "character": "tale.porter", "position": null }""");

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptOperation(new ScriptOperation(Op, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (Apply(campaign, json, area => AreaNamed(campaign, "set_position", area)) is string problem)
            {
                throw new ScriptRefusedException($"set_position: {problem}");
            }
        }));
        domain.Kind(new DefinitionKind("event", EventKind, (context, evt) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (Apply(campaign, evt.Json, _ => campaign.Rules.Reference((Definition)evt, "$.position.area")) is string problem)
            {
                context.Emit(new RefusedFact(problem));
            }

            return campaign.Next((Definition)evt, "$.next");
        }));
        domain.SetCheck("character.position", Check);
        domain.Fact("character_placed", "A character was placed on a map or taken off it.");
    }

    /// <summary>The area a script names in <paramref name="operation"/>.</summary>
    internal static Definition AreaNamed(CampaignContext campaign, string operation, string id) =>
        campaign.Rules.Find(DefinitionTypes.Area, id, out string? problem) ?? throw new ScriptValueException($"{operation}: {problem}");

    private static string? Apply(CampaignContext campaign, JsonElement json, Func<string, Definition> areaOf)
    {
        CampaignState state = campaign.Campaign;
        string id = json.GetProperty("character").GetString()!;
        if (state.Characters.AllCharacters.Find(id) is not Character character)
        {
            return $"no character has the ID '{id}'.";
        }

        if (state.Party.Contains(character))
        {
            return $"{character.Name} is in the party and goes where it goes.";
        }

        JsonElement position = json.GetProperty("position");
        CharacterPosition? to = null;
        if (position.ValueKind != JsonValueKind.Null
            && (to = Resolve(campaign, position, areaOf, out string? problem)) is null)
        {
            return problem;
        }

        Whereabouts? from = Whereabouts.Of(campaign, character);
        Whereabouts.Set(campaign.Runner, character, to);
        campaign.Emit(new CharacterPlacedFact(character.Id, character.Name, to?.Area.QualifiedId, to?.X, to?.Y));
        if (to is not null && from is Whereabouts left && Whereabouts.Of(campaign, character) is Whereabouts now
            && left.Area == now.Area && (left.X, left.Y, left.Z) != (now.X, now.Y, now.Z))
        {
            // To whoever watches the map, a move within an area is movement like any other.
            GridExploration.CommitMoverMovement(
                campaign.Runner,
                $"character:{character.Id}",
                to.Area,
                new WorldPoint(left.Area, left.X, left.Y, left.Z),
                new WorldPoint(now.Area, now.X, now.Y, now.Z),
                (left.CellX, left.CellY) == (now.CellX, now.CellY) ? [] : [(now.CellX, now.CellY)],
                Math.Abs(now.X - left.X) + Math.Abs(now.Y - left.Y),
                ContinuousAreaConfig.IsContinuous(to.Area),
                campaign.Dice,
                campaign.FactSink);
        }

        return null;
    }

    /// <summary>The place <paramref name="position"/> names in play, where <c>{}</c> is the party's own, or null and why there is none.</summary>
    internal static CharacterPosition? Resolve(CampaignContext campaign, JsonElement position, Func<string, Definition> areaOf, out string? problem)
    {
        CampaignState state = campaign.Campaign;
        Definition area = position.TryGetProperty("area", out JsonElement named) ? areaOf(named.GetString()!) : state.Area;
        if (NamesPlace(position))
        {
            return Read(campaign.Rules, position, area, out problem);
        }

        if (area != state.Area)
        {
            problem = $"position needs at, entry or pos: the party isn't in {area.QualifiedId}.";
            return null;
        }

        problem = null;
        Whereabouts party = Whereabouts.OfPartyMember(campaign, -1);
        return new CharacterPosition(
            area,
            state.X,
            state.Y,
            Turned(position) ?? state.Facing,
            ContinuousAreaConfig.IsContinuous(area) ? new SpatialVec3(party.X, party.Y, party.Z) : null);
    }

    /// <summary>What is wrong with the shape of a saved position, or null.</summary>
    internal static string? Shape(JsonElement position, string path) =>
        Kind.ShapeError(position, path) ?? (position.TryGetProperty("area", out _) && NamesPlace(position) ? null : $"{path} needs an area and a place in it.");

    /// <summary>The place <paramref name="position"/> names in <paramref name="area"/>, or null and why there is none.</summary>
    internal static CharacterPosition? Read(RuleSet rules, JsonElement position, Definition area, out string? problem)
    {
        Facing? facing = Turned(position);
        SpatialVec3? point = null;
        int x;
        int y;
        if (position.TryGetProperty("entry", out JsonElement entryName))
        {
            if (!area.Json.GetProperty("entries").TryGetProperty(entryName.GetString()!, out JsonElement entry))
            {
                problem = $"{area.QualifiedId} has no entry '{entryName.GetString()}'; its entries: {string.Join(", ", area.Json.GetProperty("entries").EnumerateObject().Select(known => known.Name))}.";
                return null;
            }

            (x, y) = Cell(entry.GetProperty("at"));
            facing ??= Turned(entry);
            point = Point(area, entry);
        }
        else if (Point(area, position) is SpatialVec3 exact)
        {
            point = exact;
            (x, y) = ((int)Math.Floor(exact.X), (int)Math.Floor(exact.Y));
        }
        else if (position.TryGetProperty("at", out JsonElement at))
        {
            (x, y) = Cell(at);
        }
        else
        {
            problem = $"pos is for continuous areas; {area.QualifiedId} is a grid, so give at or entry.";
            return null;
        }

        AreaMap map = AutoTiler.MapOf(rules, area);
        if (!map.Contains(x, y))
        {
            problem = $"[{x}, {y}] is outside {area.QualifiedId}, which is {map.Width} wide and {map.Height} high.";
            return null;
        }

        problem = null;
        return new CharacterPosition(area, x, y, facing, point);
    }

    private static bool NamesPlace(JsonElement position) =>
        position.TryGetProperty("at", out _) || position.TryGetProperty("entry", out _) || position.TryGetProperty("pos", out _);

    private static (int X, int Y) Cell(JsonElement at) => (at[0].GetInt32(), at[1].GetInt32());

    private static SpatialVec3? Point(Definition area, JsonElement json) =>
        ContinuousAreaConfig.IsContinuous(area) && json.TryGetProperty("pos", out JsonElement pos)
            ? new SpatialVec3(pos[0].GetDouble(), pos[1].GetDouble(), pos[2].GetDouble())
            : null;

    private static Facing? Turned(JsonElement json) =>
        json.TryGetProperty("facing", out JsonElement named) && Facings.TryParse(named.GetString()!, out Facing facing) ? facing : null;

    /// <summary>Where a character's own definition puts it, or null when it says nothing.</summary>
    internal static CharacterPosition? Written(RuleSet rules, Definition definition) =>
        definition.TryGet("position", out JsonElement position) ? Read(rules, position, rules.Reference(definition, "$.position.area"), out _) : null;

    /// <summary>
    /// Makes everyone whose definition says where they live and who has never been in this campaign: at its start, and
    /// when a save is first played with a module that adds them.
    /// </summary>
    internal static void Settle(RuleSet rules, CampaignState state)
    {
        if (!PartyDomain.IsIn(rules.Domains))
        {
            return;
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Character).OrderBy(definition => definition.QualifiedId, StringComparer.Ordinal))
        {
            if (!definition.TryGet("position", out _) || state.Characters.Ids.Named.ContainsKey(new CharacterSource(definition.QualifiedId).Id))
            {
                continue;
            }

            Character resident = CharacterMaker.Start(rules, definition, definition.Name);
            if (!state.Characters.AllCharacters.AddNew(resident, out string problem))
            {
                throw new RuleFailure(new ModuleDiagnostic("character.position", problem, definition.Module, definition.File));
            }

            CharacterMaker.Finish(rules, resident, state.Seed);
            state.Characters.AllCharacters.Place(resident, Written(rules, definition));
        }
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string path, string message)
        {
            (string module, string file, string at) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic("character.position", message, module, file, at));
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Character))
        {
            if (!definition.TryGet("position", out JsonElement position))
            {
                continue;
            }

            if (!position.TryGetProperty("area", out _) || !NamesPlace(position))
            {
                Error(definition, "$.position", "A character's position needs its area, and at, entry or pos in it.");
            }
            else
            {
                CheckPlace(definition, position);
            }
        }

        foreach (Definition evt in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == EventKind.Name))
        {
            if (evt.Json.TryGetProperty("position", out JsonElement position) && position.ValueKind == JsonValueKind.Object
                && position.TryGetProperty("area", out _) && NamesPlace(position))
            {
                CheckPlace(evt, position);
            }
        }

        void CheckPlace(Definition definition, JsonElement position)
        {
            if (rules.TryReference(definition, "$.position.area") is Definition area && Read(rules, position, area, out string? problem) is null)
            {
                Error(definition, "$.position", problem!);
            }
        }
    }
}
