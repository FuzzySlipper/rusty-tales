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
            int have = AvailableCombatItems(caster, sideMembers, item).Sum(held => held.Item.Copy.Count);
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

    /// <summary>The unequipped items casting <paramref name="spell"/> uses up, each with the fighter who carries it and how many of a stack go.</summary>
    public static List<(Combatant Owner, CombatItem Item, int Count)> CombatItemsFor(RuleSet rules, Combatant caster, IReadOnlyList<Combatant> sideMembers, Definition spell)
    {
        List<(Combatant Owner, CombatItem Item, int Count)> used = [];
        foreach ((Definition item, int needed) in RequirementsOf(rules, spell))
        {
            int remaining = needed;
            foreach ((Combatant owner, CombatItem held) in AvailableCombatItems(caster, sideMembers, item))
            {
                int count = Math.Min(remaining, held.Copy.Count);
                if (count > 0)
                {
                    used.Add((owner, held, count));
                    remaining -= count;
                }
            }
        }

        return used;
    }

    private static int CountAvailable(CampaignState state, Character caster, Definition item)
    {
        int total = Of(state.Inventory);
        foreach (Character member in state.Party)
        {
            total += Of(member.Pack);
        }

        if (!state.Party.Contains(caster))
        {
            total += Of(caster.Pack);
        }

        return total;

        int Of(Pack pack) => pack.Copies.Where(copy => copy.Item == item).Sum(copy => copy.Count);
    }

    private static int RemoveFromPack(Pack pack, Definition item, int remaining)
    {
        for (int cell = 0; cell < pack.CopyCells.Count && remaining > 0; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy copy && copy.Item == item)
            {
                int used = Math.Min(remaining, copy.Count);
                remaining -= used;
                if (used == copy.Count)
                {
                    pack.RemoveAt(cell);
                }
                else
                {
                    pack.Put(cell, copy.WithCount(copy.Count - used));
                }
            }
        }

        return remaining;
    }

    private static List<(Combatant Owner, CombatItem Item)> AvailableCombatItems(
        Combatant caster,
        IReadOnlyList<Combatant> sideMembers,
        Definition item)
    {
        // The caster's own pack first, then the party's shared pack, then the allies' packs.
        return new[] { caster }.Concat(sideMembers.Where(ally => ally != caster))
            .SelectMany(owner => owner.Items.OrderBy(held => held.IsSharedPack).Select(held => (Owner: owner, Item: held)))
            .Where(held => !held.Item.IsEquipped && held.Item.Item == item)
            .DistinctBy(held => held.Item.Copy.Identity)
            .ToList();
    }
}
