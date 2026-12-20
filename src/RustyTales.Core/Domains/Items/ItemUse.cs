using RustyTales.Core.Campaigns;
using CellPlace = RustyTales.Core.Domains.Equipment.CellPlace;
using RustyTales.Core.Domains;
using System.Text.Json;
using RustyTales.Core.Combat;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>Using a carried item: its use action, checks, charges and operations, on its user or another member.</summary>
public sealed class ItemUse(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal void Use(int member, string itemId, int? targetMember, DiceRoller dice, List<PlayFact> facts, bool allowEquipped = false)
    {
        if (!runner.Equipment.TryPartyMember(member, "use", out Character character, facts))
        {
            return;
        }

        Pack pack = runner.Packs.PackOf(State, character);
        Definition item;
        int inventoryIndex = -1;
        int equipmentIndex = -1;
        if (Rules.Find(DefinitionTypes.Item, itemId, out string? problem) is Definition foundItem)
        {
            item = foundItem;
            inventoryIndex = pack.IndexOf(item);
            if (inventoryIndex < 0 && allowEquipped)
            {
                equipmentIndex = character.Equipment.IndexOf(item);
            }

            if (inventoryIndex < 0 && equipmentIndex < 0)
            {
                facts.Add(new RefusedFact($"{item.Name} is not in {runner.Equipment.PackLabel(character)}. Use use <member> <item-id> [target] with a usable carried item. Carried: {Equipment.ItemChoices(pack)}"));
                return;
            }
        }
        else if (runner.Equipment.TryResolvePackSource(character, itemId, "use", facts, out CellPlace? resolvedSource, out ItemCopy? resolvedCopy))
        {
            pack = resolvedSource!.Pack;
            inventoryIndex = resolvedSource.Cell!.Value;
            item = resolvedCopy!.Item;
        }
        else
        {
            if (facts.Count == 0)
            {
                facts.Add(new RefusedFact($"{problem ?? $"There is no item '{itemId}'."} Use use <member> <item-id> [target] with a usable carried item. Carried: {Equipment.ItemChoices(pack)}"));
            }

            return;
        }

        if (!item.Json.TryGetProperty("use", out JsonElement use))
        {
            facts.Add(new RefusedFact($"{item.Name} has no use. Use equip <member> <item-id> for carried gear, or choose a usable item. Carried: {Equipment.ItemChoices(pack)}"));
            return;
        }

        string targetMode = use.TryGetProperty("target", out JsonElement targetEl) ? targetEl.GetString()! : "ally";
        List<(Character Character, int Member)> recipients = [];
        switch (targetMode)
        {
            case "ally":
            {
                if (targetMember is int chosen)
                {
                    if (!runner.Equipment.TryPartyMember(chosen, "use", out Character recipient, facts))
                    {
                        return;
                    }

                    recipients.Add((recipient, chosen));
                }
                else
                {
                    recipients.Add((character, member));
                }

                break;
            }
            case "self":
            {
                if (targetMember is int chosen && chosen != member)
                {
                    facts.Add(new RefusedFact($"{item.Name} can only be used on the user ({character.Name})."));
                    return;
                }

                recipients.Add((character, member));
                break;
            }
            case "party":
            {
                if (targetMember is not null)
                {
                    facts.Add(new RefusedFact($"{item.Name} affects the whole party and takes no target member: use {member} {item.Id}."));
                    return;
                }

                recipients.AddRange(State.Party.Select((partyMember, index) => (partyMember, index + 1)));
                break;
            }
            case "none":
            {
                if (targetMember is not null)
                {
                    facts.Add(new RefusedFact($"{item.Name} takes no target member: use {member} {item.Id}."));
                    return;
                }

                break;
            }
        }

        decimal? durationDays = null;
        if (use.TryGetProperty("duration_days", out _))
        {
            Creature creature = character.ToCreature();
            Evaluator evaluator = new(Rules, dice);
            durationDays = CampaignRunner.Located(item, "$.use.duration_days", () =>
            {
                decimal days = evaluator.Evaluate(
                    Rules.Expression(item, "$.use.duration_days"),
                    runner.Operations.Scope(creature)).Number;
                if (days < 0)
                {
                    throw new ExpressionException("A consumable condition duration must be nonnegative fictional campaign days.", 0);
                }

                return days;
            });
        }

        long? durationSteps = null;
        if (use.TryGetProperty("duration_steps", out _))
        {
            Creature creature = character.ToCreature();
            Evaluator evaluator = new(Rules, dice);
            durationSteps = CampaignRunner.Located(item, "$.use.duration_steps", () =>
            {
                decimal steps = evaluator.Evaluate(
                    Rules.Expression(item, "$.use.duration_steps"),
                    runner.Operations.Scope(creature)).Number;
                if (steps < 0)
                {
                    throw new ExpressionException("A consumable step duration must be nonnegative.", 0);
                }

                return (long)decimal.Truncate(steps);
            });
        }

        bool fromEquipment = equipmentIndex >= 0;
        ItemCopy copy = fromEquipment ? character.Equipment.CopyAt(equipmentIndex) : pack.CopyAt(inventoryIndex)!;
        bool trackedUses = copy.Charges is not null || ItemProperties.DecayChance(item) is not null;
        (ItemCopy? remaining, Definition? decayedTo) = ItemProperties.ConsumeOneUse(Rules, copy, dice);
        if (fromEquipment)
        {
            if (remaining is null)
            {
                character.Equipment.RemoveAt(equipmentIndex);
            }
            else
            {
                character.Equipment.SetCopy(equipmentIndex, remaining);
            }
        }
        else if (remaining is null)
        {
            pack.RemoveAt(inventoryIndex);
        }
        else
        {
            pack.Put(inventoryIndex, remaining);
        }

        if (remaining is null || decayedTo is not null)
        {
            State.Domains.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        }

        facts.Add(new ItemUseFact(member, character.Name, item, copy.DisplayName));
        if (decayedTo is not null || (trackedUses && remaining is null))
        {
            facts.Add(new ItemDecayFact(character.Name, item, decayedTo));
        }

        if (use.TryGetProperty("text", out JsonElement textValue) && textValue.GetString() is string text && !string.IsNullOrWhiteSpace(text))
        {
            facts.Add(new TextFact(text));
        }

        if (use.TryGetProperty("operations", out JsonElement operations))
        {
            // The used copy, while it is still in its cell as this item; a consumed or decayed copy has no state left to set,
            // but the use's expressions still read it as it was used.
            HeldItem used;
            if (fromEquipment)
            {
                ItemList worn = character.Equipment;
                int wornIndex = equipmentIndex;
                used = new HeldItem(
                    () => remaining is not null && remaining.Item == item && wornIndex < worn.Count && worn.CopyAt(wornIndex).Item == item ? worn.CopyAt(wornIndex) : null,
                    changed =>
                    {
                        if (wornIndex < worn.Count)
                        {
                            worn.SetCopy(wornIndex, changed);
                        }
                    },
                    copy);
            }
            else
            {
                Pack usedPack = pack;
                int usedCell = inventoryIndex;
                used = new HeldItem(
                    () => remaining is not null && remaining.Item == item && usedPack.CopyAt(usedCell) is ItemCopy current && current.Item == item ? current : null,
                    changed => usedPack.Put(usedCell, changed),
                    copy);
            }

            foreach ((Character recipient, int recipientMember) in recipients)
            {
                runner.Operations.Apply(item, "$.use.operations", operations, recipient, recipientMember, dice, facts, durationDays, character, member, durationSteps, item: used);
            }
        }

        runner.ApplyFieldUtilities(use, dice, facts);
    }
}
