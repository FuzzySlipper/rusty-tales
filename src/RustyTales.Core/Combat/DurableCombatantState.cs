using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Combat;

/// <summary>
/// What a creature carries from one fight into the next and through saves: its
/// tracks, conditions with the values they were applied with and when they end,
/// the casts it has left and, for a monster member, whether it fell (a party
/// member is out of the fight by <see cref="DefeatedRule"/>, read live from its
/// tracks, and stores no flag). A party member keeps one on its
/// <see cref="Characters.Character"/>, a tactics body's member on its
/// <see cref="Domains.Tactics.BodyMember"/>. The tactics domain acts on it
/// directly; a fight's own turn state (budgets, the action timeline) is not here.
/// </summary>
public sealed class DurableCombatantState
{
    /// <summary>Track values by track ID.</summary>
    public Dictionary<string, TrackValue> Tracks { get; } = [];

    public List<Definition> Conditions { get; } = [];

    /// <summary>Values a condition was applied with; a condition without an entry has its defaults.</summary>
    public Dictionary<Definition, Dictionary<string, decimal>> ConditionValues { get; } = [];

    /// <summary>Combat rounds left on a round-timed condition.</summary>
    public Dictionary<Definition, decimal> ConditionRounds { get; } = [];

    /// <summary>The exploration step count at which a step-timed condition ends.</summary>
    public Dictionary<Definition, long> ConditionExpirySteps { get; } = [];

    /// <summary>The fictional campaign day at which a day-timed condition ends.</summary>
    public Dictionary<Definition, decimal> ConditionExpiryDays { get; } = [];

    /// <summary>
    /// The campaign clock time, in whole milliseconds, at which a condition ends.
    /// The combatants domain's clock step ends it when the game clock reaches it.
    /// </summary>
    public Dictionary<Definition, long> ConditionExpiryMs { get; } = [];

    /// <summary>Casts left of the spells it has a number of times a day.</summary>
    public Dictionary<Definition, int> CastsLeft { get; } = [];

    /// <summary>A monster member's fall by the combat's defeated rule; never set for a party member (see <see cref="DefeatedRule"/>).</summary>
    public bool Defeated { get; set; }

    /// <summary>A separate copy, for a fight that changes it only when it ends.</summary>
    public DurableCombatantState Copy()
    {
        DurableCombatantState copy = new() { Defeated = Defeated };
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

        into.Conditions.Clear();
        into.Conditions.AddRange(Conditions);
        into.ConditionValues.Clear();
        foreach ((Definition condition, Dictionary<string, decimal> values) in ConditionValues)
        {
            into.ConditionValues[condition] = new Dictionary<string, decimal>(values, StringComparer.Ordinal);
        }

        Replace(into.ConditionRounds, ConditionRounds);
        Replace(into.ConditionExpirySteps, ConditionExpirySteps);
        Replace(into.ConditionExpiryDays, ConditionExpiryDays);
        Replace(into.ConditionExpiryMs, ConditionExpiryMs);
        Replace(into.CastsLeft, CastsLeft);
        into.Defeated = Defeated;
    }

    /// <summary>Ends the conditions whose clock-millisecond timer is at or before <paramref name="nowMs"/>, and returns them.</summary>
    public List<Definition> ExpireAt(long nowMs)
    {
        List<Definition> ended = ConditionExpiryMs.Where(entry => entry.Value <= nowMs).Select(entry => entry.Key).ToList();
        foreach (Definition condition in ended)
        {
            Conditions.Remove(condition);
        }

        if (ended.Count > 0)
        {
            DropLostConditions();
        }

        return ended;
    }

    /// <summary>Forgets the values and timers of conditions no longer held.</summary>
    public void DropLostConditions()
    {
        Drop(ConditionValues);
        Drop(ConditionRounds);
        Drop(ConditionExpirySteps);
        Drop(ConditionExpiryDays);
        Drop(ConditionExpiryMs);
    }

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
    }

    /// <summary>
    /// Writes <c>"conditions"</c> and, where it has them, <c>condition_values</c>,
    /// <c>condition_rounds</c>, <c>condition_expiry_steps</c>,
    /// <c>condition_expiry_days</c>, <c>condition_expiry_ms</c>,
    /// <c>casts_left</c> and <c>"defeated": true</c>.
    /// </summary>
    public void WriteConditions(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("conditions");
        foreach (Definition condition in Conditions)
        {
            writer.WriteStringValue(condition.QualifiedId);
        }

        writer.WriteEndArray();
        WriteMap(writer, "condition_expiry_days", ConditionExpiryDays, (name, value) => writer.WriteNumber(name, value));
        WriteMap(writer, "condition_expiry_steps", ConditionExpirySteps, (name, value) => writer.WriteNumber(name, value));
        WriteMap(writer, "condition_rounds", ConditionRounds, (name, value) => writer.WriteNumber(name, value));
        if (ConditionValues.Count > 0)
        {
            writer.WriteStartObject("condition_values");
            foreach ((Definition condition, Dictionary<string, decimal> values) in ConditionValues.OrderBy(entry => entry.Key.QualifiedId, StringComparer.Ordinal))
            {
                writer.WriteStartObject(condition.QualifiedId);
                foreach ((string key, decimal value) in values.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    writer.WriteNumber(key, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        WriteMap(writer, "condition_expiry_ms", ConditionExpiryMs, (name, value) => writer.WriteNumber(name, value));
        WriteMap(writer, "casts_left", CastsLeft, (name, value) => writer.WriteNumber(name, value));
        if (Defeated)
        {
            writer.WriteBoolean("defeated", true);
        }
    }

    /// <summary>The fields <see cref="WriteTracks"/> and <see cref="WriteConditions"/> write.</summary>
    public static IReadOnlyList<string> Fields { get; } =
    [
        "tracks", "conditions", "condition_values", "condition_rounds", "condition_expiry_steps",
        "condition_expiry_days", "condition_expiry_ms", "casts_left", "defeated",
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
        state.ReadConditions(json, at, rules, error, gone ?? error);
        return state;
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
                gone($"{at}.tracks", $"The save has no value for track {missing}, which the modules have gained; it starts at its start value.");
            }
        }
    }

    private void ReadConditions(JsonElement json, string at, RuleSet rules, Action<string, string> error, Action<string, string> missing)
    {
        if (!json.TryGetProperty("conditions", out JsonElement conditions))
        {
            // None held.
        }
        else if (conditions.ValueKind != JsonValueKind.Array)
        {
            error($"{at}.conditions", "conditions must be an array of the condition IDs held.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement entry in conditions.EnumerateArray())
            {
                string path = $"{at}.conditions[{index}]";
                index++;
                if (Find(rules, DefinitionTypes.Condition, entry, path, error, missing) is Definition condition)
                {
                    Conditions.Add(condition);
                }
            }
        }

        ReadHeld(json, at, "condition_values", rules, error, missing, (condition, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                error(path, "condition_values entries must be objects mapping value names to numbers.");
                return;
            }

            Dictionary<string, decimal> values = new(StringComparer.Ordinal);
            foreach (JsonProperty entry in value.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Number)
                {
                    error($"{path}.{entry.Name}", "condition_values values must be numbers.");
                    continue;
                }

                values[entry.Name] = entry.Value.GetDecimal();
            }

            ConditionValues[condition] = values;
        });
        ReadHeld(json, at, "condition_rounds", rules, error, missing, (condition, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || value.GetDecimal() <= 0)
            {
                error(path, "condition_rounds values must be positive numbers.");
                return;
            }

            ConditionRounds[condition] = value.GetDecimal();
        });
        ReadHeld(json, at, "condition_expiry_steps", rules, error, missing, (condition, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long steps) || steps < 0)
            {
                error(path, "condition_expiry_steps values must be nonnegative whole numbers: the step count at which the condition ends.");
                return;
            }

            ConditionExpirySteps[condition] = steps;
        });
        ReadHeld(json, at, "condition_expiry_days", rules, error, missing, (condition, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || value.GetDecimal() < 0)
            {
                error(path, "condition_expiry_days values must be nonnegative numbers: the campaign day on which the condition ends.");
                return;
            }

            ConditionExpiryDays[condition] = value.GetDecimal();
        });
        ReadHeld(json, at, "condition_expiry_ms", rules, error, missing, (condition, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long ms) || ms < 0)
            {
                error(path, "condition_expiry_ms values must be nonnegative whole numbers: the clock time, in milliseconds, at which the condition ends.");
                return;
            }

            ConditionExpiryMs[condition] = ms;
        });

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

        if (json.TryGetProperty("defeated", out JsonElement defeated))
        {
            if (defeated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error($"{at}.defeated", "defeated must be true or false.");
            }
            else
            {
                Defeated = defeated.GetBoolean();
            }
        }
    }

    /// <summary>Reads a map keyed by held conditions.</summary>
    private void ReadHeld(JsonElement json, string at, string name, RuleSet rules, Action<string, string> error, Action<string, string> missing, Action<Definition, JsonElement, string> read)
    {
        if (!json.TryGetProperty(name, out JsonElement map))
        {
            return;
        }

        if (map.ValueKind != JsonValueKind.Object)
        {
            error($"{at}.{name}", $"{name} must be an object keyed by held condition IDs.");
            return;
        }

        foreach (JsonProperty entry in map.EnumerateObject())
        {
            string path = $"{at}.{name}.{entry.Name}";
            if (rules.Find(DefinitionTypes.Condition, entry.Name, out string? problem) is not Definition condition)
            {
                missing(path, problem!);
            }
            else if (!Conditions.Contains(condition))
            {
                error(path, $"{condition.QualifiedId} is in {name} but not in conditions.");
            }
            else
            {
                read(condition, entry.Value, path);
            }
        }
    }

    private static Definition? Find(RuleSet rules, Kernel.Definitions.DefinitionType type, JsonElement value, string path, Action<string, string> error, Action<string, string> missing)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            error(path, $"Expected a {type.Name} ID.");
            return null;
        }

        Definition? found = rules.Find(type, value.GetString()!, out string? problem);
        if (found is null)
        {
            missing(path, problem!);
        }

        return found;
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

    private void Drop<T>(Dictionary<Definition, T> map)
    {
        foreach (Definition condition in map.Keys.Where(condition => !Conditions.Contains(condition)).ToList())
        {
            map.Remove(condition);
        }
    }
}
