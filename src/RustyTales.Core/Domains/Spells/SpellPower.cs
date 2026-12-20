using System.Text.Json;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>Resolved variable-power bounds and default for a spell cast.</summary>
public sealed record SpellPowerBounds(int Min, int Max, int Default, bool Variable);

/// <summary>Result of evaluating optional spell power.success and power.backfire rolls.</summary>
public sealed record SpellCastRollOutcome(bool Succeeded, bool Backfired);

/// <summary>
/// Shared variable-power, named resource pool cost, and cast success/backfire
/// resolution used identically by field casting (<see cref="Spells"/>),
/// combat casting (<see cref="CombatRunner"/>), script ops (<c>cast_spell</c>),
/// and device casting.
/// </summary>
public static class SpellPower
{
    public static SpellPowerBounds ResolveBounds(RuleSet rules, Creature caster, Definition spell, DiceRoller? dice = null)
    {
        if (!spell.Json.TryGetProperty("power", out JsonElement powerEl) || powerEl.ValueKind != JsonValueKind.Object)
        {
            return new SpellPowerBounds(1, 1, 1, false);
        }

        int min = powerEl.TryGetProperty("min", out JsonElement minEl) && minEl.TryGetInt32(out int m)
            ? Math.Max(1, m)
            : 1;
        Evaluator eval = new(rules, dice);
        Scope baseScope = new(caster, null, SpellPower: min, SpellMaxPower: min, Spell: spell);
        decimal maxRaw = eval.Evaluate(rules.Expression(spell, "$.power.max"), baseScope).Number;
        int max = Math.Max(min, (int)decimal.Floor(maxRaw));
        int def = min;
        if (powerEl.TryGetProperty("default", out _))
        {
            decimal defRaw = eval.Evaluate(rules.Expression(spell, "$.power.default"), baseScope with { SpellMaxPower = max }).Number;
            def = Math.Clamp((int)decimal.Floor(defRaw), min, max);
        }

        return new SpellPowerBounds(min, max, def, true);
    }

    public static bool TryChoosePower(SpellPowerBounds bounds, int? requested, Definition spell, out int chosen, out string? error)
    {
        if (requested is null)
        {
            chosen = bounds.Default;
            error = null;
            return true;
        }

        int value = requested.Value;
        if (!bounds.Variable && value != 1)
        {
            chosen = 1;
            error = $"{spell.Name} does not support variable cast power (requested power {value}).";
            return false;
        }

        if (value < bounds.Min || value > bounds.Max)
        {
            chosen = bounds.Default;
            error = $"{spell.Name} power must be between {bounds.Min} and {bounds.Max} (got {value}).";
            return false;
        }

        chosen = value;
        error = null;
        return true;
    }

    public static Dictionary<string, decimal> EvaluatePoolCosts(
        RuleSet rules,
        Creature caster,
        Definition spell,
        int power,
        int maxPower,
        DiceRoller? dice = null)
    {
        Dictionary<string, decimal> costs = new(StringComparer.Ordinal);
        if (!spell.Json.TryGetProperty("pool_costs", out JsonElement poolCosts) || poolCosts.ValueKind != JsonValueKind.Object)
        {
            return costs;
        }

        Evaluator eval = new(rules, dice);
        Scope scope = new(caster, null, SpellPower: power, SpellMaxPower: maxPower, Spell: spell);
        foreach (JsonProperty entry in poolCosts.EnumerateObject())
        {
            CompiledExpression expr = rules.Expression(spell, $"$.pool_costs.{entry.Name}");
            if (dice is null && RuleSetBuilder.ContainsDice(expr.Root))
            {
                continue;
            }

            decimal amount = Math.Max(0m, eval.Evaluate(expr, scope).Number);
            if (amount > 0m)
            {
                costs[entry.Name] = amount;
            }
        }

        return costs;
    }

    /// <summary>
    /// Evaluates deterministic pool costs without touching any random stream.
    /// Returns <see langword="null"/> if any pool cost expression rolls dice,
    /// signalling that the cost must be committed with a live <see cref="DiceRoller"/>.
    /// </summary>
    public static Dictionary<string, decimal>? TryPreviewPoolCosts(
        RuleSet rules,
        Creature caster,
        Definition spell,
        int power,
        int maxPower)
    {
        Dictionary<string, decimal> costs = new(StringComparer.Ordinal);
        if (!spell.Json.TryGetProperty("pool_costs", out JsonElement poolCosts) || poolCosts.ValueKind != JsonValueKind.Object)
        {
            return costs;
        }

        Evaluator eval = new(rules, null);
        Scope scope = new(caster, null, SpellPower: power, SpellMaxPower: maxPower, Spell: spell);
        foreach (JsonProperty entry in poolCosts.EnumerateObject())
        {
            CompiledExpression expr = rules.Expression(spell, $"$.pool_costs.{entry.Name}");
            if (RuleSetBuilder.ContainsDice(expr.Root))
            {
                return null;
            }

            decimal amount = Math.Max(0m, eval.Evaluate(expr, scope).Number);
            if (amount > 0m)
            {
                costs[entry.Name] = amount;
            }
        }

        return costs;
    }

    public static bool CanPayPools(Creature caster, string casterName, Definition spell, IReadOnlyDictionary<string, decimal> poolCosts, out string? reason)
    {
        foreach ((string poolId, decimal amount) in poolCosts)
        {
            if (amount <= 0m)
            {
                continue;
            }

            decimal current = caster.Pools.TryGetValue(poolId, out ResourcePoolValue? pool) ? pool.Current : 0m;
            if (current < amount)
            {
                reason = $"{casterName} lacks enough {poolId} pool to cast {spell.Name} ({current} left, needs {amount}).";
                return false;
            }
        }

        reason = null;
        return true;
    }

    public static void SpendPools(Creature caster, IReadOnlyDictionary<string, decimal> poolCosts)
    {
        foreach ((string poolId, decimal amount) in poolCosts)
        {
            if (amount <= 0m)
            {
                continue;
            }

            if (caster.Pools.TryGetValue(poolId, out ResourcePoolValue? pool))
            {
                pool.Current = Math.Max(0m, pool.Current - amount);
            }
        }
    }

    public static SpellCastRollOutcome RollOutcome(RuleSet rules, Creature caster, Definition spell, int power, int maxPower, DiceRoller dice)
    {
        if (!spell.Json.TryGetProperty("power", out JsonElement powerEl) || powerEl.ValueKind != JsonValueKind.Object)
        {
            return new SpellCastRollOutcome(true, false);
        }

        Evaluator eval = new(rules, dice);
        Scope scope = new(caster, null, SpellPower: power, SpellMaxPower: maxPower, Spell: spell);
        bool succeeded = true;
        if (powerEl.TryGetProperty("success", out _))
        {
            succeeded = eval.Evaluate(rules.Expression(spell, "$.power.success"), scope).Boolean;
        }

        bool backfired = false;
        if (!succeeded && powerEl.TryGetProperty("backfire", out _))
        {
            backfired = eval.Evaluate(rules.Expression(spell, "$.power.backfire"), scope).Boolean;
        }

        return new SpellCastRollOutcome(succeeded, backfired);
    }

    public static bool SupportsContext(Definition spell, string context)
    {
        if (spell.Json.TryGetProperty("contexts", out JsonElement ctxEl) && ctxEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in ctxEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && string.Equals(item.GetString(), context, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (string.Equals(context, "field", StringComparison.OrdinalIgnoreCase))
        {
            return spell.Json.TryGetProperty("field", out _);
        }

        if (string.Equals(context, "combat", StringComparison.OrdinalIgnoreCase))
        {
            return spell.Json.TryGetProperty("effect", out _);
        }

        return false;
    }
}
