using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Conditions;

/// <summary>The single expiry clock an <see cref="ActiveCondition"/> counts against.</summary>
public enum ConditionExpiryKind
{
    /// <summary>Lasts until explicitly removed or replaced by a transition/slot.</summary>
    Permanent = 0,

    /// <summary>Absolute exploration step count at which the condition ends.</summary>
    Steps = 1,

    /// <summary>Absolute fictional campaign day at which the condition ends.</summary>
    Days = 2,

    /// <summary>Absolute campaign simulation clock time (<c>Clock.PresentMs</c>) at which the condition ends.</summary>
    GameMs = 3,

    /// <summary>Absolute unified systemic game time (<c>CurrentGameMs</c>) at which the condition ends (#12015).</summary>
    SystemicGameMs = 4,
}

/// <summary>
/// Discriminated single-unit expiry for an <see cref="ActiveCondition"/>.
/// Guarantees one clear answer to "when does this condition end?" per active instance.
/// </summary>
public readonly record struct ConditionExpiry(ConditionExpiryKind Kind, decimal DecimalValue, long LongValue)
{
    public static ConditionExpiry Permanent => new(ConditionExpiryKind.Permanent, 0m, 0L);

    public static ConditionExpiry Steps(long atStep) => new(ConditionExpiryKind.Steps, 0m, atStep);

    public static ConditionExpiry Days(decimal atDay) => new(ConditionExpiryKind.Days, atDay, 0L);

    public static ConditionExpiry GameMs(long atMs) => new(ConditionExpiryKind.GameMs, 0m, atMs);

    public static ConditionExpiry SystemicGameMs(long atMs) => new(ConditionExpiryKind.SystemicGameMs, 0m, atMs);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPermanent => Kind == ConditionExpiryKind.Permanent;
}

/// <summary>
/// One active condition instance held by a creature, world object, item copy, area actor, or tile.
/// Carries its bound numeric values, single-unit expiry, and optional periodic emission tick time.
/// </summary>
public sealed class ActiveCondition : IEquatable<ActiveCondition>
{
    public ActiveCondition(
        Definition condition,
        ConditionExpiry expiry = default,
        IReadOnlyDictionary<string, decimal>? values = null,
        long? nextEmitGameMs = null)
    {
        Condition = condition;
        Expiry = expiry;
        NextEmitGameMs = nextEmitGameMs;
        Values = values is null || values.Count == 0
            ? new Dictionary<string, decimal>(StringComparer.Ordinal)
            : new Dictionary<string, decimal>(values, StringComparer.Ordinal);
    }

    public Definition Condition { get; }

    /// <summary>Optional exclusive slot declared on the condition definition (for example <c>"thermal"</c>).</summary>
    public string? Slot => ConditionSlotOf(Condition);

    /// <summary>Explicit numeric values bound on apply or accumulated by stimuli.</summary>
    public Dictionary<string, decimal> Values { get; }

    /// <summary>The single expiry rule for this instance.</summary>
    public ConditionExpiry Expiry { get; set; }

    /// <summary>Next campaign <c>GameMs</c> when this condition's periodic emission fires, or null when it does not emit.</summary>
    public long? NextEmitGameMs { get; set; }

    /// <summary>
    /// In a turn-based fight, how many of the holder's own turns are left of a condition given in rounds. While
    /// it is set those turns end the condition and <see cref="Expiry"/>, its timer on the clock, waits. Only the
    /// fight sets it, and it is gone when the fight ends.
    /// </summary>
    public decimal? TurnsLeft { get; set; }

    /// <summary>
    /// Outside a turn-based fight, the calendar time at which a condition with <c>"outside_combat": "continue"</c>
    /// next runs its turn effects; null while the holder is in a fight, whose turns run them.
    /// </summary>
    public long? NextTurnMs { get; set; }

    /// <summary>Whether <paramref name="condition"/>'s turn effects go on outside a turn-based fight.</summary>
    public static bool ContinuesOutsideFights(Definition condition) => OutsideCombat(condition) == "continue";

    /// <summary>What <paramref name="condition"/> says happens to it outside a turn-based fight: <c>end</c>, <c>continue</c> or null.</summary>
    public static string? OutsideCombat(Definition condition) =>
        condition.Json.TryGetProperty("outside_combat", out JsonElement outside) ? outside.GetString() : null;

    public ActiveCondition Copy() => new(Condition, Expiry, Values, NextEmitGameMs) { TurnsLeft = TurnsLeft, NextTurnMs = NextTurnMs };

    public bool Equals(ActiveCondition? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || Condition != other.Condition
            || Expiry != other.Expiry
            || NextEmitGameMs != other.NextEmitGameMs
            || TurnsLeft != other.TurnsLeft
            || NextTurnMs != other.NextTurnMs
            || Values.Count != other.Values.Count)
        {
            return false;
        }

        foreach ((string key, decimal value) in Values)
        {
            if (!other.Values.TryGetValue(key, out decimal otherValue) || otherValue != value)
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is ActiveCondition other && Equals(other);

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Condition);
        hash.Add(Expiry);
        hash.Add(NextEmitGameMs);
        hash.Add(TurnsLeft);
        hash.Add(NextTurnMs);
        foreach ((string key, decimal value) in Values.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            hash.Add(key, StringComparer.Ordinal);
            hash.Add(value);
        }

        return hash.ToHashCode();
    }

    /// <summary>Returns the optional exclusive <c>slot</c> declared on a condition definition.</summary>
    public static string? ConditionSlotOf(Definition condition) =>
        condition.Json.TryGetProperty("slot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String
            ? slotEl.GetString()
            : null;
}

/// <summary>
/// Single-owner collection of <see cref="ActiveCondition"/> instances on any holder
/// (creature, world object, item copy, area actor, or tile). Enforces one entry per
/// condition definition, exclusive <c>slot</c> replacement, and one expiry unit per entry.
/// </summary>
public sealed class ConditionSet
{
    private readonly List<ActiveCondition> _entries = [];

    public IReadOnlyList<ActiveCondition> Entries => _entries;

    public int Count => _entries.Count;

    /// <summary>Active condition definitions in hold order.</summary>
    public IReadOnlyList<Definition> Definitions => _entries.Count == 0
        ? Array.Empty<Definition>()
        : _entries.Select(e => e.Condition).ToList();

    public bool Contains(Definition condition) => Find(condition) is not null;

    public ActiveCondition? Find(Definition condition)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Condition == condition)
            {
                return _entries[i];
            }
        }

        return null;
    }

    public ActiveCondition? FindInSlot(string slot)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Slot, slot, StringComparison.Ordinal))
            {
                return _entries[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Applies <paramref name="condition"/> (updating it in place if already held, or appending it
    /// while removing any other condition occupying the same exclusive <c>slot</c>).
    /// Returns any other condition(s) evicted by exclusive slot replacement.
    /// </summary>
    public List<ActiveCondition> Apply(
        Definition condition,
        ConditionExpiry? expiry = null,
        IReadOnlyDictionary<string, decimal>? values = null,
        long? nextEmitGameMs = null,
        bool replaceValues = false,
        bool replaceExpiry = false)
    {
        List<ActiveCondition> evicted = [];
        string? slot = ActiveCondition.ConditionSlotOf(condition);
        if (slot is not null)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Condition != condition
                    && string.Equals(_entries[i].Slot, slot, StringComparison.Ordinal))
                {
                    evicted.Add(_entries[i]);
                    _entries.RemoveAt(i);
                }
            }
        }

        ActiveCondition? existing = Find(condition);
        if (existing is null)
        {
            existing = new ActiveCondition(condition, expiry ?? ConditionExpiry.Permanent, values, nextEmitGameMs);
            _entries.Add(existing);
            return evicted;
        }

        if (replaceExpiry || expiry is not null)
        {
            existing.Expiry = expiry ?? ConditionExpiry.Permanent;
            existing.TurnsLeft = null;
        }

        if (replaceValues)
        {
            existing.Values.Clear();
            if (values is not null)
            {
                foreach ((string key, decimal val) in values)
                {
                    existing.Values[key] = val;
                }
            }
        }
        else if (values is not null)
        {
            foreach ((string key, decimal val) in values)
            {
                existing.Values[key] = val;
            }
        }

        if (nextEmitGameMs is not null)
        {
            existing.NextEmitGameMs = nextEmitGameMs;
        }

        return evicted;
    }

    /// <summary>Clears any expiry on <paramref name="condition"/>, leaving it permanent if held.</summary>
    public void ClearExpiry(Definition condition)
    {
        if (Find(condition) is ActiveCondition existing)
        {
            existing.Expiry = ConditionExpiry.Permanent;
            existing.TurnsLeft = null;
        }
    }

    /// <summary>Removes <paramref name="condition"/> and all its timers and values.</summary>
    public bool Remove(Definition condition)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Condition == condition)
            {
                _entries.RemoveAt(i);
                return true;
            }
        }

        return false;
    }

    public void Clear() => _entries.Clear();

    public void CopyInto(ConditionSet into)
    {
        into._entries.Clear();
        for (int i = 0; i < _entries.Count; i++)
        {
            into._entries.Add(_entries[i].Copy());
        }
    }

    public ConditionSet Copy()
    {
        ConditionSet copy = new();
        CopyInto(copy);
        return copy;
    }

    public bool TryGetExpirySteps(Definition condition, out long steps)
    {
        if (Find(condition) is ActiveCondition entry && entry.Expiry.Kind == ConditionExpiryKind.Steps)
        {
            steps = entry.Expiry.LongValue;
            return true;
        }

        steps = 0L;
        return false;
    }

    public bool TryGetExpiryDays(Definition condition, out decimal days)
    {
        if (Find(condition) is ActiveCondition entry && entry.Expiry.Kind == ConditionExpiryKind.Days)
        {
            days = entry.Expiry.DecimalValue;
            return true;
        }

        days = 0m;
        return false;
    }

    public bool TryGetExpiryMs(Definition condition, out long ms)
    {
        if (Find(condition) is ActiveCondition entry
            && entry.Expiry.Kind is ConditionExpiryKind.GameMs or ConditionExpiryKind.SystemicGameMs)
        {
            ms = entry.Expiry.LongValue;
            return true;
        }

        ms = 0L;
        return false;
    }

    public bool TryGetValues(Definition condition, out IReadOnlyDictionary<string, decimal> values)
    {
        if (Find(condition) is ActiveCondition entry && entry.Values.Count > 0)
        {
            values = entry.Values;
            return true;
        }

        values = EmptyValues;
        return false;
    }

    private static readonly IReadOnlyDictionary<string, decimal> EmptyValues = new Dictionary<string, decimal>(StringComparer.Ordinal);

    /// <summary>The earliest simulation-clock expiry in this set, subject to an optional ownership filter.</summary>
    public long? NextExpiryMs(Func<ActiveCondition, bool>? predicate = null)
    {
        long? earliest = null;
        foreach (ActiveCondition entry in _entries)
        {
            if (entry.Expiry.Kind == ConditionExpiryKind.GameMs && (predicate is null || predicate(entry)))
            {
                earliest = earliest is null ? entry.Expiry.LongValue : Math.Min(earliest.Value, entry.Expiry.LongValue);
            }
        }

        return earliest;
    }

    /// <summary>Ends every condition whose GameMs timer is at or before <paramref name="nowMs"/> (optionally filtered by <paramref name="predicate"/>) and returns them.</summary>
    public List<Definition> ExpireAtMs(long nowMs, Func<ActiveCondition, bool>? predicate = null)
    {
        List<Definition> ended = [];
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            ActiveCondition entry = _entries[i];
            if (entry.Expiry.Kind == ConditionExpiryKind.GameMs
                && entry.Expiry.LongValue <= nowMs
                && (predicate is null || predicate(entry)))
            {
                ended.Add(entry.Condition);
                _entries.RemoveAt(i);
            }
        }

        ended.Reverse();
        return ended;
    }

    /// <summary>Ends every condition whose step timer is at or before <paramref name="elapsedSteps"/> and returns them.</summary>
    public List<Definition> ExpireAtSteps(long elapsedSteps)
    {
        List<Definition> ended = [];
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Expiry.Kind == ConditionExpiryKind.Steps && _entries[i].Expiry.LongValue <= elapsedSteps)
            {
                ended.Add(_entries[i].Condition);
                _entries.RemoveAt(i);
            }
        }

        ended.Reverse();
        return ended;
    }

    /// <summary>Ends every condition whose day timer is at or before <paramref name="elapsedDays"/> and returns them.</summary>
    public List<Definition> ExpireAtDays(decimal elapsedDays, CalendarConfig calendar)
    {
        // Whole calendar milliseconds, as the clock's deadline counts them: fractions of a day don't add up exactly.
        long nowMs = calendar.DaysToGameMs(elapsedDays);
        List<Definition> ended = [];
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Expiry.Kind == ConditionExpiryKind.Days && calendar.DaysToGameMs(_entries[i].Expiry.DecimalValue) <= nowMs)
            {
                ended.Add(_entries[i].Condition);
                _entries.RemoveAt(i);
            }
        }

        ended.Reverse();
        return ended;
    }

    /// <summary>Writes the canonical save fields for this condition set.</summary>
    public void WriteFields(Utf8JsonWriter writer, bool omitWhenEmpty = false)
    {
        if (omitWhenEmpty && _entries.Count == 0)
        {
            return;
        }

        writer.WriteStartArray("conditions");
        foreach (ActiveCondition entry in _entries)
        {
            writer.WriteStringValue(entry.Condition.QualifiedId);
        }

        writer.WriteEndArray();

        WriteExpiryMap(writer, "condition_expiry_days", ConditionExpiryKind.Days, (name, e) => writer.WriteNumber(name, e.Expiry.DecimalValue));
        WriteExpiryMap(writer, "condition_expiry_steps", ConditionExpiryKind.Steps, (name, e) => writer.WriteNumber(name, e.Expiry.LongValue));

        List<ActiveCondition> withValues = _entries.Where(e => e.Values.Count > 0)
            .OrderBy(e => e.Condition.QualifiedId, StringComparer.Ordinal)
            .ToList();
        if (withValues.Count > 0)
        {
            writer.WriteStartObject("condition_values");
            foreach (ActiveCondition entry in withValues)
            {
                writer.WriteStartObject(entry.Condition.QualifiedId);
                foreach ((string key, decimal value) in entry.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WriteNumber(key, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        WriteExpiryMap(writer, "condition_expiry_ms", ConditionExpiryKind.GameMs, (name, e) => writer.WriteNumber(name, e.Expiry.LongValue));
        WriteExpiryMap(writer, "condition_expiry_game_ms", ConditionExpiryKind.SystemicGameMs, (name, e) => writer.WriteNumber(name, e.Expiry.LongValue));

        WriteTimes(writer, "condition_next_emit_ms", entry => entry.NextEmitGameMs);
        WriteTimes(writer, "condition_next_turn_ms", entry => entry.NextTurnMs);
    }

    private void WriteTimes(Utf8JsonWriter writer, string name, Func<ActiveCondition, long?> time)
    {
        List<ActiveCondition> timed = _entries.Where(entry => time(entry) is not null)
            .OrderBy(entry => entry.Condition.QualifiedId, StringComparer.Ordinal)
            .ToList();
        if (timed.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach (ActiveCondition entry in timed)
        {
            writer.WriteNumber(entry.Condition.QualifiedId, time(entry)!.Value);
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads the canonical condition save fields written by <see cref="WriteFields"/>.</summary>
    public void ReadFields(
        JsonElement json,
        string at,
        RuleSet rules,
        Action<string, string> error,
        Action<string, string> missing)
    {
        Clear();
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
                if (entry.ValueKind != JsonValueKind.String)
                {
                    error(path, "Expected a condition ID.");
                    continue;
                }

                if (rules.Find(DefinitionTypes.Condition, entry.GetString()!, out string? problem) is Definition condition)
                {
                    Apply(condition);
                }
                else
                {
                    missing(path, problem!);
                }
            }
        }

        ReadHeld(json, at, "condition_values", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                error(path, "condition_values entries must be objects mapping value names to numbers.");
                return;
            }

            entry.Values.Clear();
            foreach (JsonProperty prop in value.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Number)
                {
                    error($"{path}.{prop.Name}", "condition_values values must be numbers.");
                    continue;
                }

                entry.Values[prop.Name] = prop.Value.GetDecimal();
            }
        });

        ReadHeld(json, at, "condition_expiry_steps", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long steps) || steps < 0)
            {
                error(path, "condition_expiry_steps values must be nonnegative whole numbers: the step count at which the condition ends.");
                return;
            }

            SetUniqueExpiry(entry, ConditionExpiry.Steps(steps), path, error);
        });

        ReadHeld(json, at, "condition_expiry_days", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || value.GetDecimal() < 0)
            {
                error(path, "condition_expiry_days values must be nonnegative numbers: the campaign day on which the condition ends.");
                return;
            }

            SetUniqueExpiry(entry, ConditionExpiry.Days(value.GetDecimal()), path, error);
        });

        ReadHeld(json, at, "condition_expiry_ms", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long ms) || ms < 0)
            {
                error(path, "condition_expiry_ms values must be nonnegative whole numbers: the clock time, in milliseconds, at which the condition ends.");
                return;
            }

            SetUniqueExpiry(entry, ConditionExpiry.GameMs(ms), path, error);
        });

        ReadHeld(json, at, "condition_expiry_game_ms", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long ms) || ms < 0)
            {
                error(path, "condition_expiry_game_ms values must be nonnegative whole numbers: the unified game time, in milliseconds, at which the systemic condition ends.");
                return;
            }

            SetUniqueExpiry(entry, ConditionExpiry.SystemicGameMs(ms), path, error);
        });

        ReadHeld(json, at, "condition_next_emit_ms", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long ms) || ms < 0)
            {
                error(path, "condition_next_emit_ms values must be nonnegative whole numbers: the next clock time, in milliseconds, at which the condition emits.");
                return;
            }

            entry.NextEmitGameMs = ms;
        });

        ReadHeld(json, at, "condition_next_turn_ms", rules, error, missing, (entry, value, path) =>
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long ms) || ms < 0)
            {
                error(path, "condition_next_turn_ms values must be nonnegative whole numbers: the game time, in milliseconds, at which the condition's turn effects next run outside a fight.");
                return;
            }

            entry.NextTurnMs = ms;
        });
    }

    /// <summary>The JSON fields <see cref="WriteFields"/> writes.</summary>
    public static IReadOnlyList<string> JsonFields { get; } =
    [
        "conditions", "condition_values", "condition_expiry_steps",
        "condition_expiry_days", "condition_expiry_ms", "condition_expiry_game_ms", "condition_next_emit_ms",
        "condition_next_turn_ms",
    ];

    private static void SetUniqueExpiry(ActiveCondition entry, ConditionExpiry expiry, string path, Action<string, string> error)
    {
        if (!entry.Expiry.IsPermanent && entry.Expiry.Kind != expiry.Kind)
        {
            error(path, $"{entry.Condition.QualifiedId} already has a {entry.Expiry.Kind} expiry; a condition instance carries at most one expiry unit.");
            return;
        }

        entry.Expiry = expiry;
    }

    private void WriteExpiryMap(Utf8JsonWriter writer, string name, ConditionExpiryKind kind, Action<string, ActiveCondition> write)
    {
        List<ActiveCondition> matching = _entries.Where(e => e.Expiry.Kind == kind)
            .OrderBy(e => e.Condition.QualifiedId, StringComparer.Ordinal)
            .ToList();
        if (matching.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach (ActiveCondition entry in matching)
        {
            write(entry.Condition.QualifiedId, entry);
        }

        writer.WriteEndObject();
    }

    private void ReadHeld(
        JsonElement json,
        string at,
        string name,
        RuleSet rules,
        Action<string, string> error,
        Action<string, string> missing,
        Action<ActiveCondition, JsonElement, string> read)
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

        foreach (JsonProperty prop in map.EnumerateObject())
        {
            string path = $"{at}.{name}.{prop.Name}";
            if (rules.Find(DefinitionTypes.Condition, prop.Name, out string? problem) is not Definition condition)
            {
                missing(path, problem!);
            }
            else if (Find(condition) is not ActiveCondition entry)
            {
                error(path, $"{condition.QualifiedId} is in {name} but not in conditions.");
            }
            else
            {
                read(entry, prop.Value, path);
            }
        }
    }
}
