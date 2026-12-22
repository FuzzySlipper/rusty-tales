using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// A tactical body's members. The party body's members are the campaign's party. Any other
/// body names its members with <c>members</c>: each a monster, so it has tracks, conditions
/// and casts (a <see cref="BodyMember"/>), acts as its own actor, and can fall. A body with no members (a thicket, a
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

    public static Field PlacementFormation { get; } = new(
        "formation",
        new ReferenceKind("formation"),
        false,
        "A formation for the body's members (see `tales schema formation`), turned with the body's facing: they take its positions in its fill order, as the members list them, and keep them in saves, and a blow at the body is cast through its board. Not for the party body, whose formation the campaign names.");

    public static void Register(DomainRegistration domain)
    {
        domain.ReadCheck(TacticsTypes.Tactics.Name, null, "tactics.members", CheckPlacements);
        domain.SetCheck("tactics.member_formation", CheckFormations);
        domain.Fact("member_down", "A member of a tactical body falls at at_ms: the combat's defeated rule holds for it after a hit.");
        domain.Fact("body_defeated", "Every member of a tactical body is down at at_ms: it leaves the area for good, and its on_defeat event runs.");
        domain.Fact("members", "Each body's members: their tracks and whether they are down (the members command).");
        domain.Fact("member_condition_ended", "A tactical body's member's condition ends at at_ms, when the game clock reaches its clock-millisecond timer.");
        domain.EventPoint(TacticsHooks.MemberDown);
        domain.EventPoint(TacticsHooks.BodyDefeated);
        domain.Command(new TacticsCommands.MembersCommand());
        domain.ClockWork(new ClockWork("tactics.expire", ClockPhase.Effects, NextExpiry, context => Expire(CampaignContext.Of(context), context.NowMs)));
    }

    private static ClockDeadline? NextExpiry(DomainContext context)
    {
        TacticsState? tactics = TacticsDomain.Find(context.State);
        if (tactics is null)
        {
            return null;
        }

        Func<Conditions.ActiveCondition, bool>? filter = Systemic.SystemicDomain.Find(context.State) is not null
            ? static entry => !Systemic.StimulusEngine.IsSystemicTimed(entry)
            : null;
        long? earliest = null;
        foreach (SortedDictionary<string, TacticalBody> bodies in tactics.Areas.Values)
        {
            foreach (TacticalBody body in bodies.Values)
            {
                foreach (BodyMember member in body.Members.Values)
                {
                    if (member.State.ActiveConditions.NextExpiryMs(filter) is long at)
                    {
                        earliest = earliest is null ? at : Math.Min(earliest.Value, at);
                    }
                }
            }
        }

        return earliest is long due ? new ClockDeadline(ClockTimeBasis.Simulation, due) : null;
    }

    /// <summary>
    /// Ends the conditions of every tactical body's members, in every area, whose clock-millisecond
    /// timer is at or before <paramref name="nowMs"/>, as <c>party.expire</c> does the party's.
    /// </summary>
    private static void Expire(CampaignContext context, long nowMs)
    {
        Func<Conditions.ActiveCondition, bool>? filter = Systemic.SystemicDomain.Find(context.State) is not null
            ? static entry => !Systemic.StimulusEngine.IsSystemicTimed(entry)
            : null;
        foreach ((string areaId, SortedDictionary<string, TacticalBody> bodies) in TacticsDomain.StateOf(context.State).Areas)
        {
            TacticsArea? setup = TacticsArea.Find(context.Definitions, areaId);
            foreach (TacticalBody body in bodies.Values)
            {
                string bodyName = setup?.Placement(body.Id)?.Name ?? body.Id;
                foreach ((string memberId, BodyMember member) in body.Members)
                {
                    foreach (Definition condition in member.State.ExpireAt(nowMs, filter))
                    {
                        context.Emit(new MemberConditionEndedFact(areaId, body.Id, bodyName, memberId, member.Name, condition.Name, nowMs));
                    }
                }
            }
        }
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
        if (body.Places.Count > 0)
        {
            writer.WriteStartObject("places");
            foreach ((string member, string position) in body.Places)
            {
                writer.WriteString(member, position);
            }

            writer.WriteEndObject();
        }

        if (body.Members.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("members");
        foreach ((string id, BodyMember member) in body.Members)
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
        ReadPlaces(body, json, placement, path, context);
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
            body.Members[named.Id] = new BodyMember { Name = named.Name, State = state };
        }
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
            context.Error($"{path}.places", "places is an object of each member's position ID by member ID.");
            return;
        }

        HashSet<string> positions = placement.Formation is IDefinition formation
            ? FormationShape.Read(context.Definitions, formation).Positions.Select(position => position.Key).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (JsonProperty place in places.EnumerateObject())
        {
            string position = place.Value.GetString()!;
            if (!placement.Members.Any(member => member.Id == place.Name) || !positions.Contains(position) || body.Places.ContainsValue(position))
            {
                context.Dropped($"{path}.places.{place.Name}", $"'{body.Id}' has no member '{place.Name}' at a free position '{position}' of its formation any more; it takes a free position.");
                continue;
            }

            body.Places[place.Name] = position;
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
