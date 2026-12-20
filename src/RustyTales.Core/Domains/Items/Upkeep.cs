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

/// <summary>A step's and a day's upkeep of the party's conditions and worn items (<see cref="EquipmentDomain"/>): each-step operations, expiry and anti-magic.</summary>
public sealed class Upkeep(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal void AdvanceStep(DiceRoller dice, List<PlayFact> facts)
    {
        for (int index = 0; index < State.Party.Count; index++)
        {
            Character character = State.Party[index];
            int member = index + 1;
            foreach (Definition condition in character.Conditions.ToList())
            {
                if (condition.Json.TryGetProperty("each_step", out JsonElement stepOps))
                {
                    if (runner.Operations.Apply(condition, "$.each_step", stepOps, character, member, dice, facts, null))
                    {
                        return;
                    }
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
                    if (runner.Operations.Apply(equipped, "$.each_step", stepOps, character, member, dice, facts, null, item: held))
                    {
                        return;
                    }
                }
            }

            ExpireCharacterStepConditions(character, member, facts);
        }

        ExpireFeatureTimers(facts);
        Systemic.SystemicDomain.OnExplorationStep(runner, dice, facts);
    }

    internal void AdvanceTurn(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCombat is not null && runner.Fights.ActiveCombatRunner is CombatRunner liveCombat)
        {
            for (int index = 0; index < State.Party.Count; index++)
            {
                Character character = State.Party[index];
                if (liveCombat.CombatantById(character.EffectiveId) is not Combatant liveTarget)
                {
                    continue;
                }

                foreach (Definition condition in liveTarget.Creature.Conditions.ToList())
                {
                    if (condition.Json.TryGetProperty("each_action_turn", out JsonElement turnOps))
                    {
                        liveCombat.ApplyScriptOperationsToCombatant(liveTarget, condition, "$.each_action_turn", turnOps);
                    }
                }

                foreach (CombatItemCopy copy in liveTarget.Items.Where(item => item.IsEquipped && !item.Consumed).ToList())
                {
                    if (copy.Item.Json.TryGetProperty("each_turn", out JsonElement turnOps))
                    {
                        liveCombat.ApplyScriptOperationsToCombatant(liveTarget, copy.Item, "$.each_turn", turnOps);
                    }
                }
            }

            runner.Fights.SyncPendingCombatIfActive();
            return;
        }

        for (int index = 0; index < State.Party.Count; index++)
        {
            Character character = State.Party[index];
            int member = index + 1;
            foreach (Definition condition in character.Conditions.ToList())
            {
                if (condition.Json.TryGetProperty("each_action_turn", out JsonElement turnOps))
                {
                    if (runner.Operations.Apply(condition, "$.each_action_turn", turnOps, character, member, dice, facts, null))
                    {
                        return;
                    }
                }
            }

            List<Definition> worn = character.Equipment.ToList();
            for (int slot = 0; slot < worn.Count; slot++)
            {
                Definition equipped = worn[slot];
                if (equipped.Json.TryGetProperty("each_turn", out JsonElement turnOps))
                {
                    int wornSlot = slot;
                    HeldItem held = new(
                        () => wornSlot < character.Equipment.Count && character.Equipment[wornSlot] == equipped ? character.Equipment.CopyAt(wornSlot) : null,
                        changed => character.Equipment.SetCopy(wornSlot, changed),
                        character.Equipment.CopyAt(wornSlot));
                    if (runner.Operations.Apply(equipped, "$.each_turn", turnOps, character, member, dice, facts, null, item: held))
                    {
                        return;
                    }
                }
            }
        }
    }

    internal void ExpireFeatureTimers(List<PlayFact> facts)
    {
        if (State.Features.LightingOverride is GlobalLightingOverride lighting
            && ((lighting.ExpiresAtStep is long expStep && expStep <= State.ElapsedSteps)
                || (lighting.ExpiresAtMs is long expMs && expMs <= State.Clock.ElapsedMs)))
        {
            State.Features.LightingOverride = null;
            string label = string.IsNullOrWhiteSpace(lighting.Name) ? "Magical lighting" : lighting.Name;
            facts.Add(new TextFact($"{label} fades and normal light returns."));
        }

        for (int i = State.Features.VisionEffects.Count - 1; i >= 0; i--)
        {
            ActiveVisionEffect effect = State.Features.VisionEffects[i];
            if ((effect.ExpiresAtStep is long vStep && vStep <= State.ElapsedSteps)
                || (effect.ExpiresAtMs is long vMs && vMs <= State.Clock.ElapsedMs))
            {
                State.Features.VisionEffects.RemoveAt(i);
                facts.Add(new TextFact($"Your {effect.Kind.Replace('_', ' ')} fades."));
            }
        }

        if (State.Features.RemoteView is RemoteViewState remote
            && ((remote.ExpiresAtStep is long rStep && rStep <= State.ElapsedSteps)
                || (remote.ExpiresAtMs is long rMs && rMs <= State.Clock.ElapsedMs)))
        {
            State.Features.RemoteView = null;
            facts.Add(new TextFact("The remote view fades and your sight returns to the party."));
        }
    }

    private void ExpireCharacterStepConditions(Character character, int? member, List<PlayFact> facts)
    {
        foreach (Definition condition in character.ActiveConditions.ExpireAtSteps(State.ElapsedSteps))
        {
            if (member is int activeMember)
            {
                facts.Add(new SceneConditionFact(activeMember, character.Name, condition.Name, false));
            }
        }
    }

    internal void DispelAntiMagicConditions(List<PlayFact> facts)
    {
        for (int index = 0; index < State.Party.Count; index++)
        {
            Character character = State.Party[index];
            int member = index + 1;
            foreach (Definition condition in character.Conditions.ToList())
            {
                bool stepTimed = character.ActiveConditions.TryGetExpirySteps(condition, out _);
                bool magicTagged = PartyStatus.HasDefinitionTag(condition, "magic");
                if (!stepTimed && !magicTagged)
                {
                    continue;
                }

                if (character.ActiveConditions.Remove(condition))
                {
                    facts.Add(new SceneConditionFact(member, character.Name, condition.Name, false));
                }
            }
        }
    }

    internal void ExpireConditions(List<PlayFact> facts)
    {
        for (int index = 0; index < State.Party.Count; index++)
        {
            ExpireCharacterConditions(State.Party[index], index + 1, facts);
        }

        foreach (Character character in State.AbsentNpcs)
        {
            ExpireCharacterConditions(character, null, facts);
        }
    }

    private void ExpireCharacterConditions(Character character, int? member, List<PlayFact> facts)
    {
        foreach (Definition condition in character.ActiveConditions.ExpireAtDays(State.ElapsedDays))
        {
            if (member is int activeMember)
            {
                facts.Add(new SceneConditionFact(activeMember, character.Name, condition.Name, false));
            }
        }
    }
}
