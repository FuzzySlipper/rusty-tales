using System.Collections.Concurrent;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Kernel.Definitions;
using RustyTales.Core.Campaigns;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>What body someone who stands in the area by themselves, or a party that travels together, has here: their own, or their leader's (<c>behavior.body</c>), else the area's <c>people</c>.</summary>
public sealed partial class TacticsArea
{
    private readonly ConcurrentDictionary<IDefinition, (IDefinition? Body, IDefinition? Behavior)> _peopleBodies = new();

    /// <summary>The body someone takes here whose own definition names none, or null.</summary>
    public IDefinition? PeopleBody { get; }

    /// <summary>The tactical_behavior someone runs here whose own definition names none, or null.</summary>
    public IDefinition? PeopleBehavior { get; }

    /// <summary>
    /// The placement of <paramref name="who"/>, or of the party called <paramref name="name"/> they lead, whose place here
    /// is <paramref name="home"/>, or null when they have no body. <paramref name="before"/> is given back while it still holds.
    /// </summary>
    internal BodyPlacement? PersonPlacement(string id, string name, Character who, IReadOnlyList<Character> members, CharacterPosition home, BodyPlacement? before)
    {
        (IDefinition? body, IDefinition? behavior) = who.Template is IDefinition template
            ? _peopleBodies.GetOrAdd(template, OwnBody)
            : (PeopleBody, PeopleBehavior);
        if (body is null)
        {
            return null;
        }

        JsonElement json = body.Json;
        string faction = who.Faction ?? (json.TryGetProperty("faction", out JsonElement own) ? own.GetString()! : "neutral");
        if (before is not null
            && before.Body == body && before.Behavior == behavior && before.Name == name && before.Faction == faction
            && before.At == (home.X, home.Y) && before.Pos == home.Point
            && before.Members.Select(member => (member.Id, member.Name)).SequenceEqual(members.Select(member => (member.Id, member.Name))))
        {
            return before;
        }

        int stepMs = json.GetProperty("step_ms").GetInt32();
        return new BodyPlacement(
            id,
            name,
            body,
            json.TryGetProperty("size", out JsonElement size) ? size.GetInt32() : 1,
            faction,
            stepMs,
            json.TryGetProperty("turn_ms", out JsonElement turn) ? turn.GetInt32() : stepMs / 2,
            json.TryGetProperty("dodge_ms", out JsonElement dodge) ? dodge.GetInt32() : null,
            Party: false,
            Player: false,
            At: (home.X, home.Y),
            Facing: home.Facing ?? Facing.North,
            Route: [],
            Behavior: behavior,
            Members: [.. members.Select(member => new MemberPlacement(member.Id, member.Name, member.Template))],
            Pos: home.Point,
            MoveSpeed: json.TryGetProperty("move_speed", out JsonElement speed) ? speed.GetDouble() : 0,
            Flying: json.TryGetProperty("flying", out JsonElement flying) && flying.GetBoolean(),
            Radius: json.TryGetProperty("radius", out JsonElement radius) ? radius.GetDouble() : 0.5,
            Height: json.TryGetProperty("height", out JsonElement height) ? height.GetDouble() : 1.8,
            CorpseTtlMs: json.TryGetProperty("corpse_ttl_ms", out JsonElement lies) ? lies.GetInt32() : null,
            AggroRadius: json.TryGetProperty("aggro_radius", out JsonElement aggro) ? aggro.GetDouble() : 0,
            Pain: PainOf(_definitions, body),
            OnDamaged: json.TryGetProperty("on_damaged", out _) ? _definitions.Reference(body, "$.on_damaged") : null,
            DropPickups: json.TryGetProperty("drop_pickups", out JsonElement drops) && drops.GetBoolean(),
            Corpse: !json.TryGetProperty("corpse", out JsonElement corpse) || corpse.GetBoolean(),
            RagdollOnDeath: json.TryGetProperty("ragdoll_on_death", out JsonElement ragdoll) ? ragdoll.GetBoolean() : RagdollOnDeath);
    }

    private (IDefinition? Body, IDefinition? Behavior) OwnBody(IDefinition template)
    {
        return (Own("body") ?? PeopleBody, Own("tactics") ?? PeopleBehavior);

        IDefinition? Own(string field) =>
            template.Json.TryGetProperty("behavior", out JsonElement behavior) && behavior.TryGetProperty(field, out _)
                ? _definitions.Reference(template, $"$.behavior.{field}")
                : null;
    }
}
