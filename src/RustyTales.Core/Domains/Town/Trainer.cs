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
                string status = !IsEligible(trainer, character)
                    ? " (ineligible)"
                    : maxLevel is int capLimit && character.Level >= capLimit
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
        if (!IsEligible(trainer, character, dice))
        {
            facts.Add(new RefusedFact($"{character.Name} is not eligible to train at this trainer."));
            return;
        }

        if (IsPastCap(trainer, character))
        {
            facts.Add(new RefusedFact($"{character.Name} is already level {character.Level}; this trainer only trains up to level {trainer.Json.GetProperty("max_level").GetInt32()}."));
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
        CampaignRunner.Located(daysOwner, daysPath, () => checked(State.ElapsedDays + days));
        bool canStop = trainer.Json.TryGetProperty("interruptible", out JsonElement stops) && stops.GetBoolean();
        Lesson lesson = new(trainer, State.Area, character.Id, character.Name, options, days, canStop);
        if (days > 0 && (runner.TimeRefusal ?? runner.UnfinishedRefusal(lesson)) is string refusal)
        {
            facts.Add(new RefusedFact(refusal));
            return;
        }

        if (!runner.Advancement.CanLevel(member, options, dice, facts))
        {
            return;
        }

        CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        facts.Add(new TextFact($"{character.Name} trains for {CampaignRunner.Fact(days)} days and {CampaignRunner.Fact(price)} {currency.Name.ToLowerInvariant()}.") { Rolls = dice.Rolls.Skip(before).ToList() });
        if (canStop)
        {
            // Closed for the lesson, so that something else that opens is seen to need the player.
            Opened.Open = null;
        }

        runner.Undertake(lesson, runner.Calendar.DaysToGameMs(days), dice, facts);
    }

    /// <summary>
    /// The end of a lesson: the level, if the trainee can still take it, and otherwise whatever the trainer
    /// says happens instead. The trainer is then open again, if the party is still there with nothing else to answer.
    /// </summary>
    internal void Conclude(Lesson lesson, decimal leftGameMs, DiceRoller dice, List<PlayFact> facts)
    {
        if (leftGameMs > 0)
        {
            runner.Suspend(lesson, leftGameMs, lesson.Area);
            return;
        }

        int index = State.Party.FindIndex(character => character.Id == lesson.Trainee);
        Character? trainee = index < 0 ? null : State.Party[index];
        bool taught = false;
        if (trainee is not null
            && !RpgScriptReads.IsMemberDown(new CampaignContext(runner, dice, facts), trainee)
            && IsEligible(lesson.Trainer, trainee, dice)
            && !IsPastCap(lesson.Trainer, trainee))
        {
            int before = trainee.Level;
            taught = runner.Advancement.Level(index + 1, [.. lesson.Options], dice, facts, trained: true) || trainee.Level > before;
        }

        if (taught)
        {
            facts.Add(new TextFact($"{lesson.TraineeName}'s training is done. Campaign time: {CampaignRunner.Fact(State.ElapsedDays)} days."));
        }
        else
        {
            facts.Add(new TextFact($"{lesson.TraineeName} can't finish the training."));
            if (lesson.Trainer.Json.TryGetProperty("unfinished_event", out _))
            {
                if (Opened.Open == lesson.Trainer)
                {
                    Opened.Open = null;
                }

                runner.Chain.Run(Rules.Reference(lesson.Trainer, "$.unfinished_event"), dice, facts);
            }
        }

        if (State.Ended || State.Area != lesson.Area)
        {
            if (Opened.Open == lesson.Trainer)
            {
                Opened.Open = null;
            }

            return;
        }

        if (Opened.Open is null && !runner.IsAwaitingInput() && State.Party.Count > 0)
        {
            Opened.Open = lesson.Trainer;
        }

        if (Opened.Open == lesson.Trainer)
        {
            facts.Add(Snapshot()!);
        }
    }

    private static bool IsPastCap(Definition trainer, Character character) =>
        trainer.Json.TryGetProperty("max_level", out JsonElement cap) && cap.TryGetInt32(out int maxLevel) && character.Level >= maxLevel;

    private bool IsEligible(Definition trainer, Character character, DiceRoller? dice = null)
    {
        if (!trainer.Json.TryGetProperty("eligible", out _))
        {
            return true;
        }

        return CampaignRunner.Located(trainer, "$.eligible", () =>
        {
            Evaluator evaluator = new(Rules, dice);
            return evaluator.Evaluate(Rules.Expression(trainer, "$.eligible"), runner.Operations.Scope(character.ToCreature())).Boolean;
        });
    }

    internal bool Reclass(int member, string classId, DiceRoller dice, List<PlayFact> facts, IReadOnlyList<string>? features = null)
    {
        if (Opened.Open is not Definition trainer || member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact("reclass needs an open training event and a party member number: reclass <member> <class> [--feature <id>]."));
            return false;
        }

        if (Rules.Advancement?.Json.TryGetProperty("reclass", out _) != true)
        {
            facts.Add(new RefusedFact("this ruleset does not configure class changes (advancement.reclass)."));
            return false;
        }

        if (!runner.Advancement.ChangeClass(member, classId, new ChangeClassOptions(RequireConfig: true, Features: features), dice, facts, trainer))
        {
            return false;
        }

        facts.Add(Snapshot()!);
        return true;
    }
}
