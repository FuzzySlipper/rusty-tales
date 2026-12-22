using System.Text.Json;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Combat;

/// <summary>One named per-character/combatant resource pool (current and maximum, e.g. per-realm spell points).</summary>
public sealed class ResourcePoolValue
{
    public decimal Current { get; set; }

    public decimal Max { get; set; }
}

/// <summary>
/// What a creature carries from one fight into the next and through saves: its
/// tracks, named resource pools, active conditions (with their bound values,
/// single-unit expiry, slot, and periodic emission tick) and the casts it has
/// left, and whether it is dead. Whether it is down is read live from its tracks (<see cref="DefeatedRule"/>).
/// Each <see cref="Characters.Character"/> keeps one. The tactics domain acts on it
/// directly; a fight's own turn state (budgets, the action timeline) is not here.
/// </summary>
public sealed class DurableCombatantState
{
    /// <summary>Track values by track ID.</summary>
    public Dictionary<string, TrackValue> Tracks { get; } = [];

    /// <summary>Named dynamic per-character/combatant resource pools (e.g. per-realm mana pools), keyed by pool ID.</summary>
    public SortedDictionary<string, ResourcePoolValue> Pools { get; } = new(StringComparer.Ordinal);

    /// <summary>Single source of truth for all active conditions, their values, slots, and timers.</summary>
    public ConditionSet ActiveConditions { get; } = new();

    /// <summary>Read-only view of active condition definitions in hold order.</summary>
    public IReadOnlyList<Definition> Conditions => ActiveConditions.Definitions;

    /// <summary>Dead: down whatever its tracks say, and past healing, until something revives it.</summary>
    public bool Dead { get; set; }

    /// <summary>What <c>character.down</c> and <c>character.died</c> have already been raised for since it last stood.</summary>
    internal Fall FallRaised { get; set; }

    /// <summary>Whether beating this character has been paid for since it last stood: its xp given and its loot rolled.</summary>
    internal bool SpoilsPaid { get; set; }

    /// <summary>Casts left of the spells it has a number of times a day.</summary>
    public Dictionary<Definition, int> CastsLeft { get; } = [];

    /// <summary>A separate copy, for a fight that changes it only when it ends.</summary>
    public DurableCombatantState Copy()
    {
        DurableCombatantState copy = new();
        CopyInto(copy);
        return copy;
    }

    /// <summary>Replaces <paramref name="into"/>'s contents with this state's.</summary>
    public void CopyInto(DurableCombatantState into)
    {
        into.Tracks.Clear();
        foreach ((string id, TrackValue value) in Tracks)
        {
            into.Tracks[id] = new TrackValue { Current = value.Current, Max = value.Max };
        }

        into.Pools.Clear();
        foreach ((string id, ResourcePoolValue pool) in Pools)
        {
            into.Pools[id] = new ResourcePoolValue { Current = pool.Current, Max = pool.Max };
        }

        into.Dead = Dead;
        into.FallRaised = FallRaised;
        into.SpoilsPaid = SpoilsPaid;
        ActiveConditions.CopyInto(into.ActiveConditions);
        Replace(into.CastsLeft, CastsLeft);
    }

    /// <summary>Ends the conditions whose clock-millisecond timer is at or before <paramref name="nowMs"/> (optionally filtered by <paramref name="predicate"/>), and returns them.</summary>
    public List<Definition> ExpireAt(long nowMs, Func<ActiveCondition, bool>? predicate = null) => ActiveConditions.ExpireAtMs(nowMs, predicate);

    /// <summary>Writes <c>"tracks": { id: { "current"?, "max"? } }</c>.</summary>
    public void WriteTracks(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("tracks");
        foreach ((string id, TrackValue value) in Tracks)
        {
            writer.WriteStartObject(id);
            if (value.Current is decimal current)
            {
                writer.WriteNumber("current", current);
            }

            if (value.Max is decimal max)
            {
                writer.WriteNumber("max", max);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        if (Pools.Count > 0)
        {
            writer.WriteStartObject("pools");
            foreach ((string id, ResourcePoolValue pool) in Pools)
            {
                writer.WriteStartObject(id);
                writer.WriteNumber("current", pool.Current);
                writer.WriteNumber("max", pool.Max);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// Writes <c>"conditions"</c> and, where it has them, <c>condition_values</c>,
    /// <c>condition_expiry_steps</c>,
    /// <c>condition_expiry_days</c>, <c>condition_expiry_ms</c>,
    /// <c>condition_next_emit_ms</c>, <c>condition_next_turn_ms</c>, <c>dead</c>, <c>fall_raised</c> and <c>casts_left</c>.
    /// </summary>
    public void WriteConditions(Utf8JsonWriter writer)
    {
        if (Dead)
        {
            writer.WriteBoolean("dead", true);
        }

        if (SpoilsPaid)
        {
            writer.WriteBoolean("spoils_paid", true);
        }

        if (FallRaised != (Dead ? Fall.Dead : Fall.None))
        {
            writer.WriteString("fall_raised", FallRaised.ToString().ToLowerInvariant());
        }

        ActiveConditions.WriteFields(writer);
        WriteMap(writer, "casts_left", CastsLeft, (name, value) => writer.WriteNumber(name, value));
    }

    /// <summary>The fields <see cref="WriteTracks"/> and <see cref="WriteConditions"/> write.</summary>
    public static IReadOnlyList<string> Fields { get; } =
    [
        "tracks", "pools", "conditions", "condition_values", "condition_expiry_steps",
        "condition_expiry_days", "condition_expiry_ms", "condition_expiry_game_ms", "condition_next_emit_ms", "condition_next_turn_ms", "condition_expiry_held_at", "condition_emit_held_at", "condition_turn_held_at", "dead", "fall_raised", "casts_left",
    ];

    /// <summary>
    /// Reads the fields <see cref="WriteTracks"/> and <see cref="WriteConditions"/>
    /// wrote in <paramref name="json"/>, an object at <paramref name="at"/>; every
    /// track of the module set must be there. Problems go to
    /// <paramref name="error"/>(JSON path, message). Given <paramref name="gone"/>,
    /// a track, condition or spell the modules no longer have is left out and
    /// reported there, and a track they have gained starts at its start value;
    /// otherwise both are errors.
    /// </summary>
    public static DurableCombatantState Read(JsonElement json, string at, RuleSet rules, Action<string, string> error, Action<string, string>? gone = null)
    {
        DurableCombatantState state = new();
        state.ReadTracks(json, at, rules, error, gone);
        state.ReadPools(json, at, error);
        state.ReadConditions(json, at, rules, error, gone ?? error);
        state.ReadFall(json, at, error);
        return state;
    }

    private void ReadFall(JsonElement json, string at, Action<string, string> error)
    {
        if (json.TryGetProperty("dead", out JsonElement dead))
        {
            if (dead.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error($"{at}.dead", "dead must be true or false.");
                return;
            }

            Dead = dead.GetBoolean();
        }

        SpoilsPaid = json.TryGetProperty("spoils_paid", out JsonElement paid) && paid.ValueKind == JsonValueKind.True;
        FallRaised = Dead ? Fall.Dead : Fall.None;
        if (json.TryGetProperty("fall_raised", out JsonElement raised))
        {
            switch (raised.ValueKind == JsonValueKind.String ? raised.GetString() : null)
            {
                case "none":
                    FallRaised = Fall.None;
                    break;
                case "down":
                    FallRaised = Fall.Down;
                    break;
                case "dead":
                    FallRaised = Fall.Dead;
                    break;
                default:
                    error($"{at}.fall_raised", "fall_raised must be \"none\", \"down\" or \"dead\".");
                    break;
            }
        }
    }

    private void ReadPools(JsonElement json, string at, Action<string, string> error)
    {
        if (!json.TryGetProperty("pools", out JsonElement pools))
        {
            return;
        }

        if (pools.ValueKind != JsonValueKind.Object)
        {
            error($"{at}.pools", "pools must be an object mapping pool IDs to { \"current\", \"max\" }.");
            return;
        }

        foreach (JsonProperty entry in pools.EnumerateObject())
        {
            string path = $"{at}.pools.{entry.Name}";
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                error(path, "A pool entry must be an object { \"current\", \"max\" }.");
                continue;
            }

            decimal current = 0m;
            decimal max = 0m;
            bool hasCurrent = false;
            bool hasMax = false;
            foreach (JsonProperty field in entry.Value.EnumerateObject())
            {
                if (field.Name is not ("current" or "max"))
                {
                    error($"{path}.{field.Name}", $"'{field.Name}' is not a pool field. Fields: current, max.");
                }
                else if (field.Value.ValueKind != JsonValueKind.Number)
                {
                    error($"{path}.{field.Name}", $"{field.Name} must be a number.");
                }
                else if (field.Name == "current")
                {
                    current = field.Value.GetDecimal();
                    hasCurrent = true;
                }
                else
                {
                    max = field.Value.GetDecimal();
                    hasMax = true;
                }
            }

            if (!hasMax && hasCurrent)
            {
                max = current;
            }
            else if (!hasCurrent && hasMax)
            {
                current = max;
            }

            Pools[entry.Name] = new ResourcePoolValue { Current = current, Max = max };
        }
    }

    private void ReadTracks(JsonElement json, string at, RuleSet rules, Action<string, string> error, Action<string, string>? gone)
    {
        if (!json.TryGetProperty("tracks", out JsonElement tracks) || tracks.ValueKind != JsonValueKind.Object)
        {
            error($"{at}.tracks", "Missing \"tracks\": { <track>: { \"current\", \"max\"? } } for each track of the module set.");
            return;
        }

        foreach (JsonProperty entry in tracks.EnumerateObject())
        {
            string path = $"{at}.tracks.{entry.Name}";
            if (!rules.Tracks.ContainsKey(entry.Name))
            {
                (gone ?? error)(path, $"'{entry.Name}' is not a track of this module set. Tracks: {string.Join(", ", rules.Tracks.Keys)}.");
                continue;
            }

            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                error(path, "A track entry must be an object { \"current\", \"max\"? }.");
                continue;
            }

            TrackValue value = new();
            foreach (JsonProperty field in entry.Value.EnumerateObject())
            {
                if (field.Name is not ("current" or "max"))
                {
                    error($"{path}.{field.Name}", $"'{field.Name}' is not a track field. Fields: current, max.");
                }
                else if (field.Value.ValueKind != JsonValueKind.Number)
                {
                    error($"{path}.{field.Name}", $"{field.Name} must be a number.");
                }
                else if (field.Name == "current")
                {
                    value.Current = field.Value.GetDecimal();
                }
                else
                {
                    value.Max = field.Value.GetDecimal();
                }
            }

            Tracks[entry.Name] = value;
        }

        foreach (string missing in rules.Tracks.Keys.Where(id => !Tracks.ContainsKey(id)))
        {
            if (gone is null)
            {
                error($"{at}.tracks", $"Missing track {missing}.");
            }
            else
            {
                gone($"{at}.tracks", $"No value is saved for track {missing}, which the modules have gained; it starts at its start value.");
            }
        }
    }

    private void ReadConditions(JsonElement json, string at, RuleSet rules, Action<string, string> error, Action<string, string> missing)
    {
        ActiveConditions.ReadFields(json, at, rules, error, missing);

        if (json.TryGetProperty("casts_left", out JsonElement casts))
        {
            if (casts.ValueKind != JsonValueKind.Object)
            {
                error($"{at}.casts_left", "casts_left must be an object mapping spell IDs to the casts left.");
            }
            else
            {
                foreach (JsonProperty entry in casts.EnumerateObject())
                {
                    string path = $"{at}.casts_left.{entry.Name}";
                    if (rules.Find(DefinitionTypes.Spell, entry.Name, out string? problem) is not Definition spell)
                    {
                        missing(path, problem!);
                    }
                    else if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out int left) || left < 0)
                    {
                        error(path, "casts_left values must be nonnegative whole numbers.");
                    }
                    else
                    {
                        CastsLeft[spell] = left;
                    }
                }
            }
        }
    }

    private static void WriteMap<T>(Utf8JsonWriter writer, string name, Dictionary<Definition, T> map, Action<string, T> write)
    {
        if (map.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((Definition key, T value) in map.OrderBy(entry => entry.Key.QualifiedId, StringComparer.Ordinal))
        {
            write(key.QualifiedId, value);
        }

        writer.WriteEndObject();
    }

    private static void Replace<T>(Dictionary<Definition, T> into, Dictionary<Definition, T> from)
    {
        into.Clear();
        foreach ((Definition key, T value) in from)
        {
            into[key] = value;
        }
    }
}
