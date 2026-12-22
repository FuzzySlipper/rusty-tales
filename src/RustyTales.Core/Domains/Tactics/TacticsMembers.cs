using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// A tactical body's members. The party body's members are the campaign's party. Any other
/// body names its members with <c>members</c>: each a character, so it has tracks, conditions
/// and casts (it is a <see cref="Character"/>), acts as its own actor, and can fall. A body with no members (a thicket, a
/// cart) acts as itself and a hit on it has no operations to run. When every member of a
/// body is down the body is defeated: it leaves the area for good, and its placement's
/// <c>on_defeat</c> event runs.
/// </summary>
internal static class TacticsMembers
{
    public static Field PlacementMembers { get; } = new(
        "members",
        new ListKind(new ObjectKind(
        [
            new("character", new ReferenceKind("character"), true, "What the member is: its tracks, conditions and casts come from this character."),
            new("id", new TextKind(), false, "The member's ID in its body, which a player may type in commands; its character ID is <module>.<area>.<body>.<id>, or <module>.<area>.<body> for a body's only member (default the body's ID for a body's only member, else <body>.<n> counting from 1 down the list). Only with count 1."),
            new("name", new TextKind(), false, "Its name in facts (default the character's; members sharing a name are numbered)."),
            new("count", new IntegerKind(), false, "How many of this character (default 1)."),
        ])),
        false,
        "The creatures the body is: one for a lone character, several for a group that moves and fights as one body. Each is its own actor, and a hit lands on one of them. Not for the party body, whose members are the party.");

    public static Field PlacementOnDefeat { get; } = new(
        "on_defeat",
        new ReferenceKind("event"),
        false,
        "An event that runs when the body is defeated (all its members down), after it has left the area: loot, a corpse, a door opening.");

    public static Field PlacementFormation { get; } = new(
        "formation",
        new ReferenceKind("formation"),
        false,
        "A formation for the body's members (see `tales schema formation`), turned with the body's facing: they take its positions in its fill order, as the members list them, and keep them in saves, and a blow at the body is cast through its board. Not for the party body, whose formation the campaign names.");

    public static void Register(DomainRegistration domain)
    {
        domain.ReadCheck(TacticsTypes.Tactics.Name, null, "tactics.members", CheckPlacements);
        domain.SetCheck("tactics.member_formation", CheckFormations);
        domain.SetCheck("tactics.member_id", CheckCharacterIds);
        domain.Fact("member_down", "A member of a tactical body falls at at_ms: the combat's defeated rule holds for it after a hit.");
        domain.Fact("body_defeated", "Every member of a tactical body is down at at_ms: it leaves the area for good, and its on_defeat event runs.");
        domain.Fact("members", "Each body's members: their tracks and whether they are down (the members command).");
        domain.Fact("member_condition_ended", "A tactical body's member's condition ends at at_ms, when the game clock reaches its clock-millisecond timer.");
        domain.EventPoint(TacticsHooks.MemberDown);
        domain.EventPoint(TacticsHooks.BodyDefeated);
        domain.Command(new TacticsCommands.MembersCommand());
    }

    private static void CheckPlacements(IDefinition tactics, Action<string, string> report)
    {
        int index = 0;
        foreach (JsonElement entry in tactics.Json.GetProperty("bodies").EnumerateArray())
        {
            string path = $"$.bodies[{index}]";
            index++;
            bool party = entry.TryGetProperty("party", out JsonElement partyEl) && partyEl.GetBoolean();
            if (party && entry.TryGetProperty("members", out _))
            {
                report($"{path}.members", "The party body's members are the party; only other bodies name members.");
            }

            if (party && entry.TryGetProperty("on_defeat", out _))
            {
                report($"{path}.on_defeat", "The party body is never defeated as a body; only other bodies take on_defeat.");
            }

            if (party && entry.TryGetProperty("formation", out _))
            {
                report($"{path}.formation", "The campaign names the party's formation; only other bodies name one here.");
            }
            else if (entry.TryGetProperty("formation", out _) && !entry.TryGetProperty("members", out _))
            {
                report($"{path}.formation", "A formation places members; this body has none.");
            }

            if (!entry.TryGetProperty("members", out JsonElement members))
            {
                continue;
            }

            if (members.GetArrayLength() == 0)
            {
                report($"{path}.members", "A body with members has at least one; leave members out for a body with none.");
            }

            int memberIndex = 0;
            foreach (JsonElement member in members.EnumerateArray())
            {
                string memberPath = $"{path}.members[{memberIndex}]";
                memberIndex++;
                int count = member.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
                if (count < 1)
                {
                    report($"{memberPath}.count", "count is at least 1.");
                }

                if (member.TryGetProperty("id", out _) && count != 1)
                {
                    report($"{memberPath}.id", "A member with an id is one member; leave out count, or leave out id and let the members be numbered.");
                }
            }

            string bodyId = entry.TryGetProperty("id", out JsonElement bodyIdEl) ? bodyIdEl.GetString()! : "";
            Dictionary<string, int> first = new(StringComparer.Ordinal);
            foreach ((string id, int listedAt) in IdsOf(members, bodyId))
            {
                if (first.TryAdd(id, listedAt))
                {
                    continue;
                }

                string other = first[id] == listedAt ? "another of its count" : $"members[{first[id]}]";
                report($"{path}.members[{listedAt}]", $"This member's ID would be '{id}', which {other} already has (a member without an id is numbered '{bodyId}.<n>' by its place in the list, counts expanded). Give each member its own ID.");
            }
        }
    }

    /// <summary>
    /// Each member's ID, in list order with counts expanded, and the index of the entry in
    /// <paramref name="members"/> it comes from: its id, else the body's ID for a body's only
    /// member, else <c>&lt;body&gt;.&lt;n&gt;</c> by its place in the expanded list.
    /// </summary>
    private static List<(string Id, int ListedAt)> IdsOf(JsonElement members, string bodyId)
    {
        List<(string? Id, int ListedAt)> listed = [];
        int memberIndex = 0;
        foreach (JsonElement member in members.EnumerateArray())
        {
            int count = member.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
            string? id = member.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
            for (int copy = 0; copy < count; copy++)
            {
                listed.Add((id, memberIndex));
            }

            memberIndex++;
        }

        return listed
            .Select((entry, n) => (entry.Id ?? (listed.Count == 1 ? bodyId : $"{bodyId}.{n + 1}"), entry.ListedAt))
            .ToList();
    }

    /// <summary>What gives someone written in an area's tactics their character ID: <c>&lt;module&gt;.&lt;area&gt;.&lt;body&gt;</c>, and <c>.&lt;member&gt;</c> for one of several.</summary>
    public static CharacterSource SourceOf(IDefinition area, string body, string member) =>
        new(area.QualifiedId, Inside: member == body || member.StartsWith($"{body}.", StringComparison.Ordinal) ? member : $"{body}.{member}");

    /// <summary>Everyone written in an area's tactics gets a character ID of their own.</summary>
    private static void CheckCharacterIds(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        Dictionary<string, string> given = new(StringComparer.Ordinal);
        foreach (IDefinition tactics in definitions.OfType(TacticsTypes.Tactics.Name))
        {
            TacticsArea setup = TacticsArea.Read(definitions, tactics, definitions.Reference(tactics, "$.area"));
            for (int index = 0; index < setup.Placements.Count; index++)
            {
                BodyPlacement placement = setup.Placements[index];
                foreach (MemberPlacement member in placement.Members)
                {
                    CharacterSource source = SourceOf(setup.Area, placement.Id, member.Id);
                    string? problem = source.Problem
                        ?? (given.TryAdd(source.Id, placement.Id) ? null : $"The character ID '{source.Id}' would name members of both '{given[source.Id]}' and '{placement.Id}'. Rename one of them.");
                    if (problem is not null)
                    {
                        (string module, string file, string jsonPath) = tactics.DiagnosticLocation($"$.bodies[{index}].members");
                        report(new ModuleDiagnostic("tactics.member_id", problem, module, file, jsonPath));
                    }
                }
            }
        }
    }

    /// <summary>Leaves out the members whose character a save doesn't have, with a warning; their places get someone new.</summary>
    public static void DropMissing(DomainState domains, CharacterCollection characters, Action<string, string> dropped)
    {
        if (TacticsDomain.Find(domains) is not TacticsState tactics)
        {
            return;
        }

        foreach ((string area, SortedDictionary<string, TacticalBody> bodies) in tactics.Areas)
        {
            foreach (TacticalBody body in bodies.Values)
            {
                foreach ((string member, string character) in body.Members.Where(member => characters.Find(member.Value) is null).ToList())
                {
                    body.Members.Remove(member);
                    body.Places.Remove(character);
                    dropped($".areas.{area}.{body.Id}.members.{member}", $"The save has no character '{character}'; '{body.Id}' gets someone new in their place.");
                }
            }
        }
    }

    /// <summary>Every body's formation has a position for each of its members.</summary>
    private static void CheckFormations(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (IDefinition tactics in definitions.OfType(TacticsTypes.Tactics.Name))
        {
            TacticsArea setup = TacticsArea.Read(definitions, tactics, definitions.Reference(tactics, "$.area"));
            for (int index = 0; index < setup.Placements.Count; index++)
            {
                BodyPlacement placement = setup.Placements[index];
                if (placement.Formation is not IDefinition formation || placement.Party)
                {
                    continue;
                }

                int positions = FormationShape.Read(definitions, formation).Fill.Count;
                if (positions < placement.Members.Count)
                {
                    (string module, string file, string jsonPath) = tactics.DiagnosticLocation($"$.bodies[{index}].formation");
                    report(new ModuleDiagnostic(
                        "tactics.member_formation",
                        $"'{placement.Name}' has {placement.Members.Count} members, but '{formation.QualifiedId}' places only {positions}; name a formation with a position for each, or fewer members.",
                        module,
                        file,
                        jsonPath));
                }
            }
        }
    }

    /// <summary>The members <paramref name="entry"/> (the body at <c>$.bodies[index]</c> of <paramref name="tactics"/>) names, with their IDs and names worked out.</summary>
    public static IReadOnlyList<MemberPlacement> Read(IDefinitionLookup definitions, IDefinition tactics, JsonElement entry, int index, string bodyId)
    {
        if (!entry.TryGetProperty("members", out JsonElement members))
        {
            return [];
        }

        List<(string Id, string Name, IDefinition Template)> listed = [];
        foreach ((string id, int listedAt) in IdsOf(members, bodyId))
        {
            JsonElement member = members[listedAt];
            IDefinition template = definitions.Reference(tactics, $"$.bodies[{index}].members[{listedAt}].character");
            string name = member.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString()! : template.Json.GetProperty("name").GetString()!;
            listed.Add((id, name, template));
        }

        List<MemberPlacement> placed = [];
        for (int n = 0; n < listed.Count; n++)
        {
            (string id, string name, IDefinition template) = listed[n];
            int sharing = listed.Count(other => other.Name == name);
            int ordinal = listed.Take(n + 1).Count(other => other.Name == name);
            placed.Add(new MemberPlacement(id, sharing > 1 ? $"{name} {ordinal}" : name, template));
        }

        return placed;
    }
}

/// <summary>One member of a body that isn't the party: its ID, its name and the character it is.</summary>
/// <param name="Template">Null for someone a player made, who has no definition.</param>
public sealed record MemberPlacement(string Id, string Name, IDefinition? Template);

/// <summary>Members' lasting state and the bodies defeated for good, in the tactics section.</summary>
public sealed partial class TacticsSection
{
    private static void WriteMembers(Utf8JsonWriter writer, TacticalBody body)
    {
        if (body.Places.Count > 0)
        {
            writer.WriteStartObject("places");
            foreach ((string member, string position) in body.Places)
            {
                writer.WriteString(member, position);
            }

            writer.WriteEndObject();
        }

        if (body.Members.Count == 0 || (body.IsPerson && body.Members.Count == 1 && body.Members.ContainsKey(body.Id)))
        {
            return;
        }

        writer.WriteStartObject("members");
        foreach ((string id, string character) in body.Members)
        {
            writer.WriteString(id, character);
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads who a body's members are; a member its placement no longer names is left out with a warning.</summary>
    private static void ReadMembers(TacticalBody body, JsonElement json, BodyPlacement placement, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("members", out JsonElement members))
        {
            return;
        }

        if (members.ValueKind != JsonValueKind.Object)
        {
            context.Error($"{path}.members", "members is an object of each member's character ID by member ID.");
            return;
        }

        foreach (JsonProperty entry in members.EnumerateObject())
        {
            string memberPath = $"{path}.members.{entry.Name}";
            if (placement.Members.FirstOrDefault(member => member.Id == entry.Name) is null)
            {
                context.Dropped(memberPath, $"'{body.Id}' has no member '{entry.Name}' any more; the body goes on without them.");
                continue;
            }

            if (entry.Value.ValueKind != JsonValueKind.String)
            {
                context.Error(memberPath, "A member is a character ID.");
                continue;
            }

            body.Members[entry.Name] = entry.Value.GetString()!;
        }

        ReadPlaces(body, json, placement, path, context);
    }

    /// <summary>Reads where a body's members stand in its formation; a place for a member it no longer has, or a position its formation no longer has, is left out with a warning (the member takes a free one).</summary>
    private static void ReadPlaces(TacticalBody body, JsonElement json, BodyPlacement placement, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("places", out JsonElement places))
        {
            return;
        }

        if (places.ValueKind != JsonValueKind.Object || places.EnumerateObject().Any(place => place.Value.ValueKind != JsonValueKind.String))
        {
            context.Error($"{path}.places", "places is an object of each member's position ID by character ID.");
            return;
        }

        HashSet<string> positions = placement.Formation is IDefinition formation
            ? FormationShape.Read(context.Definitions, formation).Positions.Select(position => position.Key).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (JsonProperty place in places.EnumerateObject())
        {
            string position = place.Value.GetString()!;
            if (!body.Members.ContainsValue(place.Name) || !positions.Contains(position) || body.Places.ContainsValue(position))
            {
                context.Dropped($"{path}.places.{place.Name}", $"'{body.Id}' has no member '{place.Name}' at a free position '{position}' of its formation any more; it takes a free position.");
                continue;
            }

            body.Places[place.Name] = position;
        }
    }

    private static void WriteByArea(Utf8JsonWriter writer, string field, SortedDictionary<string, SortedSet<string>> byArea)
    {
        if (byArea.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(field);
        foreach ((string area, SortedSet<string> entries) in byArea)
        {
            writer.WriteStartArray(area);
            foreach (string entry in entries)
            {
                writer.WriteStringValue(entry);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void ReadByArea(JsonElement json, string field, string what, string listed, SortedDictionary<string, SortedSet<string>> into, StateReadContext context)
    {
        if (!json.TryGetProperty(field, out JsonElement byArea))
        {
            return;
        }

        if (byArea.ValueKind != JsonValueKind.Object)
        {
            context.Error($"$.{field}", $"{field} is an object of each area's {what}.");
            return;
        }

        foreach (JsonProperty area in byArea.EnumerateObject())
        {
            if (area.Value.ValueKind != JsonValueKind.Array || area.Value.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.String))
            {
                context.Error($"$.{field}.{area.Name}", $"An area's {what} are a list of {listed}.");
                continue;
            }

            if (TacticsArea.Find(context.Definitions, area.Name) is null)
            {
                context.Dropped($"$.{field}.{area.Name}", $"The loaded modules declare no tactics for area '{area.Name}'; its {what} are left out.");
                continue;
            }

            into[area.Name] = new SortedSet<string>(area.Value.EnumerateArray().Select(entry => entry.GetString()!), StringComparer.Ordinal);
        }
    }
}
