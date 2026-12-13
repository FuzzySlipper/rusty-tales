using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Domains;

/// <summary>
/// Per-cast item costs (<c>spell.item_costs</c>, such as reagents or material components)
/// checked and consumed consistently across field casting, object-targeted casting,
/// and turn-based combat casting.
/// </summary>
public static class SpellItemCosts
{
    /// <summary>Aggregated item requirements declared on <paramref name="spell"/>, in declaration order.</summary>
    public static IReadOnlyList<(Definition Item, int Count)> RequirementsOf(RuleSet rules, Definition spell)
    {
        if (!spell.Json.TryGetProperty("item_costs", out JsonElement list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            return [];
        }

        List<Definition> order = [];
        Dictionary<Definition, int> totals = [];
        for (int i = 0; i < list.GetArrayLength(); i++)
        {
            JsonElement entry = list[i];
            Definition item = rules.Reference(spell, $"$.item_costs[{i}].item");
            int count = entry.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
            if (count <= 0)
            {
                continue;
            }

            if (!totals.ContainsKey(item))
            {
                order.Add(item);
            }

            totals[item] = totals.GetValueOrDefault(item) + count;
        }

        return order.Select(item => (item, totals[item])).ToList();
    }

    /// <summary>Whether the party/caster carries enough unequipped copies of every required item for <paramref name="spell"/>.</summary>
    public static bool CanPay(RuleSet rules, CampaignState state, Character caster, Definition spell, out string? reason)
    {
        IReadOnlyList<(Definition Item, int Count)> required = RequirementsOf(rules, spell);
        if (required.Count == 0)
        {
            reason = null;
            return true;
        }

        List<string> missing = [];
        foreach ((Definition item, int needed) in required)
        {
            int have = CountAvailable(state, caster, item);
            if (have < needed)
            {
                missing.Add($"{needed}x {item.Name} (has {have})");
            }
        }

        if (missing.Count > 0)
        {
            reason = $"{caster.Name} lacks required casting items for {spell.Name}: {string.Join(", ", missing)}.";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>Consumes every required item for <paramref name="spell"/> from the caster's pack, shared inventory, and allies' packs.</summary>
    public static IReadOnlyList<(Definition Item, int Count)> Spend(RuleSet rules, CampaignState state, Character caster, Definition spell)
    {
        IReadOnlyList<(Definition Item, int Count)> required = RequirementsOf(rules, spell);
        if (required.Count == 0)
        {
            return [];
        }

        foreach ((Definition item, int needed) in required)
        {
            int remaining = needed;
            remaining = RemoveFromPack(caster.Pack, item, remaining);
            remaining = RemoveFromPack(state.Inventory, item, remaining);
            foreach (Character ally in state.Party)
            {
                if (remaining <= 0)
                {
                    break;
                }

                if (!ReferenceEquals(ally, caster))
                {
                    remaining = RemoveFromPack(ally.Pack, item, remaining);
                }
            }
        }

        return required;
    }

    /// <summary>Whether <paramref name="caster"/> (and its combat side) holds enough unconsumed, unequipped copies for <paramref name="spell"/>.</summary>
    public static bool CanPayCombat(RuleSet rules, Combatant caster, IReadOnlyList<Combatant> sideMembers, Definition spell, out string? reason)
    {
        IReadOnlyList<(Definition Item, int Count)> required = RequirementsOf(rules, spell);
        if (required.Count == 0)
        {
            reason = null;
            return true;
        }

        List<string> missing = [];
        foreach ((Definition item, int needed) in required)
        {
            int have = AvailableCombatCopies(caster, sideMembers, item).Count;
            if (have < needed)
            {
                missing.Add($"{needed}x {item.Name} (has {have})");
            }
        }

        if (missing.Count > 0)
        {
            reason = $"{caster.DisplayName} lacks required casting items for {spell.Name}: {string.Join(", ", missing)}.";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>Marks required unequipped combat item copies as consumed, returning each consumed copy and its owning combatant.</summary>
    public static List<(Combatant Owner, CombatItemCopy Copy)> SpendCombat(RuleSet rules, Combatant caster, IReadOnlyList<Combatant> sideMembers, Definition spell)
    {
        IReadOnlyList<(Definition Item, int Count)> required = RequirementsOf(rules, spell);
        if (required.Count == 0)
        {
            return [];
        }

        List<(Combatant Owner, CombatItemCopy Copy)> consumed = [];
        foreach ((Definition item, int needed) in required)
        {
            List<(Combatant Owner, CombatItemCopy Copy)> pool = AvailableCombatCopies(caster, sideMembers, item);
            int take = Math.Min(needed, pool.Count);
            for (int i = 0; i < take; i++)
            {
                (Combatant owner, CombatItemCopy copy) = pool[i];
                copy.Consumed = true;
                consumed.Add((owner, copy));
            }
        }

        return consumed;
    }

    private static int CountAvailable(CampaignState state, Character caster, Definition item)
    {
        int total = state.Inventory.Copies.Count(copy => copy.Item == item);
        foreach (Character member in state.Party)
        {
            total += member.Pack.Copies.Count(copy => copy.Item == item);
        }

        if (!state.Party.Contains(caster))
        {
            total += caster.Pack.Copies.Count(copy => copy.Item == item);
        }

        return total;
    }

    private static int RemoveFromPack(Pack pack, Definition item, int remaining)
    {
        for (int cell = 0; cell < pack.CopyCells.Count && remaining > 0; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy copy && copy.Item == item)
            {
                pack.RemoveAt(cell);
                remaining--;
            }
        }

        return remaining;
    }

    private static List<(Combatant Owner, CombatItemCopy Copy)> AvailableCombatCopies(
        Combatant caster,
        IReadOnlyList<Combatant> sideMembers,
        Definition item)
    {
        List<(Combatant Owner, CombatItemCopy Copy)> found = [];
        HashSet<CombatItemCopy> seen = new(ReferenceEqualityComparer.Instance);

        void Collect(Combatant owner, bool sharedOnly)
        {
            foreach (CombatItemCopy copy in owner.Items)
            {
                if (copy.Consumed || copy.IsEquipped || copy.Item != item)
                {
                    continue;
                }

                if (copy.IsSharedPack != sharedOnly)
                {
                    continue;
                }

                if (seen.Add(copy))
                {
                    found.Add((owner, copy));
                }
            }
        }

        // Prefer caster's own pack, then shared party pack, then allies' packs.
        Collect(caster, sharedOnly: false);
        Collect(caster, sharedOnly: true);
        foreach (Combatant ally in sideMembers)
        {
            if (!ReferenceEquals(ally, caster))
            {
                Collect(ally, sharedOnly: false);
                Collect(ally, sharedOnly: true);
            }
        }

        return found;
    }
}
