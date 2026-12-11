using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The campaign's characters: the party in its marching order, the NPCs who
/// left it, the reserve roster waiting at a tavern, the characters stranded
/// where a wiped party fell, and the member a scene or payment last chose.
/// </summary>
public sealed class CampaignParty
{
    public List<Character> Members { get; } = [];

    /// <summary>NPCs currently outside the party; the same character moves between these and <see cref="Members"/>.</summary>
    public List<Character> AbsentNpcs { get; } = [];

    /// <summary>Reserve adventurers waiting at the campaign's town tavern, available to add or swap into the active party.</summary>
    public List<Character> Roster { get; } = [];

    /// <summary>Characters left stranded/fallen at dungeon coordinates after a non-fatal party wipe.</summary>
    public List<StrandedCharacter> Stranded { get; } = [];

    /// <summary>The 1-based member a scene or payment last chose, if any.</summary>
    public int? Selected { get; set; }
}

/// <summary>
/// The party and its characters. A module set that leaves it out plays with
/// no party: a single avatar or a world of its own keeps its own state.
/// </summary>
public sealed class PartyDomain : ITalesDomain
{
    /// <summary>The campaign's characters, saved.</summary>
    public static PartySection Section { get; } = new();

    public string Id => "party";

    public string Description => "The party and its characters: who is in it, in what order, who waits outside it, and their advancement.";

    /// <summary>The campaign's characters.</summary>
    public static CampaignParty StateOf(DomainState state) => state.Get(Section);

    /// <summary>The campaign's characters, or null when the module set leaves this domain out.</summary>
    public static CampaignParty? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain: without it the campaign has no party.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
    }
}

/// <summary>
/// <c>{ "members": [character, ...], "absent_npcs": [...], "roster"?: [...],
/// "stranded"?: [{ "area", "x", "y", "character" }, ...], "selected"? }</c>.
/// Characters are written as character files are. A definition a character
/// names that the modules no longer have is left out of it with a warning;
/// so is a stranded character whose area is gone.
/// </summary>
public sealed class PartySection : StateSection<CampaignParty>
{
    private static readonly string[] Fields = ["members", "absent_npcs", "roster", "stranded", "selected"];

    public override string Id => "party";

    public override int Version => 1;

    public override CampaignParty Create() => new();

    public override void Write(Utf8JsonWriter writer, CampaignParty state)
    {
        writer.WriteStartArray("members");
        foreach (Character character in state.Members)
        {
            CharacterFile.Write(writer, character);
        }

        writer.WriteEndArray();
        writer.WriteStartArray("absent_npcs");
        foreach (Character character in state.AbsentNpcs.OrderBy(character => character.Npc!.QualifiedId, StringComparer.Ordinal))
        {
            CharacterFile.Write(writer, character);
        }

        writer.WriteEndArray();
        if (state.Roster.Count > 0)
        {
            writer.WriteStartArray("roster");
            foreach (Character character in state.Roster)
            {
                CharacterFile.Write(writer, character);
            }

            writer.WriteEndArray();
        }

        if (state.Stranded.Count > 0)
        {
            writer.WriteStartArray("stranded");
            foreach (StrandedCharacter entry in state.Stranded)
            {
                writer.WriteStartObject();
                writer.WriteString("area", entry.Area.QualifiedId);
                writer.WriteNumber("x", entry.X);
                writer.WriteNumber("y", entry.Y);
                writer.WritePropertyName("character");
                CharacterFile.Write(writer, entry.Character);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.Selected is int selected)
        {
            writer.WriteNumber("selected", selected);
        }
    }

    public override CampaignParty Read(JsonElement json, StateReadContext context)
    {
        CampaignParty party = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The party state must be an object { \"members\", \"absent_npcs\", \"roster\"?, \"stranded\"?, \"selected\"? }.");
            return party;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a party field. Fields: {string.Join(", ", Fields)}.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        Character? Character(JsonElement character, string at) => CharacterFile.Read(character, at, rules, context.Error, context.Dropped);

        if (!json.TryGetProperty("members", out JsonElement members) || members.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.members", "Missing \"members\": the party's characters, in marching order.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement character in members.EnumerateArray())
            {
                if (Character(character, $"$.members[{index}]") is Character read)
                {
                    party.Members.Add(read);
                }

                index++;
            }
        }

        if (!json.TryGetProperty("absent_npcs", out JsonElement absent) || absent.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.absent_npcs", "absent_npcs must be an array of NPC characters outside the party.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement data in absent.EnumerateArray())
            {
                if (Character(data, $"$.absent_npcs[{index}]") is Character character)
                {
                    if (character.Npc is null)
                    {
                        context.Error($"$.absent_npcs[{index}].npc", "An absent character must name its npc definition.");
                    }
                    else
                    {
                        party.AbsentNpcs.Add(character);
                    }
                }

                index++;
            }
        }

        if (json.TryGetProperty("roster", out JsonElement roster))
        {
            if (roster.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.roster", "roster must be an array of waiting characters.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement data in roster.EnumerateArray())
                {
                    if (Character(data, $"$.roster[{index}]") is Character character)
                    {
                        party.Roster.Add(character);
                    }

                    index++;
                }
            }
        }

        if (json.TryGetProperty("stranded", out JsonElement stranded))
        {
            ReadStranded(stranded, party, rules, context, Character);
        }

        if (json.TryGetProperty("selected", out JsonElement selected))
        {
            if (selected.ValueKind != JsonValueKind.Number || !selected.TryGetInt32(out int member) || member < 1)
            {
                context.Error("$.selected", "selected must be a positive 1-based party member index.");
            }
            else
            {
                party.Selected = member;
            }
        }

        foreach (var duplicate in party.Members
            .Concat(party.AbsentNpcs)
            .Concat(party.Roster)
            .Concat(party.Stranded.Select(entry => entry.Character))
            .Where(character => character.Npc is not null)
            .GroupBy(character => character.Npc)
            .Where(group => group.Count() > 1))
        {
            context.Error("$.absent_npcs", $"NPC {duplicate.Key!.QualifiedId} appears more than once; keep one copy across members, roster, absent_npcs and stranded.");
        }

        return party;
    }

    private static void ReadStranded(JsonElement stranded, CampaignParty party, RuleSet rules, StateReadContext context, Func<JsonElement, string, Character?> character)
    {
        if (stranded.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.stranded", "stranded must be an array of { area, x, y, character } entries.");
            return;
        }

        int index = 0;
        foreach (JsonElement entry in stranded.EnumerateArray())
        {
            string at = $"$.stranded[{index}]";
            index++;
            if (entry.ValueKind != JsonValueKind.Object)
            {
                context.Error(at, "Each stranded entry must be an object with area, x, y and character.");
                continue;
            }

            int x = entry.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.Number && xEl.TryGetInt32(out int xValue) && xValue >= 0 ? xValue : -1;
            int y = entry.TryGetProperty("y", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number && yEl.TryGetInt32(out int yValue) && yValue >= 0 ? yValue : -1;
            if (x < 0)
            {
                context.Error($"{at}.x", "x must be a nonnegative whole number.");
            }

            if (y < 0)
            {
                context.Error($"{at}.y", "y must be a nonnegative whole number.");
            }

            Character? read = null;
            if (!entry.TryGetProperty("character", out JsonElement data))
            {
                context.Error($"{at}.character", "Missing stranded character.");
            }
            else
            {
                read = character(data, $"{at}.character");
            }

            Definition? area = null;
            if (!entry.TryGetProperty("area", out JsonElement areaId) || areaId.ValueKind != JsonValueKind.String)
            {
                context.Error($"{at}.area", "Expected an area ID.");
            }
            else if (rules.Find(DefinitionTypes.Area, areaId.GetString()!, out string? problem) is Definition found)
            {
                area = found;
            }
            else
            {
                context.Dropped($"{at}.area", $"{problem} The character stranded there is lost.");
            }

            if (area is not null && x >= 0 && y >= 0 && read is not null)
            {
                party.Stranded.Add(new StrandedCharacter(read, area, x, y));
            }
        }
    }
}
