using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    public TextFact? Training()
    {
        if (_state.PendingTraining is not Definition trainer)
        {
            return null;
        }

        Definition advancement = _rules.Advancement!;
        bool hasTraining = advancement.Json.TryGetProperty("training", out _);
        bool hasReclass = advancement.Json.TryGetProperty("reclass", out _);
        List<string> parts = [trainer.Json.GetProperty("text").GetString()!];
        if (hasTraining)
        {
            Definition currency = _rules.Reference(advancement, "$.training.currency");
            string prices = string.Join("; ", _state.Party.Select((character, index) =>
                $"[{index + 1}] {character.Name}: {Fact(ServicePrice(advancement, "$.training.cost", character))} {currency.Name.ToLowerInvariant()}{(CharacterRules.ReadyToLevel(_rules, character) ? " (ready)" : " (needs experience)")}"));
            parts.Add($"{prices}.");
        }

        List<string> commands = [];
        if (hasTraining)
        {
            commands.Add("train <member> [--class <id>] [--feature <id>,...] [--boosts <id>,...]");
        }

        if (hasReclass)
        {
            commands.Add("reclass <member> <class>");
        }

        commands.Add("leave");
        parts.Add($"Commands: {string.Join(", ", commands)}.");
        return new TextFact(string.Join(" ", parts));
    }

    private void Train(int member, string[] options, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingTraining is not Definition trainer || member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact("train needs an open training event and a party member number."));
            return;
        }

        Definition advancement = _rules.Advancement!;
        if (!advancement.Json.TryGetProperty("training", out _))
        {
            facts.Add(new RefusedFact("this ruleset does not use paid level training; use reclass <member> <class> or leave."));
            return;
        }

        Character character = _state.Party[member - 1];
        Definition currency = _rules.Reference(advancement, "$.training.currency");
        decimal price = ServicePrice(advancement, "$.training.cost", character);
        if (!CanPay(trainer, "Training", currency, price, facts))
        {
            return;
        }

        int before = dice.Rolls.Count;
        decimal days = Located(advancement, "$.training.days", () =>
        {
            decimal duration = EvaluateFor(advancement, "$.training.days", character, dice).Number;
            if (duration < 0)
            {
                throw new ExpressionException("Training days must be nonnegative; change training.days.", 0);
            }

            return duration;
        });
        decimal elapsed = Located(advancement, "$.training.days", () => checked(_state.ElapsedDays + days));
        if (!Level(member, options, dice, facts, trained: true))
        {
            return;
        }

        CurrencyLedger.Pay(_state.Party, currency.Id, price, _rules.CurrencyExchange);
        _state.ElapsedDays = elapsed;
        ExpireConditions(facts);
        facts.Add(new TextFact($"{character.Name} trains for {Fact(days)} days and {Fact(price)} {currency.Name.ToLowerInvariant()}. Campaign time: {Fact(elapsed)} days.") { Rolls = dice.Rolls.Skip(before).ToList() });
        facts.Add(Training()!);
    }

    private void Reclass(int member, string classId, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingTraining is not Definition trainer || member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact("reclass needs an open training event and a party member number: reclass <member> <class>."));
            return;
        }

        Definition? advancement = _rules.Advancement;
        if (advancement is null || !advancement.Json.TryGetProperty("reclass", out JsonElement reclass))
        {
            facts.Add(new RefusedFact("this ruleset does not configure class changes (advancement.reclass)."));
            return;
        }

        if (_rules.Find(DefinitionTypes.Class, classId, out string? problem) is not Definition newClass)
        {
            facts.Add(new RefusedFact(problem ?? $"There is no class '{classId}'."));
            return;
        }

        Character character = _state.Party[member - 1];
        Definition? currency = null;
        decimal price = 0;
        if (reclass.TryGetProperty("cost", out _))
        {
            currency = _rules.Reference(advancement, "$.reclass.currency");
            price = ServicePrice(advancement, "$.reclass.cost", character);
            if (!CanPay(trainer, $"Reclass to {newClass.Name}", currency, price, facts))
            {
                return;
            }
        }

        int before = dice.Rolls.Count;
        List<ModuleDiagnostic> problems = [];
        ReclassResult? result = CharacterMutations.Reclass(
            _rules,
            character,
            newClass,
            Packs.Shared ? _state.Inventory : null,
            dice,
            problems);
        if (result is null)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(item => item.Message))));
            return;
        }

        if (currency is not null && price > 0)
        {
            CurrencyLedger.Pay(_state.Party, currency.Id, price, _rules.CurrencyExchange);
        }

        facts.Add(new ReclassFact(
            member,
            character.Name,
            result.PreviousClass,
            result.NewClass,
            result.PreviousLevel,
            result.AgeAdded,
            result.NewAge,
            result.Unequipped)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        facts.Add(Training()!);
    }
}
