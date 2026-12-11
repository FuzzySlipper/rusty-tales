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

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private void Use(int member, string itemId, int? targetMember, DiceRoller dice, List<PlayFact> facts)
    {
        if (!Equipment.TryPartyMember(member, "use", out Character character, facts))
        {
            return;
        }

        Pack pack = Packs.PackOf(_state, character);
        Definition item;
        int inventoryIndex;
        if (_rules.Find(DefinitionTypes.Item, itemId, out string? problem) is Definition foundItem)
        {
            item = foundItem;
            inventoryIndex = pack.IndexOf(item);
            if (inventoryIndex < 0)
            {
                facts.Add(new RefusedFact($"{item.Name} is not in {Equipment.PackLabel(character)}. Use use <member> <item-id> [target] with a usable carried item. Carried: {Equipment.ItemChoices(pack)}"));
                return;
            }
        }
        else if (Equipment.TryResolvePackSource(character, itemId, "use", facts, out CellPlace? resolvedSource, out ItemCopy? resolvedCopy))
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
                    if (!Equipment.TryPartyMember(chosen, "use", out Character recipient, facts))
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

                recipients.AddRange(_state.Party.Select((partyMember, index) => (partyMember, index + 1)));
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
            Evaluator evaluator = new(_rules, dice);
            durationDays = Located(item, "$.use.duration_days", () =>
            {
                decimal days = evaluator.Evaluate(
                    _rules.Expression(item, "$.use.duration_days"),
                    SceneScope(creature)).Number;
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
            Evaluator evaluator = new(_rules, dice);
            durationSteps = Located(item, "$.use.duration_steps", () =>
            {
                decimal steps = evaluator.Evaluate(
                    _rules.Expression(item, "$.use.duration_steps"),
                    SceneScope(creature)).Number;
                if (steps < 0)
                {
                    throw new ExpressionException("A consumable step duration must be nonnegative.", 0);
                }

                return (long)decimal.Truncate(steps);
            });
        }

        ItemCopy copy = pack.CopyAt(inventoryIndex)!;
        bool trackedUses = copy.Charges is not null || ItemProperties.DecayChance(item) is not null;
        (ItemCopy? remaining, Definition? decayedTo) = ItemProperties.ConsumeOneUse(_rules, copy, dice);
        if (remaining is null)
        {
            pack.RemoveAt(inventoryIndex);
        }
        else
        {
            pack.Put(inventoryIndex, remaining);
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
            Pack usedPack = pack;
            int usedCell = inventoryIndex;
            HeldItem used = new(
                () => remaining is not null && remaining.Item == item && usedPack.CopyAt(usedCell) is ItemCopy current && current.Item == item ? current : null,
                changed => usedPack.Put(usedCell, changed),
                copy);
            foreach ((Character recipient, int recipientMember) in recipients)
            {
                ApplySceneOperations(item, "$.use.operations", operations, recipient, recipientMember, dice, facts, durationDays, character, member, durationSteps, item: used);
            }
        }

        ApplyFieldUtilities(use, dice, facts);
    }

    private void AdvanceStep(DiceRoller dice, List<PlayFact> facts)
    {
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character character = _state.Party[index];
            int member = index + 1;
            foreach (Definition condition in character.Conditions.ToList())
            {
                if (condition.Json.TryGetProperty("each_step", out JsonElement stepOps))
                {
                    ApplySceneOperations(condition, "$.each_step", stepOps, character, member, dice, facts, null);
                }
            }

            List<Definition> worn = character.Equipment.ToList();
            for (int slot = 0; slot < worn.Count; slot++)
            {
                Definition equipped = worn[slot];
                if (equipped.Json.TryGetProperty("each_step", out JsonElement stepOps))
                {
                    int wornSlot = slot;
                    HeldItem held = new(
                        () => wornSlot < character.Equipment.Count && character.Equipment[wornSlot] == equipped ? character.Equipment.CopyAt(wornSlot) : null,
                        changed => character.Equipment.SetCopy(wornSlot, changed),
                        character.Equipment.CopyAt(wornSlot));
                    ApplySceneOperations(equipped, "$.each_step", stepOps, character, member, dice, facts, null, item: held);
                }
            }

            ExpireCharacterStepConditions(character, member, facts);
        }
    }

    private void ExpireCharacterStepConditions(Character character, int? member, List<PlayFact> facts)
    {
        foreach ((Definition condition, long expiry) in character.ConditionExpirySteps
            .Where(entry => entry.Value <= _state.ElapsedSteps)
            .ToList())
        {
            character.ConditionExpirySteps.Remove(condition);
            if (character.Conditions.Remove(condition) && member is int activeMember)
            {
                facts.Add(new SceneConditionFact(activeMember, character.Name, condition.Name, false));
            }
        }
    }

    private void DispelAntiMagicConditions(List<PlayFact> facts)
    {
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character character = _state.Party[index];
            int member = index + 1;
            foreach (Definition condition in character.Conditions.ToList())
            {
                bool stepTimed = character.ConditionExpirySteps.ContainsKey(condition);
                bool magicTagged = HasDefinitionTag(condition, "magic");
                if (!stepTimed && !magicTagged)
                {
                    continue;
                }

                character.ConditionExpirySteps.Remove(condition);
                character.ConditionExpiryDays.Remove(condition);
                if (character.Conditions.Remove(condition))
                {
                    facts.Add(new SceneConditionFact(member, character.Name, condition.Name, false));
                }
            }
        }
    }

    internal void ExpireConditions(List<PlayFact> facts)
    {
        for (int index = 0; index < _state.Party.Count; index++)
        {
            ExpireCharacterConditions(_state.Party[index], index + 1, facts);
        }

        foreach (Character character in _state.AbsentNpcs)
        {
            ExpireCharacterConditions(character, null, facts);
        }
    }

    private void ExpireCharacterConditions(Character character, int? member, List<PlayFact> facts)
    {
        foreach ((Definition condition, decimal expiry) in character.ConditionExpiryDays
            .Where(entry => entry.Value <= _state.ElapsedDays)
            .ToList())
        {
            character.ConditionExpiryDays.Remove(condition);
            if (character.Conditions.Remove(condition) && member is int activeMember)
            {
                facts.Add(new SceneConditionFact(activeMember, character.Name, condition.Name, false));
            }
        }
    }
}
