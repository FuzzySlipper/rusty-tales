using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// A tactical body's members. The party body's members are the campaign's party. Any other
/// body names its members with <c>members</c>: each a monster, so it has tracks, conditions
/// and casts (the same <see cref="Campaigns.ActorCombatantMember"/> shape a hostile pack
/// member has), acts as its own actor, and can fall. A body with no members (a thicket, a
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
            new("monster", new ReferenceKind("monster"), true, "What the member is: its tracks, conditions and casts come from this monster."),
            new("id", new TextKind(), false, "The member's ID, which commands use to name it (default the body's ID for a body's only member, else <body>.<n> counting from 1 down the list). Only with count 1."),
            new("name", new TextKind(), false, "Its name in facts (default the monster's; members sharing a name are numbered)."),
            new("count", new IntegerKind(), false, "How many of this monster (default 1)."),
        ])),
        false,
        "The creatures the body is: one for a lone monster, several for a group that moves and fights as one body. Each is its own actor, and a hit lands on one of them. Not for the party body, whose members are the party.");

    public static Field PlacementOnDefeat { get; } = new(
        "on_defeat",
        new ReferenceKind("event"),
        false,
        "An event that runs when the body is defeated (all its members down), after it has left the area: loot, a corpse, a door opening.");

    public static void Register(DomainRegistration domain)
    {
        domain.ReadCheck(TacticsTypes.Tactics.Name, null, "tactics.members", CheckPlacements);
        domain.Fact("member_down", "A member of a tactical body falls at at_ms: the combat's defeated rule holds for it after a hit.");
        domain.Fact("body_defeated", "Every member of a tactical body is down at at_ms: it leaves the area for good, and its on_defeat event runs.");
        domain.Fact("members", "Each body's members: their tracks and whether they are down (the members command).");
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

    /// <summary>The members <paramref name="entry"/> (the body at <c>$.bodies[index]</c> of <paramref name="tactics"/>) names, with their IDs and names worked out.</summary>
    public static IReadOnlyList<MemberPlacement> Read(IDefinitionLookup definitions, IDefinition tactics, JsonElement entry, int index, string bodyId)
    {
        if (!entry.TryGetProperty("members", out JsonElement members))
        {
            return [];
        }

        List<(string Id, string Name, IDefinition Monster)> listed = [];
        foreach ((string id, int listedAt) in IdsOf(members, bodyId))
        {
            JsonElement member = members[listedAt];
            IDefinition monster = definitions.Reference(tactics, $"$.bodies[{index}].members[{listedAt}].monster");
            string name = member.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString()! : monster.Json.GetProperty("name").GetString()!;
            listed.Add((id, name, monster));
        }

        List<MemberPlacement> placed = [];
        for (int n = 0; n < listed.Count; n++)
        {
            (string id, string name, IDefinition monster) = listed[n];
            int sharing = listed.Count(other => other.Name == name);
            int ordinal = listed.Take(n + 1).Count(other => other.Name == name);
            placed.Add(new MemberPlacement(id, sharing > 1 ? $"{name} {ordinal}" : name, monster));
        }

        return placed;
    }
}

/// <summary>One member of a body that isn't the party: its ID, its name and the monster it is.</summary>
public sealed record MemberPlacement(string Id, string Name, IDefinition Monster);

/// <summary>Members' lasting state and the bodies defeated for good, in the tactics section.</summary>
public sealed partial class TacticsSection
{
    private static void WriteMembers(Utf8JsonWriter writer, TacticalBody body)
    {
        if (body.Members.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("members");
        foreach ((string id, Campaigns.ActorCombatantMember member) in body.Members)
        {
            writer.WriteStartObject(id);
            member.State.WriteTracks(writer);
            member.State.WriteConditions(writer);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads a body's members; a member its placement no longer names is left out with a warning (the world gives a newly named one a fresh start).</summary>
    private static void ReadMembers(TacticalBody body, JsonElement json, BodyPlacement placement, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("members", out JsonElement members))
        {
            return;
        }

        if (members.ValueKind != JsonValueKind.Object)
        {
            context.Error($"{path}.members", "members is an object of each member's state by member ID.");
            return;
        }

        Core.Rules.RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        foreach (JsonProperty entry in members.EnumerateObject())
        {
            string memberPath = $"{path}.members.{entry.Name}";
            if (placement.Members.FirstOrDefault(member => member.Id == entry.Name) is not MemberPlacement named)
            {
                context.Dropped(memberPath, $"'{body.Id}' has no member '{entry.Name}' any more; its state is left out.");
                continue;
            }

            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error(memberPath, "A member's state is an object of its tracks and conditions.");
                continue;
            }

            Combat.DurableCombatantState state = Combat.DurableCombatantState.Read(entry.Value, memberPath, rules, context.Error, context.Dropped);
            body.Members[named.Id] = new Campaigns.ActorCombatantMember { Name = named.Name, State = state };
        }
    }

    private static void WriteDefeated(Utf8JsonWriter writer, TacticsState state)
    {
        if (state.Defeated.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("defeated");
        foreach ((string area, SortedSet<string> bodies) in state.Defeated)
        {
            writer.WriteStartArray(area);
            foreach (string body in bodies)
            {
                writer.WriteStringValue(body);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void ReadDefeated(JsonElement json, TacticsState state, StateReadContext context)
    {
        if (!json.TryGetProperty("defeated", out JsonElement defeated))
        {
            return;
        }

        if (defeated.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.defeated", "defeated is an object of each area's defeated body IDs.");
            return;
        }

        foreach (JsonProperty area in defeated.EnumerateObject())
        {
            if (area.Value.ValueKind != JsonValueKind.Array || area.Value.EnumerateArray().Any(body => body.ValueKind != JsonValueKind.String))
            {
                context.Error($"$.defeated.{area.Name}", "An area's defeated bodies are a list of body IDs.");
                continue;
            }

            if (TacticsArea.Find(context.Definitions, area.Name) is null)
            {
                context.Dropped($"$.defeated.{area.Name}", $"The loaded modules declare no tactics for area '{area.Name}'; its defeated bodies are left out.");
                continue;
            }

            state.Defeated[area.Name] = new SortedSet<string>(area.Value.EnumerateArray().Select(body => body.GetString()!), StringComparer.Ordinal);
        }
    }
}
