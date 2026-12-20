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

    internal bool Use(
        int member,
        string itemId,
        int? targetMember,
        DiceRoller dice,
        List<PlayFact> facts,
        bool allowEquipped = false,
        int? requestedPower = null,
        string context = "field",
        string? targetToken = null)
    {
        if (!runner.Equipment.TryPartyMember(member, "use", out Character character, facts))
        {
            return false;
        }

        string normalizedContext = string.IsNullOrWhiteSpace(context) ? "field" : context.Trim().ToLowerInvariant();
        Pack pack = runner.Packs.PackOf(State, character);
        Definition item;
        int inventoryIndex = -1;
        int equipmentIndex = -1;
        if (Conditions.EntityPlace.TryParse(itemId, out Conditions.EntityPlace? parsedPlace)
            && parsedPlace is { ContainerPath.Count: 0 }
            && Conditions.ItemPlaceResolver.TryResolve(runner, parsedPlace) is Conditions.ResolvedItemPlace resolvedPlace)
        {
            if (parsedPlace.Kind == Conditions.EntityPlaceKind.PackItem
                && ((runner.Packs.Shared && parsedPlace.MemberIndex == -1) || (!runner.Packs.Shared && parsedPlace.MemberIndex == member - 1)))
            {
                inventoryIndex = parsedPlace.Index;
                item = resolvedPlace.Copy.Item;
            }
            else if (parsedPlace.Kind == Conditions.EntityPlaceKind.WornItem
                && parsedPlace.MemberIndex == member - 1
                && !string.IsNullOrEmpty(parsedPlace.Slot)
                && Conditions.ItemPlaceResolver.FindEquipmentIndex(Rules, character, parsedPlace.Slot, parsedPlace.SlotPosition) is int wornIdx
                && wornIdx >= 0)
            {
                equipmentIndex = wornIdx;
                item = character.Equipment.CopyAt(wornIdx).Item;
            }
            else
            {
                facts.Add(new RefusedFact($"'{itemId}' does not name an item carried or worn by {character.Name}."));
                return false;
            }
        }
        else if (Rules.Find(DefinitionTypes.Item, itemId, out string? problem) is Definition foundItem)
        {
            item = foundItem;
            inventoryIndex = pack.IndexOf(item);
            if (inventoryIndex < 0 && (allowEquipped || item.Json.TryGetProperty("device_spell", out _)))
            {
                equipmentIndex = character.Equipment.IndexOf(item);
            }

            if (inventoryIndex < 0 && equipmentIndex < 0)
            {
                facts.Add(new RefusedFact($"{item.Name} is not in {runner.Equipment.PackLabel(character)}. Use use <member> <item-id> [target] with a usable carried item. Carried: {Equipment.ItemChoices(pack)}"));
                return false;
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

            return false;
        }

        bool fromEquipment = equipmentIndex >= 0;
        ItemCopy copy = fromEquipment ? character.Equipment.CopyAt(equipmentIndex) : pack.CopyAt(inventoryIndex)!;
        string canonicalPlace = fromEquipment
            ? Conditions.ItemPlaceResolver.EnumerateEquipment(Rules, character, member - 1)
                .FirstOrDefault(e => e.EquipmentIndex == equipmentIndex)?.Place.Key
                ?? Conditions.EntityPlace.WornItem(member - 1, Conditions.ItemPlaceResolver.SlotOfItem(Rules, item), 0).Key
            : Conditions.EntityPlace.PackItem(runner.Packs.Shared ? -1 : member - 1, inventoryIndex).Key;

        string targetLabel = targetMember is int tm && tm >= 1 && tm <= State.Party.Count
            ? State.Party[tm - 1].Name
            : (targetToken?.Trim() ?? string.Empty);

        Sdk.ItemUseAnswer? hookAnswer = Rules.Domains.Ask(
            Sdk.RpgHooks.ItemUse,
            runner.Context(dice, facts),
            new Sdk.ItemUseQuery(
                normalizedContext,
                character.Name,
                character.EffectiveId,
                targetLabel,
                item.QualifiedId,
                canonicalPlace,
                copy.Charges ?? -1,
                copy.Count,
                copy.Level ?? 0,
                copy.Identified,
                copy.Cursed,
                requestedPower ?? 0,
                copy.State));
        if (hookAnswer?.Handled == true)
        {
            return true;
        }

        if (item.Json.TryGetProperty("device_spell", out JsonElement devEl) && devEl.ValueKind == JsonValueKind.Object)
        {
            return UseDeviceSpell(member, character, pack, inventoryIndex, equipmentIndex, fromEquipment, copy, devEl, targetMember, requestedPower, normalizedContext, targetToken, dice, facts);
        }

        if (!item.Json.TryGetProperty("use", out JsonElement use))
        {
            facts.Add(new RefusedFact($"{item.Name} has no use. Use equip <member> <item-id> for carried gear, or choose a usable item. Carried: {Equipment.ItemChoices(pack)}"));
            return false;
        }

        if (copy.Charges is int currentCharges && currentCharges <= 0)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} has no charges left."));
            return false;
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
                        return false;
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
                    return false;
                }

                recipients.Add((character, member));
                break;
            }
            case "party":
            {
                if (targetMember is not null)
                {
                    facts.Add(new RefusedFact($"{item.Name} affects the whole party and takes no target member: use {member} {item.Id}."));
                    return false;
                }

                recipients.AddRange(State.Party.Select((partyMember, index) => (partyMember, index + 1)));
                break;
            }
            case "none":
            {
                if (targetMember is not null)
                {
                    facts.Add(new RefusedFact($"{item.Name} takes no target member: use {member} {item.Id}."));
                    return false;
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

        bool trackedUses = copy.Charges is not null || ItemProperties.DecayChance(item) is not null;
        (ItemCopy? remaining, Definition? decayedTo) = ItemProperties.ConsumeOneUse(Rules, copy, dice);
        ApplyConsumedCopy(character, pack, inventoryIndex, equipmentIndex, fromEquipment, remaining, decayedTo);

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
        return true;
    }

    private bool UseDeviceSpell(
        int member,
        Character character,
        Pack pack,
        int inventoryIndex,
        int equipmentIndex,
        bool fromEquipment,
        ItemCopy copy,
        JsonElement devEl,
        int? targetMember,
        int? requestedPower,
        string context,
        string? targetToken,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Definition item = copy.Item;
        if (!ItemProperties.DeviceSpellAllowsContext(item, context))
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} cannot invoke its spell in the '{context}' context."));
            return false;
        }

        Definition? devSpell = ItemProperties.DeviceSpell(Rules, item);
        if (devSpell is null)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} references no valid device spell."));
            return false;
        }

        int chargesPerCast = ItemProperties.DeviceSpellChargesPerCast(item);
        if (copy.Charges is int curCharges && curCharges < chargesPerCast)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} has insufficient charges ({curCharges} left, needs {chargesPerCast})."));
            return false;
        }

        int minPower = devEl.TryGetProperty("min_power", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number
            ? Math.Max(1, minEl.GetInt32())
            : 1;
        int defaultPower = devEl.TryGetProperty("power", out JsonElement powEl) && powEl.ValueKind == JsonValueKind.Number
            ? Math.Max(1, powEl.GetInt32())
            : (copy.Level is int lvl && lvl >= 1 ? lvl : minPower);
        int maxPower = devEl.TryGetProperty("max_power", out JsonElement maxEl) && maxEl.ValueKind == JsonValueKind.Number
            ? Math.Max(minPower, maxEl.GetInt32())
            : Math.Max(defaultPower, minPower);
        int chosenPower = requestedPower ?? defaultPower;
        if (chosenPower < minPower || chosenPower > maxPower)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} can only invoke {devSpell.Name} at power {minPower}–{maxPower} (requested {chosenPower})."));
            return false;
        }

        bool ignoreKnown = !devEl.TryGetProperty("ignore_known", out JsonElement ikEl) || ikEl.ValueKind != JsonValueKind.False;
        bool ignoreCosts = !devEl.TryGetProperty("ignore_costs", out JsonElement icEl) || icEl.ValueKind != JsonValueKind.False;

        bool castOk = runner.Spells.Cast(
            member,
            devSpell.QualifiedId,
            targetMember,
            dice,
            facts,
            targetToken,
            chosenPower,
            context,
            ignoreKnown,
            ignoreCosts);
        if (!castOk)
        {
            return false;
        }

        bool trackedUses = copy.Charges is not null || ItemProperties.DecayChance(item) is not null;
        (ItemCopy? remaining, Definition? decayedTo) = ItemProperties.ConsumeOneUse(Rules, copy, dice, chargesPerCast);
        ApplyConsumedCopy(character, pack, inventoryIndex, equipmentIndex, fromEquipment, remaining, decayedTo);

        facts.Add(new ItemUseFact(member, character.Name, item, copy.DisplayName));
        if (decayedTo is not null || (trackedUses && remaining is null))
        {
            facts.Add(new ItemDecayFact(character.Name, item, decayedTo));
        }

        return true;
    }

    private void ApplyConsumedCopy(
        Character character,
        Pack pack,
        int inventoryIndex,
        int equipmentIndex,
        bool fromEquipment,
        ItemCopy? remaining,
        Definition? decayedTo)
    {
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
    }
}
