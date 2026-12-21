using RustyTales.Core.Conditions;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>
/// Derived, non-persisted cross-area due-time index mapping every active timed or periodically
/// emitting condition to its earliest due <c>GameMs</c>, ordered strictly by <c>(DueGameMs, PlaceKey)</c>.
/// Rebuilt on first tick after load and updated incrementally on every condition apply/remove/emit so
/// idle ticks are O(1) and clock jumps across areas drain in exact deterministic chronological order.
/// </summary>
public sealed class ConditionClockIndex
{
    private readonly SortedSet<DueEntry> _queue = new(DueEntryComparer.Instance);
    private readonly Dictionary<string, long> _byPlace = new(StringComparer.Ordinal);
    private bool _built;

    public bool IsBuilt => _built;

    public int Count => _queue.Count;

    public void MarkDirty()
    {
        _queue.Clear();
        _byPlace.Clear();
        _built = false;
    }

    public void MarkBuilt() => _built = true;

    /// <summary>Whether <paramref name="placeKey"/> identifies a creature holder whose non-systemic timers are owned by party/tactics expiry (#12015).</summary>
    public static bool IsCreaturePlace(string placeKey) =>
        placeKey.StartsWith("party:", StringComparison.Ordinal)
        || placeKey.StartsWith("bodymember:", StringComparison.Ordinal);

    /// <summary>Recomputes and updates the earliest due timestamp for <paramref name="placeKey"/> from its active conditions.</summary>
    public void Update(string placeKey, ConditionSet? set)
    {
        long? earliest = EarliestDueMs(set, systemicOnly: IsCreaturePlace(placeKey));
        if (_byPlace.TryGetValue(placeKey, out long oldDue))
        {
            if (earliest == oldDue)
            {
                return;
            }

            _queue.Remove(new DueEntry(oldDue, placeKey));
            _byPlace.Remove(placeKey);
        }

        if (earliest is long due)
        {
            _byPlace[placeKey] = due;
            _queue.Add(new DueEntry(due, placeKey));
        }
    }

    /// <summary>Recomputes and updates the earliest due timestamp for <paramref name="place"/>.</summary>
    public void Update(EntityPlace place, ConditionSet? set) => Update(place.Key, set);

    /// <summary>Removes <paramref name="placeKey"/> from the index.</summary>
    public void Remove(string placeKey)
    {
        if (_byPlace.Remove(placeKey, out long oldDue))
        {
            _queue.Remove(new DueEntry(oldDue, placeKey));
        }
    }

    /// <summary>Removes <paramref name="place"/> from the index.</summary>
    public void Remove(EntityPlace place) => Remove(place.Key);

    /// <summary>O(1) peek at whether any indexed holder has work due at or before <paramref name="nowMs"/>.</summary>
    public bool TryPopDue(long nowMs, out long dueMs, out string? placeKey)
    {
        if (_queue.Count > 0)
        {
            DueEntry min = _queue.Min!;
            if (min.DueMs <= nowMs)
            {
                _queue.Remove(min);
                _byPlace.Remove(min.PlaceKey);
                dueMs = min.DueMs;
                placeKey = min.PlaceKey;
                return true;
            }
        }

        dueMs = 0L;
        placeKey = null;
        return false;
    }

    /// <summary>Computes the earliest <c>GameMs</c> expiry or periodic emission timestamp on <paramref name="set"/>, or null if none.</summary>
    public static long? EarliestDueMs(ConditionSet? set, bool systemicOnly = false)
    {
        if (set is null || set.Count == 0)
        {
            return null;
        }

        long? best = null;
        foreach (ActiveCondition entry in set.Entries)
        {
            if (systemicOnly && !StimulusEngine.IsSystemicTimed(entry))
            {
                continue;
            }

            if (entry.Expiry.Kind is ConditionExpiryKind.GameMs or ConditionExpiryKind.SystemicGameMs)
            {
                best = best is null ? entry.Expiry.LongValue : Math.Min(best.Value, entry.Expiry.LongValue);
            }

            if (entry.NextEmitGameMs is long nextEmit)
            {
                best = best is null ? nextEmit : Math.Min(best.Value, nextEmit);
            }
        }

        return best;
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
