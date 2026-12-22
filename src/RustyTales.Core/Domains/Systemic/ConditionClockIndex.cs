using RustyTales.Core.Conditions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>
/// Derived, non-persisted cross-area due-time index mapping each holder's conditions to
/// their earliest calendar and simulation deadlines, each ordered by time and place key.
/// Rebuilt on first tick after load and updated incrementally on every condition apply/remove/emit so
/// idle ticks are O(1) and clock jumps across areas drain in exact deterministic chronological order.
/// </summary>
public sealed class ConditionClockIndex
{
    private readonly SortedSet<DueEntry> _calendar = new(DueEntryComparer.Instance);
    private readonly SortedSet<DueEntry> _simulation = new(DueEntryComparer.Instance);
    private readonly Dictionary<string, (long? Calendar, long? Simulation)> _byPlace = new(StringComparer.Ordinal);
    private bool _built;

    public bool IsBuilt => _built;

    public int Count => _byPlace.Count;

    /// <summary>The earliest indexed calendar deadline, without removing it.</summary>
    public long? NextCalendarMs => _calendar.Count == 0 ? null : _calendar.Min.DueMs;

    /// <summary>The earliest indexed simulation-clock deadline, without removing it.</summary>
    public long? NextSimulationMs => _simulation.Count == 0 ? null : _simulation.Min.DueMs;

    public void MarkDirty()
    {
        _calendar.Clear();
        _simulation.Clear();
        _byPlace.Clear();
        _built = false;
    }

    public void MarkBuilt() => _built = true;

    /// <summary>How long a turn lasts outside fights, for conditions whose turn effects go on there; null in a ruleset with no combat.</summary>
    public long? TurnMs { get; set; }

    /// <summary>
    /// Gives each of a creature's conditions that continues outside fights the time its turn effects next run:
    /// a round from <paramref name="nowMs"/> for one just begun, and none while <paramref name="fighting"/>, when the fight's turns run them.
    /// </summary>
    public void ScheduleTurns(ConditionSet set, long nowMs, bool fighting)
    {
        foreach (ActiveCondition entry in set.Entries)
        {
            if (fighting)
            {
                entry.NextTurnMs = null;
            }
            else if (TurnMs is long turn && entry.NextTurnMs is null && ActiveCondition.ContinuesOutsideFights(entry.Condition))
            {
                entry.NextTurnMs = checked(nowMs + turn);
            }
        }
    }

    /// <summary>Whether <paramref name="placeKey"/> identifies a creature holder whose non-systemic timers are owned by characters' own expiry (#12015).</summary>
    public static bool IsCreaturePlace(string placeKey) =>
        placeKey.StartsWith("character:", StringComparison.Ordinal);

    /// <summary>Recomputes and updates the earliest due timestamp for <paramref name="placeKey"/> from its active conditions.</summary>
    public void Update(string placeKey, ConditionSet? set)
    {
        (long? calendar, long? simulation) = EarliestDueMs(set, systemicOnly: IsCreaturePlace(placeKey));
        if (_byPlace.TryGetValue(placeKey, out (long? Calendar, long? Simulation) old))
        {
            if (calendar == old.Calendar && simulation == old.Simulation)
            {
                return;
            }

            Remove(placeKey);
        }

        if (calendar is long calendarDue)
        {
            _calendar.Add(new DueEntry(calendarDue, placeKey));
        }

        if (simulation is long simulationDue)
        {
            _simulation.Add(new DueEntry(simulationDue, placeKey));
        }

        if (calendar is not null || simulation is not null)
        {
            _byPlace[placeKey] = (calendar, simulation);
        }
    }

    /// <summary>Recomputes and updates the earliest due timestamp for <paramref name="place"/>.</summary>
    public void Update(EntityPlace place, ConditionSet? set) => Update(place.Key, set);

    /// <summary>Removes <paramref name="placeKey"/> from the index.</summary>
    public void Remove(string placeKey)
    {
        if (_byPlace.Remove(placeKey, out (long? Calendar, long? Simulation) old))
        {
            if (old.Calendar is long calendar)
            {
                _calendar.Remove(new DueEntry(calendar, placeKey));
            }

            if (old.Simulation is long simulation)
            {
                _simulation.Remove(new DueEntry(simulation, placeKey));
            }
        }
    }

    /// <summary>Removes <paramref name="place"/> from the index.</summary>
    public void Remove(EntityPlace place) => Remove(place.Key);

    /// <summary>O(1) peek at whether any indexed holder has work due at or before <paramref name="nowMs"/>.</summary>
    public bool TryPopDue(ClockTimeBasis basis, long nowMs, out long dueMs, out string? placeKey)
    {
        SortedSet<DueEntry> queue = basis == ClockTimeBasis.Calendar ? _calendar : _simulation;
        if (queue.Count > 0)
        {
            DueEntry min = queue.Min;
            if (min.DueMs <= nowMs)
            {
                Remove(min.PlaceKey);
                dueMs = min.DueMs;
                placeKey = min.PlaceKey;
                return true;
            }
        }

        dueMs = 0L;
        placeKey = null;
        return false;
    }

    /// <summary>Computes the earliest calendar and simulation deadlines on a condition set.</summary>
    public static (long? Calendar, long? Simulation) EarliestDueMs(ConditionSet? set, bool systemicOnly = false)
    {
        if (set is null || set.Count == 0)
        {
            return (null, null);
        }

        long? calendar = null;
        long? simulation = null;
        foreach (ActiveCondition entry in set.Entries)
        {
            if (systemicOnly && !StimulusEngine.IsSystemicTimed(entry))
            {
                continue;
            }

            if (entry.NextTurnMs is long nextTurn && entry.TurnHeldAt is null)
            {
                calendar = calendar is null ? nextTurn : Math.Min(calendar.Value, nextTurn);
            }

            // A fight counts the holder's turns while there are any; the timer waits.
            if (entry.ExpiryHeldAt is not null)
            {
                // It waits for whoever directs the holder.
            }
            else if (entry.Expiry.Kind == ConditionExpiryKind.SystemicGameMs && entry.TurnsLeft is null)
            {
                calendar = calendar is null ? entry.Expiry.LongValue : Math.Min(calendar.Value, entry.Expiry.LongValue);
            }
            else if (entry.Expiry.Kind == ConditionExpiryKind.GameMs)
            {
                simulation = simulation is null ? entry.Expiry.LongValue : Math.Min(simulation.Value, entry.Expiry.LongValue);
            }

            if (entry.NextEmitGameMs is long nextEmit && entry.EmitHeldAt is null)
            {
                calendar = calendar is null ? nextEmit : Math.Min(calendar.Value, nextEmit);
            }
        }

        return (calendar, simulation);
    }

    private readonly record struct DueEntry(long DueMs, string PlaceKey);

    private sealed class DueEntryComparer : IComparer<DueEntry>
    {
        public static DueEntryComparer Instance { get; } = new();

        public int Compare(DueEntry x, DueEntry y)
        {
            int cmp = x.DueMs.CompareTo(y.DueMs);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.PlaceKey, y.PlaceKey);
        }
    }
}
