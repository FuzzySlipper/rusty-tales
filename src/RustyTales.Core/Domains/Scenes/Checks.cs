using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>The check and effect event kinds: a member makes a ruleset check, or operations run on members.</summary>
public sealed class SceneEvents(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal Definition? Check(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement memberElement = evt.Json.GetProperty("member");
        if (memberElement.ValueKind == JsonValueKind.String)
        {
            string mode = memberElement.GetString()!;
            if (mode == "choose")
            {
                if (State.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty; nobody can attempt this check."));
                    return null;
                }

                State.PendingCheck = evt;
                Definition check = Rules.Reference(evt, "$.check");
                string prompt = evt.Json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : $"Who attempts {check.Name}?";
                facts.Add(new MenuFact(prompt, CheckMemberOptions(evt)));
                return null;
            }

            // "selected": reuse the last chosen/checked active party member, falling back to 1.
            int selected = Math.Clamp(State.SelectedMember ?? 1, 1, Math.Max(1, State.Party.Count));
            return ResolveSceneCheck(evt, selected, dice, facts);
        }

        return ResolveSceneCheck(evt, memberElement.GetInt32(), dice, facts);
    }

    internal Definition? ResolveSceneCheck(Definition evt, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {State.Party.Count}."));
            return null;
        }

        State.SelectedMember = member;
        Character character = State.Party[member - 1];
        if (evt.Json.TryGetProperty("spell", out _))
        {
            Definition spell = Rules.Reference(evt, "$.spell");
            if (!TrySpendCheckSpell(character, member, spell, dice, facts))
            {
                return runner.Chain.Next(evt, "$.on_failure");
            }
        }

        Creature creature = character.ToCreature();
        Definition check = Rules.Reference(evt, "$.check");
        Evaluator evaluator = new(Rules, dice);
        int before = dice.Rolls.Count;
        decimal modifier = evt.Json.TryGetProperty("modifier", out _)
            ? CampaignRunner.Located(evt, "$.modifier", () => evaluator.Evaluate(
                Rules.Expression(evt, "$.modifier"),
                runner.Operations.Scope(creature))).Number
            : 0;
        CheckResult result = CampaignRunner.Located(evt, "$.check", () => evaluator.Check(check, creature, null, modifier));
        facts.Add(new SceneCheckFact(member, character.Name, check.Name, result)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            runner.PartyStatus.RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        return runner.Chain.Next(evt, result.Success ? "$.on_success" : "$.on_failure");
    }

    internal bool TrySpendCheckSpell(Character caster, int member, Definition spell, DiceRoller dice, List<PlayFact> facts)
    {
        if (runner.Grid.IsAntiMagicAtParty())
        {
            facts.Add(new TextFact($"{caster.Name} tries to cast {spell.Name}, but magic fails in this anti-magic zone."));
            return false;
        }

        if (!SpellAccess.HasSpell(Rules, State, caster, spell))
        {
            facts.Add(new TextFact(SpellAccess.RulesetUsesSpellbooks(Rules)
                ? $"{caster.Name} does not have {spell.Name} in a spellbook."
                : $"{caster.Name} does not know {spell.Name}."));
            return false;
        }

        if (SpellAccess.LevelProblem(Rules, caster, spell) is string levelReason)
        {
            facts.Add(new TextFact(levelReason));
            return false;
        }

        bool needsPreparing = CharacterRules.NeedsPreparing(Rules, caster, spell);
        List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(Rules, caster) : [];
        if (needsPreparing && !preparedLeft.Contains(spell))
        {
            facts.Add(new TextFact($"{caster.Name} has no prepared copy of {spell.Name} left."));
            return false;
        }

        if (!SpellItemCosts.CanPay(Rules, State, caster, spell, out string? missingReagents))
        {
            facts.Add(new TextFact(missingReagents!));
            return false;
        }

        Creature casterCreature = caster.ToCreature();
        Evaluator evaluator = new(Rules, dice);
        List<(Definition Track, decimal Amount)> prices = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = Rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal amount = CampaignRunner.Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                    Rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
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

        SpellItemCosts.Spend(Rules, State, caster, spell);
        facts.Add(new SpellCastFact(member, caster.Name, spell, null, null, spent));
        runner.PartyStatus.RecordSpellSkillPractice(caster, spell, dice, facts);
        return true;
    }

    internal List<(int Number, string Label)> CheckMemberOptions(Definition checkEvt)
    {
        Definition? requiredSpell = checkEvt.Json.TryGetProperty("spell", out _) ? Rules.Reference(checkEvt, "$.spell") : null;
        List<(int Number, string Label)> options = [];
        for (int index = 0; index < State.Party.Count; index++)
        {
            Character c = State.Party[index];
            string cls = string.IsNullOrWhiteSpace(c.ClassText) ? $"Level {c.Level}" : c.ClassText;
            string suffix = "";
            if (requiredSpell is not null)
            {
                if (!SpellAccess.HasSpell(Rules, State, c, requiredSpell))
                {
                    suffix = $" (does not know {requiredSpell.Name})";
                }
                else if (runner.Spells.FieldSpellProblem(c, requiredSpell) is not null)
                {
                    suffix = " (no slots)";
                }
                else if (!SpellItemCosts.CanPay(Rules, State, c, requiredSpell, out _))
                {
                    suffix = " (missing reagents)";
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

    internal Definition? Effect(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        IEnumerable<(Character Character, int Member)> targets;
        if (evt.Json.TryGetProperty("member", out JsonElement memberValue))
        {
            int member;
            if (memberValue.ValueKind == JsonValueKind.String && memberValue.GetString() == "selected")
            {
                if (State.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty."));
                    return null;
                }

                member = Math.Clamp(State.SelectedMember ?? 1, 1, State.Party.Count);
            }
            else
            {
                member = memberValue.GetInt32();
                if (member < 1 || member > State.Party.Count)
                {
                    facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {State.Party.Count}."));
                    return null;
                }
            }

            targets = [(State.Party[member - 1], member)];
        }
        else
        {
            targets = State.Party.Select((character, index) => (character, index + 1)).ToList();
        }

        JsonElement operations = evt.Json.GetProperty("operations");
        if (State.Party.Count == 0 && !evt.Json.TryGetProperty("member", out _))
        {
            runner.Operations.ApplyToCreature(evt, "$.operations", operations, new Creature("campaign"), dice, facts);
        }
        else
        {
            foreach ((Character character, int member) in targets)
            {
                runner.Operations.Apply(evt, "$.operations", operations, character, member, dice, facts, null);
            }
        }

        return runner.Chain.Next(evt, "$.next");
    }
}
