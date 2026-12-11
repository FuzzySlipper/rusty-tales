using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The saved state of hostile on-map combatants: for each area actor with a
/// monster, its pack members' tracks, conditions with their values and timers,
/// casts left and defeat. On-map combat acts on this state directly, so a save
/// mid-fight keeps all of it. Party members carry the same
/// <see cref="DurableCombatantState"/> on their characters. Its clock step
/// ends the conditions whose clock-millisecond timer the game clock reaches.
/// </summary>
public sealed class CombatantsDomain : ITalesDomain
{
    /// <summary>The hostile combatants' saved state.</summary>
    public static CombatantsSection Section { get; } = new();

    public string Id => "combatants";

    public string Description => "Hostile on-map combatants: each area actor's pack members, with their tracks, conditions, timers and casts left, saved mid-fight.";

    /// <summary>The hostile combatants of a running campaign.</summary>
    public static HostileCombatants StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.ClockStep(new ClockStep(ClockPhase.Effects, "combatants.expire", (context, tick) => Expire(CampaignContext.Of(context), tick.EndMs)));
    }

    /// <summary>Ends every party member's and hostile pack member's conditions timed to end by <paramref name="nowMs"/>.</summary>
    private static void Expire(CampaignContext context, long nowMs)
    {
        CampaignState campaign = context.Campaign;
        for (int index = 0; index < campaign.Party.Count; index++)
        {
            Character character = campaign.Party[index];
            foreach (Definition condition in character.Durable.ExpireAt(nowMs))
            {
                context.Emit(new SceneConditionFact(index + 1, character.Name, condition.Name, false));
            }
        }

        foreach (ActorCombatantMember member in campaign.ActorCombatants.Values.SelectMany(actors => actors.Values).SelectMany(actor => actor.Members))
        {
            member.State.ExpireAt(nowMs);
        }
    }
}

/// <summary>Hostile on-map combatant state, keyed by area qualified ID then actor ID.</summary>
public sealed class HostileCombatants
{
    public Dictionary<string, Dictionary<string, ActorCombatantState>> Actors { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// <c>{ "&lt;area&gt;": { "&lt;actor&gt;": { "defeated"?, "members": [ { "name",
/// "cooldown"?, "tracks", "conditions", "condition_values"?, "condition_rounds"?,
/// "condition_expiry_steps"?, "condition_expiry_days"?, "condition_expiry_ms"?,
/// "casts_left"?, "defeated"? } ] } } }</c>.
/// </summary>
public sealed class CombatantsSection : StateSection<HostileCombatants>
{
    private static readonly string[] MemberFields = ["name", "cooldown", .. DurableCombatantState.Fields];

    public override string Id => "combatants";

    public override int Version => 1;

    public override HostileCombatants Create() => new();

    public override void Write(Utf8JsonWriter writer, HostileCombatants state)
    {
        foreach ((string areaId, Dictionary<string, ActorCombatantState> actors) in state.Actors.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (actors.Count == 0)
            {
                continue;
            }

            writer.WriteStartObject(areaId);
            foreach ((string actorId, ActorCombatantState actor) in actors.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(actorId);
                if (actor.Defeated)
                {
                    writer.WriteBoolean("defeated", true);
                }

                writer.WriteStartArray("members");
                foreach (ActorCombatantMember member in actor.Members)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", member.Name);
                    if (member.Cooldown > 0)
                    {
                        writer.WriteNumber("cooldown", member.Cooldown);
                    }

                    member.State.WriteTracks(writer);
                    member.State.WriteConditions(writer);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    public override HostileCombatants Read(JsonElement json, StateReadContext context)
    {
        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        HostileCombatants state = new();
        foreach (JsonProperty areaEntry in json.EnumerateObject())
        {
            string areaPath = $"$.{areaEntry.Name}";
            if (rules.Find(DefinitionTypes.Area, areaEntry.Name, out string? problem) is not Definition area)
            {
                context.Dropped(areaPath, problem!);
                continue;
            }

            if (areaEntry.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error(areaPath, "An area's entry must be an object mapping its actor IDs to their combatant state.");
                continue;
            }

            HashSet<string> declared = area.Json.TryGetProperty("actors", out JsonElement areaActors)
                ? areaActors.EnumerateArray().Select(actor => actor.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
                : [];
            Dictionary<string, ActorCombatantState> actors = new(StringComparer.Ordinal);
            foreach (JsonProperty actorEntry in areaEntry.Value.EnumerateObject())
            {
                string path = $"{areaPath}.{actorEntry.Name}";
                if (!declared.Contains(actorEntry.Name))
                {
                    context.Dropped(path, $"'{actorEntry.Name}' is not an actor of area '{area.QualifiedId}'.");
                }
                else if (ReadActor(actorEntry.Value, path, rules, context) is ActorCombatantState actor)
                {
                    actors[actorEntry.Name] = actor;
                }
            }

            state.Actors[area.QualifiedId] = actors;
        }

        return state;
    }

    private static ActorCombatantState? ReadActor(JsonElement json, string path, RuleSet rules, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error(path, "An actor's combatant state must be an object { \"defeated\"?, \"members\" }.");
            return null;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("defeated" or "members")))
        {
            context.Error($"{path}.{property.Name}", $"'{property.Name}' is not an actor combatant field. Fields: defeated, members.");
        }

        ActorCombatantState actor = new() { Defeated = ReadDefeated(json, path, context) };
        if (!json.TryGetProperty("members", out JsonElement members) || members.ValueKind != JsonValueKind.Array)
        {
            context.Error($"{path}.members", "Missing \"members\": the pack members' state.");
            return null;
        }

        int index = 0;
        foreach (JsonElement entry in members.EnumerateArray())
        {
            string memberPath = $"{path}.members[{index}]";
            index++;
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("name", out JsonElement name)
                || name.ValueKind != JsonValueKind.String)
            {
                context.Error(memberPath, "A pack member must be an object with a string \"name\".");
                continue;
            }

            foreach (JsonProperty property in entry.EnumerateObject().Where(property => !MemberFields.Contains(property.Name)))
            {
                context.Error($"{memberPath}.{property.Name}", $"'{property.Name}' is not a pack member field. Fields: {string.Join(", ", MemberFields)}.");
            }

            int cooldown = 0;
            if (entry.TryGetProperty("cooldown", out JsonElement cooldownJson)
                && (cooldownJson.ValueKind != JsonValueKind.Number || !cooldownJson.TryGetInt32(out cooldown) || cooldown < 0))
            {
                context.Error($"{memberPath}.cooldown", "cooldown must be a nonnegative whole number of ticks.");
            }

            DurableCombatantState durable = DurableCombatantState.Read(entry, memberPath, rules, context.Error, context.Dropped);
            actor.Members.Add(new ActorCombatantMember { Name = name.GetString()!, Cooldown = cooldown, State = durable });
        }

        return actor;
    }

    private static bool ReadDefeated(JsonElement json, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("defeated", out JsonElement defeated))
        {
            return false;
        }

        if (defeated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            context.Error($"{path}.defeated", "defeated must be true or false.");
            return false;
        }

        return defeated.GetBoolean();
    }
}
