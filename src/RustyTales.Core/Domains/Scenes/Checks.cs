using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private Definition? RunSceneCheck(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement memberElement = evt.Json.GetProperty("member");
        if (memberElement.ValueKind == JsonValueKind.String)
        {
            string mode = memberElement.GetString()!;
            if (mode == "choose")
            {
                if (_state.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty; nobody can attempt this check."));
                    return null;
                }

                _state.PendingCheck = evt;
                Definition check = _rules.Reference(evt, "$.check");
                string prompt = evt.Json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : $"Who attempts {check.Name}?";
                facts.Add(new MenuFact(prompt, CheckMemberOptions(evt)));
                return null;
            }

            // "selected": reuse the last chosen/checked active party member, falling back to 1.
            int selected = Math.Clamp(_state.SelectedMember ?? 1, 1, Math.Max(1, _state.Party.Count));
            return ResolveSceneCheck(evt, selected, dice, facts);
        }

        return ResolveSceneCheck(evt, memberElement.GetInt32(), dice, facts);
    }

    internal Definition? ResolveSceneCheck(Definition evt, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
            return null;
        }

        _state.SelectedMember = member;
        Character character = _state.Party[member - 1];
        if (evt.Json.TryGetProperty("spell", out _))
        {
            Definition spell = _rules.Reference(evt, "$.spell");
            if (!TrySpendCheckSpell(character, member, spell, dice, facts))
            {
                return Next(evt, "$.on_failure");
            }
        }

        Creature creature = character.ToCreature();
        Definition check = _rules.Reference(evt, "$.check");
        Evaluator evaluator = new(_rules, dice);
        int before = dice.Rolls.Count;
        decimal modifier = evt.Json.TryGetProperty("modifier", out _)
            ? Located(evt, "$.modifier", () => evaluator.Evaluate(
                _rules.Expression(evt, "$.modifier"),
                Operations.Scope(creature))).Number
            : 0;
        CheckResult result = Located(evt, "$.check", () => evaluator.Check(check, creature, null, modifier));
        facts.Add(new SceneCheckFact(member, character.Name, check.Name, result)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        return Next(evt, result.Success ? "$.on_success" : "$.on_failure");
    }

    private bool TrySpendCheckSpell(Character caster, int member, Definition spell, DiceRoller dice, List<PlayFact> facts)
    {
        if (IsAntiMagicAtParty())
        {
            facts.Add(new TextFact($"{caster.Name} tries to cast {spell.Name}, but magic fails in this anti-magic zone."));
            return false;
        }

        if (!caster.Spells.Contains(spell))
        {
            facts.Add(new TextFact($"{caster.Name} does not know {spell.Name}."));
            return false;
        }

        bool needsPreparing = CharacterRules.NeedsPreparing(_rules, caster, spell);
        List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(_rules, caster) : [];
        if (needsPreparing && !preparedLeft.Contains(spell))
        {
            facts.Add(new TextFact($"{caster.Name} has no prepared copy of {spell.Name} left."));
            return false;
        }

        Creature casterCreature = caster.ToCreature();
        Evaluator evaluator = new(_rules, dice);
        List<(Definition Track, decimal Amount)> prices = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal amount = Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                    _rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
                decimal left = evaluator.TrackCurrent(casterCreature, track);
                if (left < amount)
                {
                    facts.Add(new TextFact($"{caster.Name} lacks enough {track.Name.ToLowerInvariant()} to cast {spell.Name} ({left} left, needs {amount})."));
                    return false;
                }

                prices.Add((track, amount));
            }
        }

        List<(Definition Track, decimal Amount, decimal Left)> spent = [];
        foreach ((Definition track, decimal amount) in prices)
        {
            if (amount <= 0)
            {
                continue;
            }

            decimal current = evaluator.TrackCurrent(casterCreature, track);
            decimal next = current - amount;
            casterCreature.Track(track.Id).Current = next;
            spent.Add((track, amount, next));
        }

        if (spent.Count > 0)
        {
            SceneOperations.Sync(caster, casterCreature);
        }

        if (needsPreparing)
        {
            preparedLeft.Remove(spell);
            caster.Prepared = preparedLeft;
        }

        facts.Add(new SpellCastFact(member, caster.Name, spell, null, null, spent));
        RecordSpellSkillPractice(caster, spell, dice, facts);
        return true;
    }

    internal List<(int Number, string Label)> CheckMemberOptions(Definition checkEvt)
    {
        Definition? requiredSpell = checkEvt.Json.TryGetProperty("spell", out _) ? _rules.Reference(checkEvt, "$.spell") : null;
        List<(int Number, string Label)> options = [];
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character c = _state.Party[index];
            string cls = string.IsNullOrWhiteSpace(c.ClassText) ? $"Level {c.Level}" : c.ClassText;
            string suffix = "";
            if (requiredSpell is not null)
            {
                if (!c.Spells.Contains(requiredSpell))
                {
                    suffix = $" (does not know {requiredSpell.Name})";
                }
                else if (Spells.FieldSpellProblem(c, requiredSpell) is not null)
                {
                    suffix = " (no slots)";
                }
                else
                {
                    suffix = $" (ready: {requiredSpell.Name})";
                }
            }

            options.Add((index + 1, $"{c.Name} ({cls}){suffix}"));
        }

        return options;
    }

    private Definition? RunSceneEffect(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        IEnumerable<(Character Character, int Member)> targets;
        if (evt.Json.TryGetProperty("member", out JsonElement memberValue))
        {
            int member;
            if (memberValue.ValueKind == JsonValueKind.String && memberValue.GetString() == "selected")
            {
                if (_state.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty."));
                    return null;
                }

                member = Math.Clamp(_state.SelectedMember ?? 1, 1, _state.Party.Count);
            }
            else
            {
                member = memberValue.GetInt32();
                if (member < 1 || member > _state.Party.Count)
                {
                    facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
                    return null;
                }
            }

            targets = [(_state.Party[member - 1], member)];
        }
        else
        {
            targets = _state.Party.Select((character, index) => (character, index + 1)).ToList();
        }

        JsonElement operations = evt.Json.GetProperty("operations");
        foreach ((Character character, int member) in targets)
        {
            Operations.Apply(evt, "$.operations", operations, character, member, dice, facts, null);
        }

        return Next(evt, "$.next");
    }
}
