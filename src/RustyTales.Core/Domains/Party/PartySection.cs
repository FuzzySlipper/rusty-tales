using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Writes each character once and stores party memberships by character ID.</summary>
public sealed class PartySection : StateSection<CampaignParty>
{
    private static readonly string[] Fields = ["party_id", "characters", "members", "dismissed", "roster", "stranded", "positions", "selected", "next_character_number", "used_character_ids"];

    public override string Id => "party";

    public override int Version => 8;

    public override CampaignParty Create() => new();

    public override void Write(Utf8JsonWriter writer, CampaignParty state)
    {
        writer.WriteString("party_id", state.Id);
        writer.WriteNumber("next_character_number", state.Ids.NextNumber);
        writer.WriteStartArray("used_character_ids");
        foreach (CharacterSource source in state.Ids.Named.Values)
        {
            writer.WriteStartObject();
            writer.WriteString("definition", source.Definition);
            if (source.Inside is not null)
            {
                writer.WriteString("inside", source.Inside);
            }

            if (source.Key is not null)
            {
                writer.WriteString("keyed_by", source.KeyedBy);
                writer.WriteString("key", source.Key);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("characters");
        foreach (Character character in state.AllCharacters.All)
        {
            CharacterFile.Write(writer, character);
        }

        writer.WriteEndArray();
        WriteIds(writer, "members", state.Members);
        WriteIds(writer, "dismissed", state.Dismissed);
        WriteIds(writer, "roster", state.Roster);
        WriteIds(writer, "stranded", state.Stranded);
        WritePositions(writer, state);
        if (state.SelectedId is string selected)
        {
            writer.WriteString("selected", selected);
        }
    }

    /// <summary>Where everyone who stands somewhere by themselves is: <c>{ "&lt;character&gt;": { "area", "at": [x, y], "pos"?: [x, y, z], "facing"? } }</c>.</summary>
    private static void WritePositions(Utf8JsonWriter writer, CampaignParty state)
    {
        writer.WriteStartObject("positions");
        foreach (Character character in state.AllCharacters.All)
        {
            if (character.Position is not CharacterPosition position)
            {
                continue;
            }

            writer.WriteStartObject(character.Id);
            writer.WriteString("area", position.Area.QualifiedId);
            writer.WriteStartArray("at");
            writer.WriteNumberValue(position.X);
            writer.WriteNumberValue(position.Y);
            writer.WriteEndArray();
            if (position.Point is SpatialVec3 point)
            {
                writer.WriteStartArray("pos");
                writer.WriteNumberValue(point.X);
                writer.WriteNumberValue(point.Y);
                writer.WriteNumberValue(point.Z);
                writer.WriteEndArray();
            }

            if (position.Facing is Facing facing)
            {
                writer.WriteString("facing", Facings.Name(facing));
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteIds(Utf8JsonWriter writer, string field, CharacterList characters)
    {
        writer.WriteStartArray(field);
        foreach (string id in characters.Ids)
        {
            writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
    }

    public override CampaignParty Read(JsonElement json, StateReadContext context)
    {
        CampaignParty party = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The party state must be an object.");
            return party;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a party field. Fields: {string.Join(", ", Fields)}.");
        }

        ReadIds(json, party, context);
        if (!json.TryGetProperty("party_id", out JsonElement partyId) || partyId.ValueKind != JsonValueKind.String
            || !EntityPlace.TryParse($"stash:{partyId.GetString()}:0", out _))
        {
            context.Error("$.party_id", "Expected a party ID that can address its stash.");
        }
        else
        {
            party.Id = partyId.GetString()!;
        }
        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (!json.TryGetProperty("characters", out JsonElement characters) || characters.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.characters", "Expected an array of saved characters.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement data in characters.EnumerateArray())
            {
                string at = $"$.characters[{index++}]";
                Character? character = CharacterFile.Read(data, at, rules, context.Error, context.Dropped);
                if (character is null)
                {
                    continue;
                }

                if (!party.AllCharacters.AddLoaded(character))
                {
                    context.Error($"{at}.id", $"Each saved character must have a distinct ID; '{character.Id}' is missing or duplicated.");
                    continue;
                }

                CheckIdentity(character.Id, party.Ids, context, at);
            }
        }

        HashSet<string> memberships = new(StringComparer.Ordinal);
        ReadMembers(json, "members", party.Members, party, memberships, context);
        ReadMembers(json, "dismissed", party.Dismissed, party, memberships, context);
        ReadMembers(json, "roster", party.Roster, party, memberships, context);
        ReadMembers(json, "stranded", party.Stranded, party, memberships, context);
        ReadPositions(json, party, rules, context);

        if (json.TryGetProperty("selected", out JsonElement selected))
        {
            if (selected.ValueKind != JsonValueKind.String || party.AllCharacters.Find(selected.GetString() ?? "") is null)
            {
                context.Error("$.selected", "selected must name a saved character ID.");
            }
            else
            {
                party.SelectedId = selected.GetString();
            }
        }

        return party;
    }

    private static void ReadIds(JsonElement json, CampaignParty party, StateReadContext context)
    {
        if (!json.TryGetProperty("next_character_number", out JsonElement counter)
            || counter.ValueKind != JsonValueKind.Number || !counter.TryGetInt64(out long nextNumber) || nextNumber < 1)
        {
            context.Error("$.next_character_number", "Expected the next positive campaign character number.");
        }
        else
        {
            party.Ids.NextNumber = nextNumber;
        }

        if (!json.TryGetProperty("used_character_ids", out JsonElement usedIds) || usedIds.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.used_character_ids", "Expected the list of what this campaign has given named character IDs.");
            return;
        }

        int index = 0;
        foreach (JsonElement used in usedIds.EnumerateArray())
        {
            string at = $"$.used_character_ids[{index++}]";
            string? definition = Text(used, "definition");
            string? inside = Text(used, "inside");
            string? keyedBy = Text(used, "keyed_by");
            string? key = Text(used, "key");
            if (definition is null || definition.IndexOf(':', StringComparison.Ordinal) <= 0 || (keyedBy is null) != (key is null) || (inside is not null && key is not null))
            {
                context.Error(at, "Expected { \"definition\": \"module:id\" }, with \"inside\" for a character written inside it, or \"keyed_by\" and \"key\" for one a script created.");
            }
            else if (!party.Ids.TryClaim(new CharacterSource(definition, inside, keyedBy, key), out string problem))
            {
                context.Error(at, problem);
            }
        }
    }

    private static string? Text(JsonElement json, string field)
    {
        return json.ValueKind == JsonValueKind.Object && json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static void CheckIdentity(string id, CharacterIds ids, StateReadContext context, string at)
    {
        if (ids.Named.ContainsKey(id))
        {
            return;
        }

        int dot = id.LastIndexOf('.');
        if (dot >= 0 && long.TryParse(id.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long number))
        {
            if (number < 1 || number >= ids.NextNumber)
            {
                context.Error("$.next_character_number", $"The next character number must be greater than the number in '{id}'.");
            }
        }
        else
        {
            context.Error($"{at}.id", $"The written or keyed character ID '{id}' is missing from used_character_ids.");
        }
    }

    private static Character? ReadReference(JsonElement value, string at, CampaignParty party, HashSet<string> memberships, StateReadContext context)
    {
        string? id = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (id is null || party.AllCharacters.Find(id) is not Character character)
        {
            context.Error(at, $"Expected an ID in characters; '{id}' does not name a saved character.");
            return null;
        }

        if (!memberships.Add(id))
        {
            context.Error(at, $"Character '{id}' appears in more than one membership location.");
            return null;
        }

        return character;
    }

    private static void ReadMembers(JsonElement json, string field, CharacterList destination, CampaignParty party, HashSet<string> memberships, StateReadContext context)
    {
        if (!json.TryGetProperty(field, out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            context.Error($"$.{field}", $"Expected an array of character IDs for {field}.");
            return;
        }

        int index = 0;
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (ReadReference(item, $"$.{field}[{index}]", party, memberships, context) is Character character)
            {
                destination.Add(character);
            }

            index++;
        }
    }

    private static void ReadPositions(JsonElement json, CampaignParty party, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("positions", out JsonElement positions) || positions.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.positions", "Expected an object of where characters stand, by character ID.");
            return;
        }

        foreach (JsonProperty entry in positions.EnumerateObject())
        {
            string at = $"$.positions.{entry.Name}";
            if (party.AllCharacters.Find(entry.Name) is not Character character)
            {
                context.Error(at, $"'{entry.Name}' is not a character in the save.");
                continue;
            }

            if (party.Members.Contains(character))
            {
                context.Error(at, $"{character.Name} is in the party, which says where they are.");
                continue;
            }

            if (Placing.Shape(entry.Value, at) is string misshapen)
            {
                context.Error(at, misshapen);
                continue;
            }

            string areaId = entry.Value.GetProperty("area").GetString()!;
            if (rules.Find(DefinitionTypes.Area, areaId, out string? unknown) is not Definition area)
            {
                context.Dropped($"{at}.area", $"{unknown} {character.Name} is on no map now.");
            }
            else if (Placing.Read(rules, entry.Value, area, out string? problem) is CharacterPosition position)
            {
                party.AllCharacters.Place(character, position);
            }
            else
            {
                context.Dropped(at, $"{problem} {character.Name} is on no map now.");
            }
        }
    }
}
