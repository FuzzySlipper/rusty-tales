using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

public sealed partial class CombatRunner
{
    /// <summary>Returns the first held condition with <c>prevents_actions: true</c>, or null.</summary>
    internal static Definition? PreventingActionCondition(Creature creature) =>
        creature.Conditions.FirstOrDefault(condition =>
            condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) && prevents.GetBoolean());

    /// <summary>
    /// Runs an authored action on the exploration map through the exact same
    /// <see cref="Act"/> / <see cref="Divide"/> / <see cref="Resolve"/> /
    /// <see cref="Run"/> operation pipeline used by modal combat.
    /// </summary>
    internal static IReadOnlyList<CombatFact> ExecuteOnMapAction(
        RuleSet rules,
        Definition combat,
        Combatant actor,
        UseOption use,
        IReadOnlyList<Combatant>? explicitTargets,
        IReadOnlyList<Combatant> side0,
        IReadOnlyList<Combatant> side1,
        DiceRoller dice)
    {
        CombatRunner runner = CreateOnMapRunner(rules, combat, side0, side1, dice);
        runner._turn = actor;
        try
        {
            List<Combatant> targets;
            if (explicitTargets is { Count: > 0 })
            {
                targets = explicitTargets.Where(t => !t.Defeated || use.Action.Json.GetProperty("target").GetString() == "fallen_ally").ToList();
                if (use.Action.Json.TryGetProperty("valid_target", out _))
                {
                    targets = targets.Where(candidate =>
                        runner.PreviewBoolean(use.Action, "$.valid_target", new Scope(actor.Creature, candidate.Creature, use.Parameters, Item: use.ItemCopy)) is true).ToList();
                }
            }
            else
            {
                targets = runner.Targets(actor, use);
            }

            if (targets.Count == 0)
            {
                return [];
            }

            runner.Act(actor, use, targets, alreadyPaid: true, itemAlreadyPaid: true);
            return runner._facts;
        }
        finally
        {
            runner._turn = null;
        }
    }

    /// <summary>
    /// Runs start-of-turn condition countdown (<c>rounds_end: "turn_start"</c>),
    /// <c>each_turn</c> operations, defeat check, and <c>prevents_actions</c> check
    /// for one combatant taking an on-map turn.
    /// </summary>
    internal static (bool CanAct, IReadOnlyList<CombatFact> Facts) BeginOnMapTurn(
        RuleSet rules,
        Definition combat,
        Combatant actor,
        IReadOnlyList<Combatant> side0,
        IReadOnlyList<Combatant> side1,
        DiceRoller dice)
    {
        CombatRunner runner = CreateOnMapRunner(rules, combat, side0, side1, dice);
        runner._turn = actor;
        try
        {
            actor.Creature.Rolled.Clear();
            runner.CountDown(actor, atStart: true);
            foreach (Definition condition in actor.Creature.Conditions.ToList())
            {
                if (condition.Json.TryGetProperty("each_turn", out JsonElement operations))
                {
                    runner.RunOperations(condition, operations, "$.each_turn", ConditionScope(actor, condition), actor, null);
                    runner.CheckDefeated(actor);
                    if (actor.Defeated)
                    {
                        return (false, runner._facts);
                    }
                }
            }

            Definition? preventing = PreventingActionCondition(actor.Creature);
            if (preventing is not null)
            {
                runner.Record(new TurnSkippedFact(actor.DisplayName, preventing.Name.ToLowerInvariant()), subject: actor);
                return (false, runner._facts);
            }

            return (true, runner._facts);
        }
        finally
        {
            runner._turn = null;
        }
    }

    /// <summary>
    /// Runs <c>end_of_turn</c> condition operations, end-of-turn duration
    /// countdown, and defeat check for one combatant finishing an on-map turn.
    /// </summary>
    internal static IReadOnlyList<CombatFact> FinishOnMapTurn(
        RuleSet rules,
        Definition combat,
        Combatant actor,
        IReadOnlyList<Combatant> side0,
        IReadOnlyList<Combatant> side1,
        DiceRoller dice)
    {
        CombatRunner runner = CreateOnMapRunner(rules, combat, side0, side1, dice);
        runner._turn = actor;
        try
        {
            runner.EndTurn(actor);
            return runner._facts;
        }
        finally
        {
            runner._turn = null;
        }
    }

    private static CombatRunner CreateOnMapRunner(
        RuleSet rules,
        Definition combat,
        IReadOnlyList<Combatant> side0,
        IReadOnlyList<Combatant> side1,
        DiceRoller dice)
    {
        foreach (Combatant member in side0)
        {
            member.Side = 0;
            member.Controller = CombatControlMode.Automatic;
        }

        foreach (Combatant member in side1)
        {
            member.Side = 1;
            member.Controller = CombatControlMode.Automatic;
        }

        return new CombatRunner(
            rules,
            combat,
            [new CombatSide("Party", side0), new CombatSide("Enemies", side1)],
            dice,
            encounter: null,
            setup: null,
            initialize: false);
    }
}
