using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>What a <c>party</c> definition says, its checks, and making parties from it.</summary>
internal static class PartyFields
{
    public const string Carried = "carried";

    public const string Left = "left";

    public static string Fallen(CharacterParty party) => party.LeavesFallen ? Left : Carried;

    /// <summary>
    /// Makes the parties the modules define that have never been in this campaign, with their members: at its start, and
    /// when a save is first played with a module that adds them.
    /// </summary>
    internal static void Settle(RuleSet rules, CampaignState state)
    {
        foreach (Definition definition in rules.OfType(DefinitionTypes.Party).OrderBy(definition => definition.QualifiedId, StringComparer.Ordinal))
        {
            CharacterSource source = new(definition.QualifiedId);
            if (!state.Characters.Ids.Named.ContainsKey(source.Id) && Make(rules, state, source, definition, definition.Name, out string problem) is null)
            {
                throw new RuleFailure(new ModuleDiagnostic("party.members", problem, definition.Module, definition.File));
            }
        }
    }

    /// <summary>
    /// Makes a party under the ID <paramref name="source"/> gives, with what <paramref name="definition"/> says about it, or
    /// says why it can't. Without a definition it starts with no members, on no map.
    /// </summary>
    internal static CharacterParty? Make(RuleSet rules, CampaignState state, CharacterSource source, Definition? definition, string name, out string problem)
    {
        CharacterCollection characters = state.Characters.AllCharacters;
        if (!characters.Ids.TryClaim(source, out problem))
        {
            return null;
        }

        CharacterParty party = characters.AddParty(source.Id, name);
        if (definition is null)
        {
            return party;
        }

        JsonElement json = definition.Json;
        party.Definition = definition;
        party.Together = !json.TryGetProperty("together", out JsonElement together) || together.GetBoolean();
        party.LeavesFallen = json.TryGetProperty("fallen", out JsonElement fallen) && fallen.GetString() == Left;
        party.Formation = rules.TryReference(definition, "$.formation");
        party.Location = json.OptionalText("location");
        party.TargetLocation = json.OptionalText("target_location");
        CharacterPosition? at = StartOf(rules, definition);
        int index = 0;
        foreach (JsonElement entry in json.GetProperty("members").EnumerateArray())
        {
            Definition member = rules.Reference(definition, $"$.members[{index++}].character");
            foreach (Character character in Recruit(rules, state, member, entry.TryGetProperty("count", out JsonElement count) ? count.GetInt32() : null))
            {
                party.Members.Add(character);
                if (!party.Together)
                {
                    characters.Place(character, at);
                }
            }
        }

        if (party.Together)
        {
            characters.Place(party, at);
            party.Anchor = at is null ? null : (at.X, at.Y);
        }

        if (json.TryGetProperty("items", out JsonElement items))
        {
            for (int item = 0; item < items.GetArrayLength(); item++)
            {
                party.Stash.Put(item, ItemCopy.Default(rules.Reference(definition, $"$.items[{item}]")));
            }
        }

        if (json.TryGetProperty("money", out JsonElement money))
        {
            foreach (JsonProperty coin in money.EnumerateObject())
            {
                party.Balances[rules.Reference(definition, $"$.money.{coin.Name}").Id] = coin.Value.GetDecimal();
            }
        }

        return party;
    }

    /// <summary>The IDs of the people <paramref name="party"/>, a party definition, describes one by one who would be in a party made from it now.</summary>
    internal static List<string> Written(RuleSet rules, CampaignState state, Definition party)
    {
        List<string> ids = [];
        JsonElement members = party.Json.GetProperty("members");
        for (int index = 0; index < members.GetArrayLength(); index++)
        {
            string id = new CharacterSource(rules.Reference(party, $"$.members[{index}].character").QualifiedId).Id;
            bool free = state.Characters.AllCharacters.Find(id) is Character known
                ? known.Party is null && !state.Party.Contains(known)
                : !state.Characters.Ids.Named.ContainsKey(id);
            if (free && !members[index].TryGetProperty("count", out _))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>The one person <paramref name="definition"/> describes, or <paramref name="count"/> new ones made from it.</summary>
    private static IEnumerable<Character> Recruit(RuleSet rules, CampaignState state, Definition definition, int? count)
    {
        CharacterCollection characters = state.Characters.AllCharacters;
        if (count is not int many)
        {
            string id = new CharacterSource(definition.QualifiedId).Id;
            if (characters.Find(id) is Character known)
            {
                // Somebody who already belongs somewhere stays there.
                return known.Party is null && !state.Party.Contains(known) ? [known] : [];
            }

            Character person = CharacterMaker.Start(rules, definition, definition.Name);
            if (!characters.AddNew(person, out _))
            {
                return [];
            }

            CharacterMaker.Finish(rules, person, state.Seed);
            return [person];
        }

        List<Character> made = [];
        for (int number = 1; number <= many; number++)
        {
            Character one = CharacterMaker.Start(rules, definition, many == 1 ? definition.Name : $"{definition.Name} {number}");
            characters.AddNumbered(one);
            CharacterMaker.Finish(rules, one, state.Seed);
            made.Add(one);
        }

        return made;
    }

    /// <summary>Where a party's definition starts it: its position, else the first stop of its route, else nowhere.</summary>
    private static CharacterPosition? StartOf(RuleSet rules, Definition definition)
    {
        if (Placing.Written(rules, definition) is CharacterPosition written)
        {
            return written;
        }

        if (!definition.Json.TryGetProperty("route", out JsonElement route) || route.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement at = route[0].GetProperty("at");
        return new CharacterPosition(rules.Reference(definition, "$.route[0].area"), at[0].GetInt32(), at[1].GetInt32());
    }

    internal static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string at) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, at));
        }

        Dictionary<Definition, Definition> belongs = [];
        foreach (Definition party in rules.OfType(DefinitionTypes.Party).OrderBy(party => party.QualifiedId, StringComparer.Ordinal))
        {
            if (rules.Find(DefinitionTypes.Character, party.QualifiedId, out _) is not null)
            {
                Error(party, "party.id", "$.id", $"A party and a character are both called {party.QualifiedId}, so they would have the same ID in play. Rename one.");
            }

            JsonElement members = party.Json.GetProperty("members");
            if (members.GetArrayLength() == 0)
            {
                Error(party, "party.members", "$.members", "A party has at least one member.");
            }

            for (int index = 0; index < members.GetArrayLength(); index++)
            {
                string at = $"$.members[{index}]";
                if (members[index].TryGetProperty("count", out JsonElement count))
                {
                    if (count.GetInt32() < 1)
                    {
                        Error(party, "party.members", $"{at}.count", "count must be at least 1.");
                    }

                    continue;
                }

                if (rules.TryReference(party, $"{at}.character") is not Definition member)
                {
                    continue;
                }

                if (!belongs.TryAdd(member, party))
                {
                    Error(party, "party.members", $"{at}.character", $"{member.QualifiedId} is one person, and is already in {belongs[member].QualifiedId}. A character is in at most one party; to make others like them, give count.");
                }
                else if (member.TryGet("position", out _))
                {
                    Error(party, "party.members", $"{at}.character", $"{member.QualifiedId} has a position of its own. Whoever starts in a party starts where the party does, so leave the character's position out.");
                }
            }

            if (party.Json.TryGetProperty("position", out JsonElement position))
            {
                Placing.CheckWritten(rules, party, position, "A party's position", (path, message) => Error(party, "party.position", path, message));
            }

            if (party.Json.TryGetProperty("route", out JsonElement route))
            {
                CheckRoute(rules, party, route, (path, message) => Error(party, "party.route", path, message));
            }
        }
    }

    private static void CheckRoute(RuleSet rules, Definition party, JsonElement route, Action<string, string> error)
    {
        if (route.GetArrayLength() == 0)
        {
            error("$.route", "A route has at least one stop. A party that stays put needs none.");
        }

        if (party.Json.TryGetProperty("together", out JsonElement together) && !together.GetBoolean())
        {
            error("$.route", "Only a party that travels together follows a route. Give its members schedules or patrols of their own, or leave out together.");
        }

        for (int index = 0; index < route.GetArrayLength(); index++)
        {
            JsonElement stop = route[index];
            if (stop.TryGetProperty("wait", out JsonElement wait) && wait.GetInt32() < 1)
            {
                error($"$.route[{index}].wait", "wait must be at least 1 turn.");
            }

            if (rules.TryReference(party, $"$.route[{index}].area") is Definition area && Placing.Read(rules, stop, area, out string? problem) is null)
            {
                error($"$.route[{index}].at", problem!);
            }
        }
    }
}
