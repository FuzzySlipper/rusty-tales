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
using RustyTales.Sdk;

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

            if (ExpireCharacterStepConditions(character, member, facts))
            {
                runner.NoteFalls([character], dice, facts);
            }
        }

        ExpireFeatureTimers(facts);
        if (!runner.EvaluateClock(State.Area).RunsClock && runner.TimeRefusal is null)
        {
            runner.AdvanceCalendarTime(CampaignRunner.GameMsPerStepOf(State.Campaign), dice, facts);
        }
    }

    internal void AdvanceTurn(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCombat is not null && runner.Fights.ActiveCombatRunner is CombatRunner liveCombat)
        {
            for (int index = 0; index < State.Party.Count; index++)
            {
                Character character = State.Party[index];
                if (liveCombat.CombatantById(character.Id) is not Combatant liveTarget)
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

                foreach (CombatItem copy in liveTarget.Items.Where(item => item.IsEquipped))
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
                || (lighting.ExpiresAtMs is long expMs && expMs <= State.Clock.PresentMs)))
        {
            State.Features.LightingOverride = null;
            string label = string.IsNullOrWhiteSpace(lighting.Name) ? "Magical lighting" : lighting.Name;
            facts.Add(new TextFact($"{label} fades and normal light returns."));
        }

        for (int i = State.Features.VisionEffects.Count - 1; i >= 0; i--)
        {
            ActiveVisionEffect effect = State.Features.VisionEffects[i];
            if ((effect.ExpiresAtStep is long vStep && vStep <= State.ElapsedSteps)
                || (effect.ExpiresAtMs is long vMs && vMs <= State.Clock.PresentMs))
            {
                State.Features.VisionEffects.RemoveAt(i);
                facts.Add(new TextFact($"Your {effect.Kind.Replace('_', ' ')} fades."));
            }
        }

        if (State.Features.RemoteView is RemoteViewState remote
            && ((remote.ExpiresAtStep is long rStep && rStep <= State.ElapsedSteps)
                || (remote.ExpiresAtMs is long rMs && rMs <= State.Clock.PresentMs)))
        {
            State.Features.RemoteView = null;
            facts.Add(new TextFact("The remote view fades and your sight returns to the party."));
        }
    }

    internal ClockDeadline? NextFeatureDeadline()
    {
        long? earliest = State.Features.LightingOverride?.ExpiresAtMs;
        foreach (ActiveVisionEffect effect in State.Features.VisionEffects)
        {
            if (effect.ExpiresAtMs is long at)
            {
                earliest = earliest is null ? at : Math.Min(earliest.Value, at);
            }
        }

        if (State.Features.RemoteView?.ExpiresAtMs is long remote)
        {
            earliest = earliest is null ? remote : Math.Min(earliest.Value, remote);
        }

        return earliest is long due ? new ClockDeadline(ClockTimeBasis.Simulation, due) : null;
    }

    private bool ExpireCharacterStepConditions(Character character, int? member, List<PlayFact> facts)
    {
        bool any = false;
        foreach (Definition condition in character.ActiveConditions.ExpireAtSteps(State.ElapsedSteps))
        {
            any = true;
            if (member is int activeMember)
            {
                facts.Add(new SceneConditionFact(activeMember, character.Name, condition.Name, false));
            }
        }

        return any;
    }

    internal void DispelAntiMagicConditions(DiceRoller dice, List<PlayFact> facts)
    {
        List<Character> touched = [];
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
                    touched.Add(character);
                    facts.Add(new SceneConditionFact(member, character.Name, condition.Name, false));
                }
            }
        }

        if (touched.Count > 0)
        {
            runner.NoteFalls(touched.Distinct(), dice, facts);
        }
    }

    internal void ExpireConditions(DiceRoller dice, List<PlayFact> facts)
    {
        List<Character> touched = [];
        for (int index = 0; index < State.Party.Count; index++)
        {
            if (ExpireCharacterConditions(State.Party[index], index + 1, facts))
            {
                touched.Add(State.Party[index]);
            }
        }

        foreach (Character character in State.Characters.AllCharacters.All.ToList())
        {
            if (!State.Party.Contains(character) && ExpireCharacterConditions(character, null, facts))
            {
                touched.Add(character);
            }
        }

        if (touched.Count > 0)
        {
            runner.NoteFalls(touched, dice, facts);
        }
    }

    internal ClockDeadline? NextDayDeadline() =>
        PartyDomain.NextTimers(new CampaignContext(runner, null, [])).CalendarMs is long due ? new ClockDeadline(ClockTimeBasis.Calendar, due) : null;

    private bool ExpireCharacterConditions(Character character, int? member, List<PlayFact> facts)
    {
        bool any = false;
        foreach (Definition condition in character.ActiveConditions.ExpireAtDays(State.ElapsedDays, runner.Calendar))
        {
            any = true;
            if (member is int activeMember)
            {
                facts.Add(new SceneConditionFact(activeMember, character.Name, condition.Name, false));
            }
        }

        return any;
    }
}
