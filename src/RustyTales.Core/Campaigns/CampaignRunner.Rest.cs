using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private Definition? Rest(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        facts.Add(new TextFact(json.GetProperty("text").GetString()!));
        if (json.TryGetProperty("resting", out _))
        {
            Definition policy = _rules.Reference(evt, "$.resting");
            decimal days = policy.Json.GetProperty("unit").GetString() switch
            {
                "hours" => 1m / 24,
                "rounds" => _rules.Reference(policy, "$.combat").Json.GetProperty("round_seconds").GetDecimal() / 86400,
                _ => 1,
            };
            int periods = json.GetProperty("periods").GetInt32();
            for (int period = 0; period < periods; period++)
            {
                _state.ElapsedDays = Located(evt, "$.periods", () => checked(_state.ElapsedDays + days));
                ExpireConditions(facts);
                int before = dice.Rolls.Count;
                bool interrupted = json.TryGetProperty("wandering", out _) && Located(evt, "$.wandering.when", () => Evaluate(evt, "$.wandering.when", dice).Boolean);
                facts.Add(new TextFact($"Rest period {period + 1}/{periods} ({policy.Json.GetProperty("unit").GetString()}); campaign time: {Fact(_state.ElapsedDays)} days{(interrupted ? "; interrupted by a wandering encounter" : "")}.") { Rolls = dice.Rolls.Skip(before).ToList() });
                if (interrupted)
                {
                    // Use the same campaign combat event and outcome chains; the rest's next is not taken.
                    return _rules.Reference(evt, "$.wandering.event");
                }

                if (TryRestAmbush(evt, dice, facts, out Definition? ambushNext))
                {
                    return ambushNext;
                }

                Recover(policy, dice, facts);
            }
        }
        else if (TryRestAmbush(evt, dice, facts, out Definition? immediateAmbushNext))
        {
            return immediateAmbushNext;
        }

        Evaluator evaluator = new(_rules, null);
        for (int index = 0; index < json.GetProperty("tracks").GetArrayLength(); index++)
        {
            Definition track = _rules.Reference(evt, $"$.tracks[{index}]");
            foreach (Character character in _state.Party)
            {
                Creature creature = character.ToCreature();
                Located(track, "$", () =>
                {
                    if (evaluator.KnownTrackMax(creature, track) is decimal max)
                    {
                        decimal current = creature.Track(track.Id).Current ?? 0;
                        TrackOperations.Heal(evaluator, creature, track, max - current);
                        character.Tracks[track.Id] = creature.Track(track.Id);
                    }

                    return true;
                });
            }
        }

        if (json.TryGetProperty("prepare", out JsonElement prepare) && prepare.GetBoolean())
        {
            foreach (Character character in _state.Party)
            {
                character.Prepared = null;
            }
        }

        ClearRestConditions(facts);
        return Next(evt, "$.next");
    }

    private void ClearRestConditions(List<PlayFact> facts)
    {
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character character = _state.Party[index];
            List<Definition> cleared = character.Conditions
                .Where(condition => condition.Json.TryGetProperty("clear_on_rest", out JsonElement flag) && flag.GetBoolean())
                .ToList();
            foreach (Definition condition in cleared)
            {
                character.Conditions.Remove(condition);
                character.ConditionExpiryDays.Remove(condition);
                character.ConditionExpirySteps.Remove(condition);
                character.ConditionRounds.Remove(condition);
                character.ConditionValues.Remove(condition);
                facts.Add(new SceneConditionFact(index + 1, character.Name, condition.Name, false));
            }
        }
    }

    private bool TryRestAmbush(Definition evt, DiceRoller dice, List<PlayFact> facts, out Definition? next)
    {
        next = null;
        if (!evt.Json.TryGetProperty("ambush", out JsonElement ambush))
        {
            return false;
        }

        decimal chance = ambush.GetProperty("chance").GetDecimal();
        if (chance <= 0)
        {
            return false;
        }

        int threshold = (int)Math.Round(chance * 10000m, MidpointRounding.AwayFromZero);
        if (threshold < 10000 && dice.Roll(1, 10000) > threshold)
        {
            return false;
        }

        string text = ambush.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString())
            ? textEl.GetString()!
            : "Your camp is ambushed!";
        facts.Add(new TextFact(text));
        Definition encounter = _rules.Reference(evt, "$.ambush.encounter");
        Definition combat = ambush.TryGetProperty("combat", out _)
            ? _rules.Reference(evt, "$.ambush.combat")
            : _rules.OfType(DefinitionTypes.Combat).Single();
        next = StartFight(evt, encounter, combat, dice, facts);
        return true;
    }

    internal void Recover(Definition policy, DiceRoller dice, List<PlayFact> facts)
    {
        Evaluator evaluator = new(_rules, dice);
        JsonElement restore = policy.Json.GetProperty("restore");
        for (int index = 0; index < restore.GetArrayLength(); index++)
        {
            string path = $"$.restore[{index}]";
            Definition track = _rules.Reference(policy, $"{path}.track");
            foreach (Character character in _state.Party)
            {
                int before = dice.Rolls.Count;
                Creature creature = character.ToCreature();
                decimal healed = Located(policy, $"{path}.amount", () =>
                {
                    decimal amount = evaluator.Evaluate(_rules.Expression(policy, $"{path}.amount"), creature, null).Number;
                    return TrackOperations.Heal(evaluator, creature, track, amount);
                });
                character.Tracks[track.Id] = creature.Track(track.Id);
                facts.Add(new TextFact($"{character.Name} recovers {Fact(healed)} {track.Name.ToLowerInvariant()}.") { Rolls = dice.Rolls.Skip(before).ToList() });
            }
        }
    }
}
