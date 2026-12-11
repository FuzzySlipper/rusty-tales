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
