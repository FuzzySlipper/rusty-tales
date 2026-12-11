using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains;

/// <summary>What the party carries: give and take events, and every carried copy with how to take or replace it.</summary>
public sealed class Items(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal Definition? ChangeItems(Definition evt, List<PlayFact> facts)
    {
        Definition item = Rules.Reference(evt, "$.item");
        int count = evt.Json.TryGetProperty("count", out var copies) ? copies.GetInt32() : 1;
        bool given = evt.Json.GetProperty("kind").GetString() == "give";
        string? displayName = null;
        if (given)
        {
            bool unidentified = evt.Json.TryGetProperty("unidentified", out var flag) && flag.GetBoolean();
            ItemCopy sample = ItemCopy.Default(item, identified: !unidentified);
            if (!sample.Identified)
            {
                displayName = sample.DisplayName;
            }

            for (int index = 0; index < count; index++)
            {
                runner.Packs.Stow(State, ItemCopy.Default(item, identified: !unidentified));
            }
        }
        else
        {
            if (State.CarriedItems.Count(carried => carried == item) < count)
            {
                facts.Add(new RefusedFact($"the party needs {count} × {item.Name}."));
                return runner.Chain.Next(evt, "$.on_refused");
            }

            for (int remaining = count; remaining > 0; remaining--)
            {
                Holdings().First(held => held.Item == item).Take();
            }
        }

        facts.Add(new ItemsFact(given, item, count, displayName));
        return runner.Chain.Next(evt, "$.next");
    }

    /// <summary>One carried copy, where it is, and how to take or replace it.</summary>
    internal sealed record Held(ItemCopy Copy, string? Holder, bool IsEquipped, Action Take, Action<ItemCopy> Replace)
    {
        public Definition Item => Copy.Item;
    }

    /// <summary>
    /// Every carried copy, in the order items are offered or removed: the
    /// shared pack, then each member's own pack and equipment. Taking one
    /// changes the places after it, so look again after each take.
    /// </summary>
    internal IEnumerable<Held> Holdings()
    {
        for (int cell = 0; cell < State.Inventory.CopyCells.Count; cell++)
        {
            if (State.Inventory.CopyAt(cell) is ItemCopy copy)
            {
                int taken = cell;
                yield return new Held(
                    copy,
                    null,
                    false,
                    () => State.Inventory.RemoveAt(taken),
                    updated => State.Inventory.Put(taken, updated));
            }
        }

        foreach (Character character in State.Party)
        {
            for (int cell = 0; cell < character.Pack.CopyCells.Count; cell++)
            {
                if (character.Pack.CopyAt(cell) is ItemCopy copy)
                {
                    int taken = cell;
                    yield return new Held(
                        copy,
                        character.Name,
                        false,
                        () => character.Pack.RemoveAt(taken),
                        updated => character.Pack.Put(taken, updated));
                }
            }

            for (int index = 0; index < character.Equipment.Count; index++)
            {
                int taken = index;
                yield return new Held(
                    character.Equipment.CopyAt(index),
                    character.Name,
                    true,
                    () => character.Equipment.RemoveAt(taken),
                    updated => character.Equipment.SetCopy(taken, updated));
            }
        }
    }
}
