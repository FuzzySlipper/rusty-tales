using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Combat;

/// <summary>When creatures' conditions and the hazards they stand in act outside anyone's action.</summary>
public enum CombatBoundary
{
    RoundStart,
    TurnStart,
    TurnEnd,
}

/// <summary>
/// What happens as a round or turn starts or a turn ends: conditions'
/// each_turn and end_of_turn operations, and persistent fields' triggers.
/// What is still to happen is a list, taken from before each step runs, so a
/// step that waits for a player's choice is followed by the rest and then by
/// the turn or round it belongs to.
/// </summary>
public sealed partial class CombatRunner
{
    private BoundaryProgress? _boundary;

    /// <summary>In an action-slots round, whose turns have ended: they all end at the round's end.</summary>
    private readonly HashSet<Combatant> _endedTurns = [];

    private sealed class BoundaryProgress
    {
        public required CombatBoundary Boundary { get; init; }

        /// <summary>Whose turn it is, or null as a round starts.</summary>
        public Combatant? Actor { get; init; }

        /// <summary>Whether it is a defeated creature's turn (the combat's downed_conditions).</summary>
        public bool Downed { get; init; }

        public required List<CombatBoundaryStep> Steps { get; init; }
    }

    private void RunRoundStart()
    {
        RunBoundary(new BoundaryProgress
        {
            Boundary = CombatBoundary.RoundStart,
            Steps = Everyone
                .Where(member => !member.Defeated && member.Creature.Position is not null)
                .Select(member => new CombatBoundaryStep(member.Id))
                .ToList(),
        });
    }

    private void RunTurnBoundary(CombatBoundary boundary, Combatant actor, bool downed)
    {
        string property = boundary == CombatBoundary.TurnStart ? "each_turn" : "end_of_turn";
        RunBoundary(new BoundaryProgress
        {
            Boundary = boundary,
            Actor = actor,
            Downed = downed,
            Steps =
            [
                .. actor.Creature.Conditions
                    .Where(condition => condition.Json.TryGetProperty(property, out _))
                    .Select(condition => new CombatBoundaryStep(actor.Id, ConditionId: condition.QualifiedId)),
                new CombatBoundaryStep(actor.Id),
            ],
        });
    }

    private void RunBoundary(BoundaryProgress boundary)
    {
        _boundary = boundary;
        while (boundary.Steps.Count > 0)
        {
            CombatBoundaryStep step = boundary.Steps[0];
            boundary.Steps.RemoveAt(0);
            RunBoundaryStep(boundary, step);
        }

        _boundary = null;
    }

    private void RunBoundaryStep(BoundaryProgress boundary, CombatBoundaryStep step)
    {
        Combatant creature = Find(step.CreatureId)!;
        if (creature.Defeated && !boundary.Downed)
        {
            return;
        }

        if (step.ConditionId is string conditionId)
        {
            Definition condition = _rules.Definitions.First(definition => definition.QualifiedId == conditionId);
            string property = boundary.Boundary == CombatBoundary.TurnStart ? "each_turn" : "end_of_turn";
            RunOperations(condition, condition.Json.GetProperty(property), $"$.{property}", ConditionScope(creature, condition), creature, null);
            return;
        }

        if (boundary.Downed || creature.Creature.Position is not Cell at)
        {
            return;
        }

        if (step.FieldId is null)
        {
            // Which fields it stands in is only known once its conditions have acted.
            boundary.Steps.InsertRange(0, _activeFields.Where(field => field.Cells.Contains(at)).Select(field => new CombatBoundaryStep(creature.Id, FieldId: field.Id)));
            return;
        }

        if (_activeFields.FirstOrDefault(field => field.Id == step.FieldId) is ActiveCellFieldState acting)
        {
            (string trigger, string label) = boundary.Boundary switch
            {
                CombatBoundary.RoundStart => ("on_round_start", "round start"),
                CombatBoundary.TurnStart => ("on_turn_start", "turn start"),
                _ => ("on_turn_end", "turn end"),
            };
            RunCellFieldTrigger(acting, creature, at, trigger, label);
        }
    }

    /// <summary>Finishes a boundary a player's choice held up, then the start of the round or the turn it belongs to.</summary>
    private void ResumeBoundary(BoundaryProgress boundary)
    {
        RunBoundary(boundary);
        if (boundary.Actor is not Combatant actor)
        {
            ScheduleRound();
            TakeNextTurn();
        }
        else if (boundary.Boundary == CombatBoundary.TurnStart && !boundary.Downed)
        {
            TakeTurn(actor);
        }
        else
        {
            if (boundary.Boundary == CombatBoundary.TurnStart)
            {
                EndTurn(actor, downed: true);
            }
            else
            {
                CompleteTurnEnd(actor);
            }

            if (IsActionSlotsSchedule && !boundary.Downed)
            {
                _turn = null;
                _activeActor = null;
            }
            else
            {
                FinishCurrentTurn();
            }
        }
    }
}
