using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Writes each character once and stores party memberships by character ID.</summary>
public sealed class PartySection : StateSection<CampaignParty>
{
    private static readonly string[] Fields = ["party_id", "characters", "members", "absent_npcs", "roster", "stranded", "selected", "next_character_number", "used_character_ids"];

    public override string Id => "party";

    public override int Version => 6;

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
        WriteIds(writer, "absent_npcs", state.AbsentNpcs);
        WriteIds(writer, "roster", state.Roster);
        writer.WriteStartArray("stranded");
        foreach (StrandedCharacter entry in state.Stranded)
        {
            writer.WriteStartObject();
            writer.WriteString("character", entry.Character.Id);
            writer.WriteString("area", entry.Area.QualifiedId);
            writer.WriteNumber("x", entry.X);
            writer.WriteNumber("y", entry.Y);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (state.SelectedId is string selected)
        {
            writer.WriteString("selected", selected);
        }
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
        ReadMembers(json, "absent_npcs", party.AbsentNpcs, party, memberships, context);
        ReadMembers(json, "roster", party.Roster, party, memberships, context);
        ReadStranded(json, party, rules, memberships, context);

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

    private static void ReadStranded(JsonElement json, CampaignParty party, RuleSet rules, HashSet<string> memberships, StateReadContext context)
    {
        if (!json.TryGetProperty("stranded", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.stranded", "Expected an array of stranded character locations.");
            return;
        }

        int index = 0;
        foreach (JsonElement item in list.EnumerateArray())
        {
            string at = $"$.stranded[{index++}]";
            if (item.ValueKind != JsonValueKind.Object)
            {
                context.Error(at, "Expected an object with character, area, x and y.");
                continue;
            }

            Character? character = item.TryGetProperty("character", out JsonElement reference)
                ? ReadReference(reference, $"{at}.character", party, memberships, context)
                : null;
            if (character is null && !item.TryGetProperty("character", out _))
            {
                context.Error($"{at}.character", "Expected a character ID.");
            }

            Definition? area = null;
            if (!item.TryGetProperty("area", out JsonElement areaId) || areaId.ValueKind != JsonValueKind.String)
            {
                context.Error($"{at}.area", "Expected an area ID.");
            }
            else if (rules.Find(DefinitionTypes.Area, areaId.GetString()!, out string? problem) is Definition found)
            {
                area = found;
            }
            else
            {
                context.Dropped($"{at}.area", $"{problem} The character is no longer stranded there.");
            }

            int x = item.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.Number && xEl.TryGetInt32(out int xv) && xv >= 0 ? xv : -1;
            int y = item.TryGetProperty("y", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number && yEl.TryGetInt32(out int yv) && yv >= 0 ? yv : -1;
            if (x < 0)
            {
                context.Error($"{at}.x", "x must be a nonnegative whole number.");
            }

            if (y < 0)
            {
                context.Error($"{at}.y", "y must be a nonnegative whole number.");
            }

            if (character is not null && area is not null && x >= 0 && y >= 0)
            {
                party.Stranded.Add(new StrandedCharacter(character, area, x, y));
            }
        }
    }
}
