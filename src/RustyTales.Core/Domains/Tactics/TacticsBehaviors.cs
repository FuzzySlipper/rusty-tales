using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Real-time behavior machines: a body that isn't the party runs a
/// <c>tactical_behavior</c>, a set of named states that each do one thing (patrol, alert,
/// chase, search, retreat, hold_range) and move to another when a transition's guard
/// holds, the highest score first. The body remembers what it was after and where it last
/// saw it; it thinks every think_ms of game time, in the clock's Ai phase.
/// </summary>
internal static class TacticsBehaviors
{
    /// <summary>The nearest a hold_range state lets its target come when it names no min.</summary>
    internal const int DefaultMin = 2;

    /// <summary>What a state does.</summary>
    public static readonly string[] Kinds = ["patrol", "wander", "alert", "chase", "search", "retreat", "hold_range", "return_home", "follow_party"];

    /// <summary>What a body knows as it thinks, read by guards and scores as behavior.&lt;name&gt;.</summary>
    public static readonly string[] Values = ["foes_seen", "threats_seen", "distance", "home_distance", "dist_to_leader", "squad_stance", "state_ms", "since_seen_ms", "at_last_seen", "heard", "since_heard_ms"];

    private const Roots Reads = Roots.Behavior | Roots.Campaign | Roots.Area;

    private const string WhatItKnows = "behavior.foes_seen (how many it sees that it is hostile to), behavior.threats_seen (how many it sees that are hostile to it; retreat backs away from them), behavior.distance (steps to the foe it is after, or to where it last saw or heard one; -1: none), behavior.home_distance (distance in world units or steps from its spawn position), behavior.dist_to_leader (distance in world units or steps from the active party leader; -1: none), behavior.squad_stance (text: current squad stance 'follow', 'hold', 'engage', or 'focus'), behavior.state_ms (how long it has been in this state), behavior.since_seen_ms (since it last saw or heard a foe; -1: never), behavior.at_last_seen (1 when it stands where it last saw or heard one), behavior.heard (1 when a loud timed_action was heard since its last think, else 0), behavior.since_heard_ms (since it last heard a loud timed_action; -1: never) and its parameters";

    public static DefinitionType Type { get; } = new(
        "tactical_behavior",
        "How a body that isn't the party acts on its own in a tactical area: named states, each doing one thing, and the transitions between them. patrol walks the body's route or continuous waypoints; wander strolls deterministically around its spawn pos within radius (pausing naturally and avoiding fluid/hazard surfaces); alert stands and faces the foe it noticed; chase goes after its target and uses act when the target is in reach; search goes to where it last saw a foe and then wanders; retreat backs away from the threat until it is distance steps off; hold_range keeps a target it sees between min and max steps away and uses act from there, and stays facing where it last saw or heard one while it sees none, unless it was attacked; return_home breaks off pursuit, walks back to its spawn position, and clears provocation on arrival; follow_party moves in loose fireteam formation behind the party leader with hysteresis, personal-space separation, optional catchup sprint and max_leash regrouping. A foe is a body of another faction (not neutral) within sight steps that it can see. Every think_ms of game time the body looks, takes the transition of its state whose guard holds with the highest score (the first listed on a tie), and does its state's thing. Guards and scores read " + WhatItKnows + ". Put the behavior on a body in an area's tactics (behavior).",
        [
            new("name", new TextKind(), true, "What the behavior is called."),
            new("think_ms", new IntegerKind(), false, "How often the body thinks, in game milliseconds (default 200)."),
            new("sight", new IntegerKind(), false, "How many steps away it can see a foe (default 5)."),
            new("hearing", new IntegerKind(), false, "How many steps away it passively hears a foe regardless of walls, facing or sight (default 0: sight only). A non-allied timed_action with noise > 0 is also heard up to max(noise, hearing) steps away, setting behavior.heard and updating its last-known cell."),
            new("leash", new NumberKind(), false, "Optional maximum chase distance in world units/steps from spawn position. When exceeded during chase, hold_range, or search, the body breaks off pursuit, clears provocation, and returns home."),
            new("view", new EnumKind(["front", "around"]), false, "front (the default): it sees only what isn't behind it; around: every way."),
            new("parameters", new MapKind(new TextKind(), new NumberKind()), false, "Named numbers its guards and scores read as behavior.<name>."),
            new("start", new TextKind(), true, "The state it starts in."),
            new("states", new MapKind(new TextKind(), new ObjectKind(
            [
                new("do", new EnumKind(Kinds), true, "What the body does in this state."),
                new("act", new ReferenceKind(TacticsActionTypes.TimedAction.Name), false, "chase, retreat, hold_range and follow_party: one of the body's actions it uses on its target when it can (the action's target shape decides what it reaches)."),
                new("min", new IntegerKind(), false, "hold_range: the nearest it lets its target come, in steps (default 2)."),
                new("max", new IntegerKind(), false, "hold_range: the farthest it lets its target get, in steps (default min + 2)."),
                new("distance", new IntegerKind(), false, "retreat: how many steps from the threat it backs away to (default 3); wander: alias for radius."),
                new("radius", new NumberKind(), false, "wander: horizontal tether radius in world units around spawn pos (default 8.0)."),
                new("leash", new NumberKind(), false, "chase / hold_range / search: optional per-state maximum distance from spawn position before breaking off pursuit and returning home (overrides top-level leash)."),
                new("pause_min_ms", new IntegerKind(), false, "wander / patrol: minimum idle pause in ms upon reaching a wander point or waypoint (default 1200 for wander, 0 for patrol)."),
                new("pause_max_ms", new IntegerKind(), false, "wander / patrol: maximum idle pause in ms upon reaching a wander point or waypoint (default 3500 for wander, 0 for patrol)."),
                new("speed_scale", new NumberKind(), false, "Optional continuous movement speed multiplier (> 0; defaults to 0.6 for wander, 0.75 for patrol, 1.0 otherwise)."),
                new("slot_offset", new ListKind(new NumberKind(), 2), false, "follow_party: optional [lateral, back] offset in world units relative to the leader's formation heading (e.g. [-1.1, 1.4] left-rear, [1.1, 1.4] right-rear)."),
                new("follow_min", new NumberKind(), false, "follow_party: minimum comfortable distance to the formation slot before halting (default 0.6)."),
                new("catchup_dist", new NumberKind(), false, "follow_party: distance to slot at which the follower sprints to catch up (default 3.5; 0 disables boost)."),
                new("max_leash", new NumberKind(), false, "follow_party: maximum distance from the leader before deterministically regrouping behind the leader (default 14.0; 0 disables regroup)."),
                new("separation", new NumberKind(), false, "follow_party: minimum personal-space radius from allied followers and the leader (default 0.75)."),
                new("to", new ListKind(new ObjectKind(
                [
                    new("state", new TextKind(), true, "The state it moves to."),
                    new("when", new ExpressionKind(ExprType.Boolean, Reads), false, $"The guard: whether it may move now (default true). Reads {WhatItKnows}."),
                    new("score", new ExpressionKind(ExprType.Number, Reads), false, "How strongly it prefers this transition when its guard holds (default 0): the highest wins."),
                ])), false, "Where it may go from here, in order; it stays when no guard holds."),
            ])), true, "Its states by name."),
        ],
        """{ "type": "tactical_behavior", "id": "sentry", "name": "Sentry", "sight": 4, "start": "patrol", "states": { "patrol": { "do": "patrol", "to": [ { "state": "alert", "when": "behavior.foes_seen > 0" } ] }, "alert": { "do": "alert", "to": [ { "state": "chase", "when": "behavior.state_ms >= 400" } ] }, "chase": { "do": "chase", "act": "howl", "to": [ { "state": "search", "when": "behavior.foes_seen == 0" } ] }, "search": { "do": "search", "to": [ { "state": "chase", "when": "behavior.foes_seen > 0" }, { "state": "patrol", "when": "behavior.state_ms >= 3000" } ] } } }""");

    /// <summary>The <c>behavior</c> field of a body in an area's tactics.</summary>
    public static Field PlacementBehavior { get; } = new("behavior", new ReferenceKind(Type.Name), false, "A tactical_behavior it runs on its own (see `tales schema tactical_behavior`); not for the party body.");

    public static void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Type);
        domain.ReadCheck(Type.Name, null, "tactical_behavior.states", CheckStates);
        domain.ReadCheck(TacticsTypes.Tactics.Name, null, "tactics.behavior", CheckPlacements);
        domain.Fact("behavior_state", "A body with a behavior moves from one of its states to another at at_ms: from, to, and the foe it is after.");
        domain.Fact("behaviors", "What each body with a behavior is doing and remembers: its state since when, its target, and where and when it last saw a foe (the behaviors command).");
        domain.HookPoint(TacticsHooks.BehaviorGuard);
        domain.HookPoint(TacticsHooks.BehaviorScore);
        domain.Hook(TacticsHooks.BehaviorGuard, "tactics.behavior_guard.data", "The transition's when.", (_, query) => new BehaviorGuardAnswer(query.ByData));
        domain.Hook(TacticsHooks.BehaviorScore, "tactics.behavior_score.data", "The transition's score.", (_, query) => new BehaviorScoreAnswer(query.ByData));
        domain.Command(new TacticsCommands.BehaviorsCommand());
    }

    private static void CheckStates(IDefinition behavior, Action<string, string> report)
    {
        JsonElement states = behavior.Json.GetProperty("states");
        HashSet<string> names = states.EnumerateObject().Select(state => state.Name).ToHashSet(StringComparer.Ordinal);
        string start = behavior.Json.GetProperty("start").GetString()!;
        if (!names.Contains(start))
        {
            report("$.start", $"start names a state; this behavior's states are {string.Join(", ", names.Order(StringComparer.Ordinal))}.");
        }

        foreach ((string field, int min) in new[] { ("think_ms", 1), ("sight", 1), ("hearing", 0) })
        {
            if (behavior.Json.TryGetProperty(field, out JsonElement value) && value.GetInt32() < min)
            {
                report($"$.{field}", $"{field} is at least {min}.");
            }
        }

        if (behavior.Json.TryGetProperty("leash", out JsonElement topLeash) && topLeash.GetDouble() <= 0)
        {
            report("$.leash", "leash must be greater than 0.");
        }

        if (behavior.Json.TryGetProperty("parameters", out JsonElement parameters))
        {
            foreach (JsonProperty parameter in parameters.EnumerateObject().Where(parameter => Values.Contains(parameter.Name)))
            {
                report($"$.parameters.{parameter.Name}", $"behavior.{parameter.Name} is what the body knows as it thinks; call the parameter something else.");
            }
        }

        foreach (JsonProperty state in states.EnumerateObject())
        {
            string path = $"$.states.{state.Name}";
            string kind = state.Value.GetProperty("do").GetString()!;
            foreach ((string field, string[] kinds) in new[]
            {
                ("act", new[] { "chase", "retreat", "hold_range", "follow_party" }),
                ("min", ["hold_range"]),
                ("max", ["hold_range"]),
                ("distance", ["retreat", "wander"]),
                ("radius", ["wander"]),
                ("leash", ["chase", "hold_range", "search"]),
                ("pause_min_ms", ["wander", "patrol"]),
                ("pause_max_ms", ["wander", "patrol"]),
                ("speed_scale", ["wander", "patrol", "chase", "search", "retreat", "hold_range", "return_home", "follow_party"]),
                ("slot_offset", ["follow_party"]),
                ("follow_min", ["follow_party"]),
                ("catchup_dist", ["follow_party"]),
                ("max_leash", ["follow_party"]),
                ("separation", ["follow_party"]),
            })
            {
                if (state.Value.TryGetProperty(field, out _) && !kinds.Contains(kind))
                {
                    report($"{path}.{field}", $"{field} is for a state that does {string.Join(" or ", kinds)}, not {kind}.");
                }
            }

            foreach (string field in new[] { "min", "max", "distance", "pause_min_ms", "pause_max_ms" })
            {
                if (state.Value.TryGetProperty(field, out JsonElement value) && value.GetInt32() < 0)
                {
                    report($"{path}.{field}", $"{field} must be 0 or more.");
                }
            }

            foreach (string field in new[] { "radius", "follow_min", "catchup_dist", "max_leash", "separation" })
            {
                if (state.Value.TryGetProperty(field, out JsonElement numEl) && numEl.GetDouble() < 0)
                {
                    report($"{path}.{field}", $"{field} must be 0 or more.");
                }
            }

            if (state.Value.TryGetProperty("leash", out JsonElement stateLeash) && stateLeash.GetDouble() <= 0)
            {
                report($"{path}.leash", "leash must be greater than 0.");
            }

            if (state.Value.TryGetProperty("speed_scale", out JsonElement spdEl) && spdEl.GetDouble() <= 0)
            {
                report($"{path}.speed_scale", "speed_scale must be greater than 0.");
            }

            if (state.Value.TryGetProperty("pause_min_ms", out JsonElement pMinEl)
                && state.Value.TryGetProperty("pause_max_ms", out JsonElement pMaxEl)
                && pMaxEl.GetInt32() < pMinEl.GetInt32())
            {
                report($"{path}.pause_max_ms", $"pause_max_ms ({pMaxEl.GetInt32()}) must be at least pause_min_ms ({pMinEl.GetInt32()}).");
            }

            if (kind == "hold_range" && state.Value.TryGetProperty("max", out JsonElement maxEl))
            {
                // Against the min it will hold, authored or the default.
                int min = state.Value.TryGetProperty("min", out JsonElement minEl) ? minEl.GetInt32() : DefaultMin;
                if (maxEl.GetInt32() < min)
                {
                    report($"{path}.max", $"max is at least min ({min}{(minEl.ValueKind == JsonValueKind.Undefined ? ", the default" : "")}).");
                }
            }

            if (!state.Value.TryGetProperty("to", out JsonElement to))
            {
                continue;
            }

            int index = 0;
            foreach (JsonElement transition in to.EnumerateArray())
            {
                string target = transition.GetProperty("state").GetString()!;
                if (!names.Contains(target))
                {
                    report($"{path}.to[{index}].state", $"'{target}' isn't one of this behavior's states ({string.Join(", ", names.Order(StringComparer.Ordinal))}).");
                }

                index++;
            }
        }
    }

    private static void CheckPlacements(IDefinition tactics, Action<string, string> report)
    {
        int index = 0;
        foreach (JsonElement entry in tactics.Json.GetProperty("bodies").EnumerateArray())
        {
            if (entry.GetProperty("id").GetString() is string id && id.StartsWith(TacticsArea.CompanionBodyPrefix, StringComparison.Ordinal))
            {
                report($"$.bodies[{index}].id", $"'{id}' starts with '{TacticsArea.CompanionBodyPrefix}', which is kept for the party's own bodies. Give it another ID.");
            }

            if (entry.TryGetProperty("behavior", out _) && entry.TryGetProperty("party", out JsonElement party) && party.ValueKind == JsonValueKind.True)
            {
                report($"$.bodies[{index}].behavior", "The party body moves as the player orders; only other bodies take a behavior.");
            }

            index++;
        }
    }
}

/// <summary>A tactical_behavior, read.</summary>
internal sealed record TacticalBehavior(Definition Definition, int ThinkMs, int Sight, int Hearing, bool Around, string Start, IReadOnlyDictionary<string, BehaviorState> States, IReadOnlyDictionary<string, decimal> Parameters, double? Leash = null)
{
    private static readonly ConditionalWeakTable<IDefinitionLookup, ConcurrentDictionary<IDefinition, TacticalBehavior>> Cache = [];

    public static TacticalBehavior Of(IDefinitionLookup definitions, IDefinition behavior)
    {
        ConcurrentDictionary<IDefinition, TacticalBehavior> byDef = Cache.GetValue(definitions, static _ => new());
        return byDef.GetOrAdd(behavior, static (def, lookup) => Read(lookup, def), definitions);
    }

    private static TacticalBehavior Read(IDefinitionLookup definitions, IDefinition behavior)
    {
        JsonElement json = behavior.Json;
        Dictionary<string, BehaviorState> states = new(StringComparer.Ordinal);
        foreach (JsonProperty state in json.GetProperty("states").EnumerateObject())
        {
            string kind = state.Value.GetProperty("do").GetString()!;
            int min = state.Value.TryGetProperty("min", out JsonElement minEl) ? minEl.GetInt32() : TacticsBehaviors.DefaultMin;
            List<BehaviorTransition> to = [];
            if (state.Value.TryGetProperty("to", out JsonElement toEl))
            {
                int index = 0;
                foreach (JsonElement transition in toEl.EnumerateArray())
                {
                    to.Add(new BehaviorTransition(index, transition.GetProperty("state").GetString()!, transition.TryGetProperty("when", out _), transition.TryGetProperty("score", out _)));
                    index++;
                }
            }

            double radius = state.Value.TryGetProperty("radius", out JsonElement radVal)
                ? radVal.GetDouble()
                : state.Value.TryGetProperty("distance", out JsonElement distAsRad) && kind == "wander"
                    ? distAsRad.GetDouble()
                    : 8.0;
            int defaultPauseMin = kind == "wander" ? 1200 : 0;
            int defaultPauseMax = kind == "wander" ? 3500 : 0;
            int pauseMinMs = state.Value.TryGetProperty("pause_min_ms", out JsonElement pMinVal) ? pMinVal.GetInt32() : defaultPauseMin;
            int pauseMaxMs = state.Value.TryGetProperty("pause_max_ms", out JsonElement pMaxVal) ? Math.Max(pauseMinMs, pMaxVal.GetInt32()) : Math.Max(pauseMinMs, defaultPauseMax);
            double defaultSpeedScale = kind == "wander" ? 0.6 : kind == "patrol" ? 0.75 : 1.0;
            double speedScale = state.Value.TryGetProperty("speed_scale", out JsonElement spdVal) ? spdVal.GetDouble() : defaultSpeedScale;
            double? stateLeash = state.Value.TryGetProperty("leash", out JsonElement leashVal) ? leashVal.GetDouble() : null;
            (double Lateral, double Back)? slotOffset = state.Value.TryGetProperty("slot_offset", out JsonElement slotEl)
                && slotEl.ValueKind == JsonValueKind.Array
                && slotEl.GetArrayLength() == 2
                ? (slotEl[0].GetDouble(), slotEl[1].GetDouble())
                : null;
            double followMin = state.Value.TryGetProperty("follow_min", out JsonElement fmVal) ? fmVal.GetDouble() : 0.6;
            double catchupDist = state.Value.TryGetProperty("catchup_dist", out JsonElement cdVal) ? cdVal.GetDouble() : 3.5;
            double maxLeash = state.Value.TryGetProperty("max_leash", out JsonElement mlVal) ? mlVal.GetDouble() : 14.0;
            double separation = state.Value.TryGetProperty("separation", out JsonElement sepVal) ? sepVal.GetDouble() : 0.75;

            states[state.Name] = new BehaviorState(
                state.Name,
                kind,
                state.Value.TryGetProperty("act", out _) ? definitions.Reference(behavior, $"$.states.{state.Name}.act").QualifiedId : null,
                min,
                state.Value.TryGetProperty("max", out JsonElement maxEl) ? maxEl.GetInt32() : min + 2,
                state.Value.TryGetProperty("distance", out JsonElement distance) ? distance.GetInt32() : 3,
                to,
                radius,
                pauseMinMs,
                pauseMaxMs,
                speedScale,
                stateLeash,
                slotOffset,
                followMin,
                catchupDist,
                maxLeash,
                separation);
        }

        double? topLeash = json.TryGetProperty("leash", out JsonElement topLeashVal) ? topLeashVal.GetDouble() : null;
        return new TacticalBehavior(
            (Definition)behavior,
            json.TryGetProperty("think_ms", out JsonElement think) ? think.GetInt32() : 200,
            json.TryGetProperty("sight", out JsonElement sight) ? sight.GetInt32() : 5,
            json.TryGetProperty("hearing", out JsonElement hearing) ? hearing.GetInt32() : 0,
            json.TryGetProperty("view", out JsonElement view) && view.GetString() == "around",
            json.GetProperty("start").GetString()!,
            states,
            json.TryGetProperty("parameters", out JsonElement parameters)
                ? parameters.EnumerateObject().ToDictionary(parameter => parameter.Name, parameter => parameter.Value.GetDecimal(), StringComparer.Ordinal)
                : new Dictionary<string, decimal>(StringComparer.Ordinal),
            topLeash);
    }
}

/// <summary>One state of a behavior: what it does (<paramref name="Do"/>) and where it may go.</summary>
internal sealed record BehaviorState(
    string Name,
    string Do,
    string? Act,
    int Min,
    int Max,
    int Distance,
    IReadOnlyList<BehaviorTransition> To,
    double Radius = 8.0,
    int PauseMinMs = 1200,
    int PauseMaxMs = 3500,
    double SpeedScale = 1.0,
    double? Leash = null,
    (double Lateral, double Back)? SlotOffset = null,
    double FollowMin = 0.6,
    double CatchupDist = 3.5,
    double MaxLeash = 14.0,
    double Separation = 0.75);

/// <summary>A transition, the <paramref name="Index"/>th of its state's to list.</summary>
internal sealed record BehaviorTransition(int Index, string State, bool HasWhen, bool HasScore);

/// <summary>
/// What a body with a behavior remembers, saved with the body: its state and since when,
/// when it next thinks, the foe it is after, and where and when it last saw one.
/// </summary>
public sealed class BehaviorMind
{
    public required string State { get; set; }

    public long SinceMs { get; set; }

    public long NextMs { get; set; }

    public string? Target { get; set; }

    public (int X, int Y)? Seen { get; set; }

    public long? SeenMs { get; set; }

    /// <summary>Whether its search reached where it last saw a foe; it then wanders until it sees one again.</summary>
    public bool Searched { get; set; }

    /// <summary>Whether a loud action from a non-allied body was heard since this body's last think.</summary>
    public bool Heard { get; set; }

    /// <summary>Game-clock millisecond when a loud action from a non-allied body was last heard, or null.</summary>
    public long? HeardMs { get; set; }

    /// <summary>Continuous wander destination (X, Y in Tales coordinates), or null when idle/choosing.</summary>
    public (double X, double Y)? WanderGoal { get; set; }

    /// <summary>Game-clock millisecond when the current wander pause ends or current stroll times out.</summary>
    public long WanderUntilMs { get; set; }

    /// <summary>True while pausing between continuous wander strolls or patrol stops.</summary>
    public bool WanderPaused { get; set; }

    /// <summary>Current continuous patrol waypoint index.</summary>
    public int WaypointIndex { get; set; }

    /// <summary>True after a leash break-off until the body returns home.</summary>
    public bool ReturningHome { get; set; }
}

/// <summary>The tactics section's part for behaviors: a body's mind, saved under "mind".</summary>
public sealed partial class TacticsSection
{
    private static void WriteMind(Utf8JsonWriter writer, TacticalBody body)
    {
        if (body.Mind is not BehaviorMind mind)
        {
            return;
        }

        writer.WriteStartObject("mind");
        writer.WriteString("state", mind.State);
        writer.WriteNumber("since_ms", mind.SinceMs);
        writer.WriteNumber("next_ms", mind.NextMs);
        if (mind.Target is string target)
        {
            writer.WriteString("target", target);
        }

        if (mind.Seen is (int x, int y))
        {
            WriteCell(writer, "seen", x, y);
            writer.WriteNumber("seen_ms", mind.SeenMs ?? 0);
        }

        if (mind.Searched)
        {
            writer.WriteBoolean("searched", true);
        }

        if (mind.Heard)
        {
            writer.WriteBoolean("heard", true);
        }

        if (mind.HeardMs is long heardMs)
        {
            writer.WriteNumber("heard_ms", heardMs);
        }

        if (mind.WanderGoal is (double wx, double wy))
        {
            writer.WriteStartArray("wander_goal");
            writer.WriteNumberValue(wx);
            writer.WriteNumberValue(wy);
            writer.WriteEndArray();
        }

        if (mind.WanderUntilMs > 0)
        {
            writer.WriteNumber("wander_until_ms", mind.WanderUntilMs);
        }

        if (mind.WanderPaused)
        {
            writer.WriteBoolean("wander_paused", true);
        }

        if (mind.WaypointIndex > 0)
        {
            writer.WriteNumber("waypoint_index", mind.WaypointIndex);
        }

        if (mind.ReturningHome)
        {
            writer.WriteBoolean("returning_home", true);
        }

        writer.WriteEndObject();
    }

    private static bool ReadMind(TacticalBody body, JsonElement json, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("mind", out JsonElement mind))
        {
            return true;
        }

        bool hasSeen = mind.TryGetProperty("seen", out _);
        int seenX = 0;
        int seenY = 0;
        long seenMs = 0;
        bool hasHeardMs = mind.TryGetProperty("heard_ms", out JsonElement heardEl);
        long heardMs = 0;
        if (mind.ValueKind != JsonValueKind.Object
            || !mind.TryGetProperty("state", out JsonElement state) || state.ValueKind != JsonValueKind.String
            || !mind.TryGetProperty("since_ms", out JsonElement since) || !since.TryGetInt64(out long sinceMs) || sinceMs < 0
            || !mind.TryGetProperty("next_ms", out JsonElement next) || !next.TryGetInt64(out long nextMs) || nextMs < 0
            || (mind.TryGetProperty("target", out JsonElement target) && target.ValueKind != JsonValueKind.String)
            || (hasSeen && (!TryCell(mind, "seen", out seenX, out seenY) || !mind.TryGetProperty("seen_ms", out JsonElement seenEl) || !seenEl.TryGetInt64(out seenMs) || seenMs < 0))
            || (hasHeardMs && (!heardEl.TryGetInt64(out heardMs) || heardMs < 0)))
        {
            context.Error($"{path}.mind", "A body's mind has its state, since_ms and next_ms (0 or more), and may have a target, seen [x, y] with seen_ms, searched, heard, and heard_ms.");
            return false;
        }

        (double X, double Y)? wanderGoal = null;
        if (mind.TryGetProperty("wander_goal", out JsonElement wgEl)
            && wgEl.ValueKind == JsonValueKind.Array
            && wgEl.GetArrayLength() == 2
            && wgEl[0].ValueKind == JsonValueKind.Number
            && wgEl[1].ValueKind == JsonValueKind.Number)
        {
            wanderGoal = (wgEl[0].GetDouble(), wgEl[1].GetDouble());
        }

        long wanderUntilMs = mind.TryGetProperty("wander_until_ms", out JsonElement wuEl) && wuEl.TryGetInt64(out long wu) && wu >= 0 ? wu : 0;
        bool wanderPaused = mind.TryGetProperty("wander_paused", out JsonElement wpEl) && wpEl.ValueKind == JsonValueKind.True;
        int waypointIndex = mind.TryGetProperty("waypoint_index", out JsonElement wiEl) && wiEl.TryGetInt32(out int wi) && wi >= 0 ? wi : 0;
        bool returningHome = mind.TryGetProperty("returning_home", out JsonElement rhEl) && rhEl.ValueKind == JsonValueKind.True;

        body.Mind = new BehaviorMind
        {
            State = state.GetString()!,
            SinceMs = sinceMs,
            NextMs = nextMs,
            Target = mind.TryGetProperty("target", out JsonElement targetEl) ? targetEl.GetString() : null,
            Seen = hasSeen ? (seenX, seenY) : null,
            SeenMs = hasSeen ? seenMs : null,
            Searched = mind.TryGetProperty("searched", out JsonElement searched) && searched.ValueKind == JsonValueKind.True,
            Heard = mind.TryGetProperty("heard", out JsonElement heard) && heard.ValueKind == JsonValueKind.True,
            HeardMs = hasHeardMs ? heardMs : null,
            WanderGoal = wanderGoal,
            WanderUntilMs = wanderUntilMs,
            WanderPaused = wanderPaused,
            WaypointIndex = waypointIndex,
            ReturningHome = returningHome,
        };
        return true;
    }

    /// <summary>Keeps a body's mind only while its placement runs a behavior that has the mind's state (or the built-in continuous companion follow behavior); otherwise it starts afresh.</summary>
    private static void KeepMind(TacticalBody body, BodyPlacement placement, bool continuous, string path, StateReadContext context)
    {
        if (body.Mind is not BehaviorMind mind)
        {
            return;
        }

        if (placement.Behavior is not IDefinition behavior)
        {
            if (continuous && placement.CompanionId is not null && string.Equals(mind.State, TacticalWorld.DefaultCompanionStateName, StringComparison.Ordinal))
            {
                return;
            }

            context.Dropped($"{path}.mind", $"'{body.Id}' no longer runs a behavior; what it remembered is left out.");
            body.Mind = null;
        }
        else if (!behavior.Json.GetProperty("states").TryGetProperty(mind.State, out _))
        {
            context.Dropped($"{path}.mind", $"'{behavior.QualifiedId}' has no state '{mind.State}' any more; '{body.Id}' starts its behavior afresh.");
            body.Mind = null;
        }
    }
}
