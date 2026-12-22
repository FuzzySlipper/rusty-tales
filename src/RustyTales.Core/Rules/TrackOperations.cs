using System.Text.Json;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Rules;

internal static class TrackOperations
{
    public sealed record TrackDamageResult(decimal PrimaryApplied, decimal PrimaryRemaining, IReadOnlyList<(Definition Track, decimal Applied, decimal Remaining)> Absorbed);

    public static decimal Damage(Evaluator evaluator, Creature creature, Definition track, decimal amount)
    {
        TrackValue value = creature.Track(track.Id);
        decimal current = value.Current ?? 0;
        decimal lowered = current - Math.Max(0, amount);
        if (evaluator.TrackMin(creature, track) is decimal floor && lowered < floor)
        {
            lowered = Math.Min(current, floor);
        }

        value.Current = lowered;
        return current - lowered;
    }

    /// <summary>
    /// Applies <paramref name="amount"/> damage to <paramref name="track"/> after splitting
    /// any portion absorbed by secondary tracks declaring <c>absorbs.track == track</c>.
    /// </summary>
    public static TrackDamageResult DamageWithAbsorption(
        RuleSet rules,
        Evaluator evaluator,
        Creature creature,
        Definition track,
        decimal amount,
        string? damageType)
    {
        decimal remainingDamage = Math.Max(0, amount);
        List<(Definition Track, decimal Applied, decimal Remaining)> absorbedList = [];
        if (remainingDamage > 0)
        {
            foreach (Definition shieldTrack in rules.Tracks.Values)
            {
                if (remainingDamage <= 0 || shieldTrack == track || !shieldTrack.Json.TryGetProperty("absorbs", out JsonElement absorbs))
                {
                    continue;
                }

                if (!rules.References.TryGetValue((shieldTrack, "$.absorbs.track"), out Definition? protectedTrack) || protectedTrack != track)
                {
                    continue;
                }

                if (absorbs.TryGetProperty("damage_types", out JsonElement typesEl) && typesEl.ValueKind == JsonValueKind.Array)
                {
                    bool matches = false;
                    foreach (JsonElement t in typesEl.EnumerateArray())
                    {
                        if (damageType is not null && string.Equals(t.GetString(), damageType, StringComparison.OrdinalIgnoreCase))
                        {
                            matches = true;
                            break;
                        }
                    }

                    if (!matches)
                    {
                        continue;
                    }
                }

                decimal currentPool = evaluator.TrackCurrent(creature, shieldTrack);
                if (currentPool <= 0)
                {
                    continue;
                }

                decimal ratio = Math.Clamp(evaluator.Evaluate(rules.Expression(shieldTrack, "$.absorbs.ratio"), creature, null).Number, 0m, 1m);
                decimal wantAbsorb = decimal.Floor(remainingDamage * ratio);
                if (wantAbsorb <= 0)
                {
                    continue;
                }

                decimal actualAbsorb = Damage(evaluator, creature, shieldTrack, Math.Min(currentPool, wantAbsorb));
                if (actualAbsorb > 0)
                {
                    remainingDamage -= actualAbsorb;
                    absorbedList.Add((shieldTrack, actualAbsorb, creature.Track(shieldTrack.Id).Current ?? 0m));
                }
            }
        }

        decimal primaryApplied = Damage(evaluator, creature, track, remainingDamage);
        decimal primaryRemaining = creature.Track(track.Id).Current ?? 0m;
        return new TrackDamageResult(primaryApplied, primaryRemaining, absorbedList);
    }

    /// <summary>Raises a track, up to its cap; nothing heals the dead (<see cref="Revive"/>).</summary>
    public static decimal Heal(Evaluator evaluator, Creature creature, Definition track, decimal amount)
    {
        if (creature.Durable.Dead)
        {
            return 0;
        }

        TrackValue value = creature.Track(track.Id);
        decimal current = value.Current ?? 0;
        decimal raised = Math.Max(current, Math.Min(evaluator.TrackRestoreCap(creature, track), checked(current + Math.Max(0, amount))));
        value.Current = raised;
        return raised - current;
    }

    /// <summary>Brings the dead back with at least <paramref name="amount"/> on <paramref name="track"/>, up to its cap. False for someone who isn't dead.</summary>
    public static bool Revive(Evaluator evaluator, Creature creature, Definition track, decimal amount)
    {
        if (!creature.Durable.Dead)
        {
            return false;
        }

        creature.Durable.Dead = false;
        if ((creature.Track(track.Id).Current ?? 0) < amount)
        {
            Set(evaluator, creature, track, amount);
        }

        return true;
    }

    public static decimal Set(Evaluator evaluator, Creature creature, Definition track, decimal targetValue)
    {
        TrackValue value = creature.Track(track.Id);
        decimal current = value.Current ?? 0;
        decimal clamped = targetValue;
        if (evaluator.TrackMin(creature, track) is decimal floor && clamped < floor)
        {
            clamped = floor;
        }

        if (evaluator.KnownTrackMax(creature, track) is not null)
        {
            decimal cap = evaluator.TrackRestoreCap(creature, track);
            if (clamped > cap)
            {
                clamped = cap;
            }
        }

        value.Current = clamped;
        return clamped - current;
    }
}
