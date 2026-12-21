using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A trainer: training a member up a level, or into another class, while it is open.</summary>
public sealed class Trainer(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>The open training event, saved in the <see cref="TrainingDomain"/> section.</summary>
    private OpenEvent Opened => TrainingDomain.StateOf(State.Domains);

    public TextFact? Snapshot()
    {
        if (Opened.Open is not Definition trainer)
        {
            return null;
        }

        Definition advancement = Rules.Advancement!;
        bool hasTraining = advancement.Json.TryGetProperty("training", out _);
        bool hasReclass = advancement.Json.TryGetProperty("reclass", out _);
        List<string> parts = [trainer.Json.GetProperty("text").GetString()!];
        int? maxLevel = trainer.Json.TryGetProperty("max_level", out JsonElement maxEl) && maxEl.TryGetInt32(out int cap)
            ? cap
            : null;
        if (hasTraining)
        {
            Definition currency = Rules.Reference(advancement, "$.training.currency");
            if (maxLevel is int limit)
            {
                parts.Add($"Trains up to level {limit}.");
            }

            string prices = string.Join("; ", State.Party.Select((character, index) =>
            {
                string status = maxLevel is int capLimit && character.Level >= capLimit
                    ? $" (cap {capLimit} reached)"
                    : CharacterRules.ReadyToLevel(Rules, character) ? " (ready)" : " (needs experience)";
                return $"[{index + 1}] {character.Name}: {CampaignRunner.Fact(runner.Temple.ServicePrice(advancement, "$.training.cost", character))} {currency.Name.ToLowerInvariant()}{status}";
            }));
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

    internal void Train(int member, string[] options, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition trainer || member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact("train needs an open training event and a party member number."));
            return;
        }

        Definition advancement = Rules.Advancement!;
        if (!advancement.Json.TryGetProperty("training", out _))
        {
            facts.Add(new RefusedFact("this ruleset does not use paid level training; use reclass <member> <class> or leave."));
            return;
        }

        Character character = State.Party[member - 1];
        if (trainer.Json.TryGetProperty("max_level", out JsonElement capEl)
            && capEl.TryGetInt32(out int maxLevel)
            && character.Level >= maxLevel)
        {
            facts.Add(new RefusedFact($"{character.Name} is already level {character.Level}; this trainer only trains up to level {maxLevel}."));
            return;
        }

        Definition currency = Rules.Reference(advancement, "$.training.currency");
        decimal price = runner.Temple.ServicePrice(advancement, "$.training.cost", character);
        if (!runner.Temple.CanPay(trainer, "Training", currency, price, facts))
        {
            return;
        }

        int before = dice.Rolls.Count;
        bool trainerDays = trainer.Json.TryGetProperty("days", out _);
        Definition daysOwner = trainerDays ? trainer : advancement;
        string daysPath = trainerDays ? "$.days" : "$.training.days";
        decimal days = CampaignRunner.Located(daysOwner, daysPath, () =>
        {
            decimal duration = runner.Temple.EvaluateFor(daysOwner, daysPath, character, dice).Number;
            if (duration < 0)
            {
                throw new ExpressionException("Training days must be nonnegative; change training days.", 0);
            }

            return duration;
        });
        decimal elapsed = CampaignRunner.Located(daysOwner, daysPath, () => checked(State.ElapsedDays + days));
        if (!runner.Advancement.Level(member, options, dice, facts, trained: true))
        {
            return;
        }

        CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        runner.JumpDays(days, "train", dice, facts, emitFact: false);
        facts.Add(new TextFact($"{character.Name} trains for {CampaignRunner.Fact(days)} days and {CampaignRunner.Fact(price)} {currency.Name.ToLowerInvariant()}. Campaign time: {CampaignRunner.Fact(State.ElapsedDays)} days.") { Rolls = dice.Rolls.Skip(before).ToList() });
        facts.Add(Snapshot()!);
    }

    internal bool Reclass(int member, string classId, DiceRoller dice, List<PlayFact> facts, IReadOnlyList<string>? features = null)
    {
        if (Opened.Open is not Definition trainer || member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact("reclass needs an open training event and a party member number: reclass <member> <class> [--feature <id>]."));
            return false;
        }

        Definition? advancement = Rules.Advancement;
        if (advancement is null || !advancement.Json.TryGetProperty("reclass", out JsonElement reclass))
        {
            facts.Add(new RefusedFact("this ruleset does not configure class changes (advancement.reclass)."));
            return false;
        }

        if (Rules.Find(DefinitionTypes.Class, classId, out string? problem) is not Definition newClass)
        {
            facts.Add(new RefusedFact(problem ?? $"There is no class '{classId}'."));
            return false;
        }

        Character character = State.Party[member - 1];
        string? hookRefusal = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.AdvancementClassChangeCheck,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementClassChangeCheckQuery(
                member,
                character.EffectiveId,
                character.Name,
                character.Class?.QualifiedId ?? "",
                newClass.QualifiedId,
                character.Level,
                character.Experience))?.Refusal;
        if (!string.IsNullOrWhiteSpace(hookRefusal))
        {
            facts.Add(new RefusedFact(hookRefusal));
            return false;
        }

        Definition? currency = null;
        decimal price = 0;
        if (reclass.TryGetProperty("cost", out _))
        {
            currency = Rules.Reference(advancement, "$.reclass.currency");
            price = runner.Temple.ServicePrice(advancement, "$.reclass.cost", character);
            if (!runner.Temple.CanPay(trainer, $"Reclass to {newClass.Name}", currency, price, facts))
            {
                return false;
            }
        }

        int before = dice.Rolls.Count;
        List<ModuleDiagnostic> problems = [];
        ReclassResult? result = CharacterMutations.Reclass(
            Rules,
            character,
            newClass,
            runner.Packs.Shared ? State.Inventory : null,
            dice,
            problems,
            features,
            runner.Packs.Columns,
            runner.Packs.Spaces);
        if (result is null)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(item => item.Message))));
            return false;
        }

        if (currency is not null && price > 0)
        {
            CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        }

        Rules.Domains.Raise(
            RustyTales.Sdk.RpgHooks.AdvancementClassChanged,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementClassChangedRaised(
                member,
                character.EffectiveId,
                character.Name,
                result.PreviousClass.QualifiedId,
                result.NewClass.QualifiedId,
                result.PreviousLevel,
                result.PreviousExperience,
                result.Unequipped.Select(item => item.QualifiedId).ToList()));

        List<Definition> allUnequipped = [.. result.Unequipped];
        runner.Advancement.ReconcileIneligibleEquipment(character, allUnequipped, forceUnequipCursed: false);

        facts.Add(new ReclassFact(
            member,
            character.Name,
            result.PreviousClass,
            result.NewClass,
            result.PreviousLevel,
            result.AgeAdded,
            result.NewAge,
            allUnequipped)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        facts.Add(Snapshot()!);
        return true;
    }
}
