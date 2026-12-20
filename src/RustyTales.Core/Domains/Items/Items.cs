using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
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

    /// <summary>One carried copy, where it is (including its canonical <see cref="EntityPlace"/>), and how to take or replace it.</summary>
    internal sealed record Held(
        ItemCopy Copy,
        string? Holder,
        bool IsEquipped,
        Action Take,
        Action<ItemCopy> Replace,
        EntityPlace? Place = null,
        string? DisplaySlot = null,
        int? DisplaySlotPosition = null)
    {
        public Definition Item => Copy.Item;
    }

    /// <summary>
    /// Every carried copy (including items inside nested containers), in the order items are offered
    /// or removed: the shared pack, then each member's own pack and equipment. Taking one
    /// changes the places after it, so look again after each take.
    /// </summary>
    internal IEnumerable<Held> Holdings()
    {
        for (int cell = 0; cell < State.Inventory.CopyCells.Count; cell++)
        {
            if (State.Inventory.CopyAt(cell) is ItemCopy copy)
            {
                int taken = cell;
                foreach (Held held in YieldRecursive(
                    copy,
                    null,
                    false,
                    () => State.Inventory.RemoveAt(taken),
                    updated => State.Inventory.Put(taken, updated),
                    path => EntityPlace.PackItem(-1, taken, path)))
                {
                    yield return held;
                }
            }
        }

        for (int memberIndex = 0; memberIndex < State.Party.Count; memberIndex++)
        {
            Character character = State.Party[memberIndex];
            int mIdx = memberIndex;
            for (int cell = 0; cell < character.Pack.CopyCells.Count; cell++)
            {
                if (character.Pack.CopyAt(cell) is ItemCopy copy)
                {
                    int taken = cell;
                    foreach (Held held in YieldRecursive(
                        copy,
                        character.Name,
                        false,
                        () => character.Pack.RemoveAt(taken),
                        updated => character.Pack.Put(taken, updated),
                        path => EntityPlace.PackItem(mIdx, taken, path)))
                    {
                        yield return held;
                    }
                }
            }

            Dictionary<string, int> slotCounts = new(StringComparer.Ordinal);
            SlotPlacement?[] placements = EquipmentSlots.Place(Rules, character.Equipment);
            for (int index = 0; index < character.Equipment.Count; index++)
            {
                int taken = index;
                ItemCopy eqCopy = character.Equipment.CopyAt(index);
                string slot = ItemPlaceResolver.SlotOfItem(Rules, eqCopy.Item);
                int slotPos = slotCounts.GetValueOrDefault(slot);
                slotCounts[slot] = slotPos + 1;
                string displaySlot = index < placements.Length && placements[index] is SlotPlacement placed ? placed.Slot.Id : slot;
                int displaySlotPos = index < placements.Length && placements[index] is SlotPlacement placedPos ? placedPos.Position + 1 : slotPos + 1;
                foreach (Held held in YieldRecursive(
                    eqCopy,
                    character.Name,
                    true,
                    () => character.Equipment.RemoveAt(taken),
                    updated => character.Equipment.SetCopy(taken, updated),
                    path => EntityPlace.WornItem(mIdx, slot, slotPos, path),
                    displaySlot: displaySlot,
                    displaySlotPosition: displaySlotPos))
                {
                    yield return held;
                }
            }
        }
    }

    private static IEnumerable<Held> YieldRecursive(
        ItemCopy copy,
        string? holder,
        bool isEquipped,
        Action take,
        Action<ItemCopy> replace,
        Func<IReadOnlyList<int>?, EntityPlace> makePlace,
        List<int>? path = null,
        string? displaySlot = null,
        int? displaySlotPosition = null)
    {
        yield return new Held(
            copy,
            holder,
            isEquipped,
            take,
            replace,
            makePlace(path),
            DisplaySlot: path is null ? displaySlot : null,
            DisplaySlotPosition: path is null ? displaySlotPosition : null);
        for (int i = 0; i < copy.Contents.Count; i++)
        {
            if (copy.Contents[i] is ItemCopy child)
            {
                int slot = i;
                ItemCopy parent = copy;
                List<int> childPath = path is null ? [slot] : [.. path, slot];
                foreach (Held nested in YieldRecursive(
                    child,
                    holder,
                    isEquipped,
                    () => replace(parent.PutInContainer(slot, null)),
                    updatedChild => replace(parent.PutInContainer(slot, updatedChild)),
                    makePlace,
                    childPath))
                {
                    yield return nested;
                }
            }
        }
    }
}
