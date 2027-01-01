using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Combat;

/// <summary>
/// The move operation, one step at a time. Like an action, a move keeps how
/// far it has got in one place, so a step an opportunity attack or a hazard's
/// own reactions interrupt is finished by the same code.
/// </summary>
public sealed partial class CombatRunner
{
    /// <summary>The move being made now, by the action being resolved.</summary>
    private MovementProgress? _movement;

    private sealed class MovementProgress
    {
        public required Combatant Actor { get; init; }

        public required Combatant Target { get; init; }

        public required Cell Start { get; init; }

        public required Cell Here { get; set; }

        public required decimal Allowed { get; init; }

        public required decimal Within { get; init; }

        public decimal? Beyond { get; init; }

        public required bool Away { get; init; }

        public required bool Escape { get; init; }

        public required HashSet<Cell> Blocked { get; init; }

        /// <summary>The least movement from each cell to the goal, when it finds its own way toward its target.</summary>
        public Dictionary<Cell, int>? ToGoal { get; set; }

        /// <summary>The path a player chose, if one did.</summary>
        public IReadOnlyList<Cell>? Path { get; init; }

        public decimal Spent { get; set; }

        /// <summary>How many steps it has taken, and so the next cell of a chosen path.</summary>
        public int Steps { get; set; }

        /// <summary>The cell it is about to step into, while enemies whose reach it leaves react.</summary>
        public Cell? PendingStep { get; set; }

        /// <summary>The enemies that may react to its steps, and how many have had their chance at this one.</summary>
        public required IReadOnlyList<Combatant> Enemies { get; init; }

        public int EnemiesAsked { get; set; }

        /// <summary>The persistent fields in the cell it has just entered that haven't acted on it yet, or null between steps.</summary>
        public List<string>? Entering { get; set; }

        /// <summary>How many operation lists were running when it began.</summary>
        public required int FrameStart { get; init; }
    }

    /// <summary>
    /// The move operation: the actor spends up to the distance in movement
    /// (1 a cell, or the terrain's cost) stepping toward its target along the
    /// cheapest way round obstacles, stopping once within its "within" (1 by
    /// default) and in sight, or away from it, each step to the open cell
    /// that most increases the distance, stopping once at least "beyond". A
    /// player's chosen path, checked when it was chosen, is followed instead.
    /// Creatures still fighting and impassable terrain block cells. Without a
    /// field it does nothing.
    /// </summary>
    private void Move(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant? target)
    {
        IReadOnlyList<Cell>? chosen = _action?.Path;
        if (chosen is not null)
        {
            _action!.Path = null;
        }

        bool away = operation.TryGetProperty("toward", out JsonElement toward) && toward.GetString() == "away";
        bool escape = away && operation.TryGetProperty("escape", out JsonElement escaping) && escaping.GetBoolean();
        bool ownPath = chosen is { Count: > 0 };
        if (_field is null && escape && !ownPath && target != actor)
        {
            // Without a field there is nowhere to run but away.
            Escape(actor);
            return;
        }

        if (_field is null || (chosen is not null && !ownPath) || actor.Creature.Position is not Cell start)
        {
            return;
        }

        // Only a chosen path can go somewhere without a target to go toward or away from.
        Combatant goal = target ?? actor;
        if (goal.Creature.Position is not Cell goalCell || (goal == actor && !ownPath))
        {
            return;
        }

        decimal authoredDistance = Number(owner, $"{path}.distance", scope);
        decimal allowed = _field.MovementBudgetCells(authoredDistance, _cellSize);
        decimal within = operation.TryGetProperty("within", out _) ? Number(owner, $"{path}.within", scope) : 1;
        decimal? beyond = operation.TryGetProperty("beyond", out _) ? Number(owner, $"{path}.beyond", scope) : null;
        bool provokes = !operation.TryGetProperty("provokes", out JsonElement provoking) || provoking.GetBoolean();
        HashSet<Cell> blocked = BlockedCells(actor);
        ContinueMovement(new MovementProgress
        {
            Actor = actor,
            Target = goal,
            Start = start,
            Here = start,
            Allowed = allowed,
            Within = within,
            Beyond = beyond,
            Away = away,
            Escape = escape,
            Blocked = blocked,
            ToGoal = away || ownPath ? null : CostsToReach(actor, start, goalCell, within, blocked, goal),
            Path = chosen,
            Enemies = provokes ? Everyone.Where(member => member.Side != actor.Side).ToList() : [],
            FrameStart = _operationFrames.Count,
        });
    }

    /// <summary>Takes the rest of a move's steps, starting with any it is partway through.</summary>
    private void ContinueMovement(MovementProgress movement)
    {
        _movement = movement;
        Combatant actor = movement.Actor;
        bool goesOn = movement.Entering is null || EnterCell(movement);
        while (goesOn && !actor.Defeated && (movement.PendingStep ?? NextStep(movement)) is Cell step)
        {
            movement.PendingStep = step;
            LetEnemiesStrike(movement, step);
            if (actor.Defeated)
            {
                break;
            }

            movement.Here = step;
            movement.Spent += _field!.FootprintCost(step, actor.FootprintWidth, actor.FootprintHeight);
            movement.Steps++;
            movement.PendingStep = null;
            movement.EnemiesAsked = 0;
            movement.Entering = _activeFields.Where(field => actor.OccupiedCells(step).Any(c => field.Cells.Contains(c))).Select(field => field.Id).ToList();
            goesOn = EnterCell(movement);
        }

        _movement = null;
        if (movement.Steps > 0)
        {
            actor.Creature.Position = movement.Here;
            Record(new MoveFact(actor.DisplayName, movement.Start, movement.Here, movement.Steps), subject: actor);
        }

        if (movement.Escape && !actor.Defeated && movement.Spent < movement.Allowed && IsEdge(movement.Here)
            && movement.Target.Creature.Position is Cell goal && StepAway(actor, movement.Here, movement.Target, movement.Blocked) is null
            && (movement.Path is null || MovementDestinationAllowed(actor, movement.Here, movement.Target, movement.Within, movement.Beyond, movement.Away)))
        {
            Escape(actor);
        }
    }

    /// <summary>The cell a move goes to next, or null when it has arrived, is stuck or can't afford another step.</summary>
    private Cell? NextStep(MovementProgress movement)
    {
        Combatant actor = movement.Actor;
        int actorW = actor.FootprintWidth;
        int actorH = actor.FootprintHeight;
        Cell? next;
        if (movement.Path is IReadOnlyList<Cell> path)
        {
            next = movement.Steps < path.Count
                && _field!.CanStepFootprint(movement.Here, path[movement.Steps], actorW, actorH, movement.Blocked)
                    ? path[movement.Steps]
                    : null;
        }
        else
        {
            Combatant target = movement.Target;
            Cell goal = target.Creature.Position!.Value;
            int goalW = target.FootprintWidth;
            int goalH = target.FootprintHeight;
            bool arrived = movement.Away
                ? movement.Beyond is decimal far && _field!.FootprintDistance(movement.Here, actorW, actorH, goal, goalW, goalH) >= far
                : _field!.FootprintDistance(movement.Here, actorW, actorH, goal, goalW, goalH) <= movement.Within
                    && _field.CanSeeFootprint(movement.Here, actorW, actorH, goal, goalW, goalH);
            next = arrived
                ? null
                : movement.Away
                    ? StepAway(actor, movement.Here, target, movement.Blocked)
                    : StepToward(actor, movement.Here, movement.ToGoal!, movement.Blocked);
        }

        return next is Cell step && movement.Spent + _field!.FootprintCost(step, actorW, actorH) <= movement.Allowed ? step : null;
    }

    /// <summary>Lets each enemy whose reach the step leaves, and that hasn't had its chance yet, react to it.</summary>
    private void LetEnemiesStrike(MovementProgress movement, Cell step)
    {
        Cell from = movement.Here;
        int actorW = movement.Actor.FootprintWidth;
        int actorH = movement.Actor.FootprintHeight;
        while (movement.EnemiesAsked < movement.Enemies.Count)
        {
            Combatant enemy = movement.Enemies[movement.EnemiesAsked++];
            if (enemy.Defeated || enemy.Creature.Position is not Cell watcher)
            {
                continue;
            }

            React("leaves_reach", enemy, movement.Actor, reaction =>
            {
                decimal reach = reaction.Json.TryGetProperty("reach", out _)
                    ? Number(reaction, "$.reach", new Scope(enemy.Creature, null))
                    : 1;
                return _field!.FootprintDistance(watcher, enemy.FootprintWidth, enemy.FootprintHeight, from, actorW, actorH) <= reach
                    && _field.FootprintDistance(watcher, enemy.FootprintWidth, enemy.FootprintHeight, step, actorW, actorH) > reach;
            });
        }
    }

    /// <summary>
    /// What happens in the cell a move has just entered: its persistent
    /// fields' on_enter operations, then the encounter's floor triggers.
    /// Returns whether the move goes on; one that a field felled or stopped
    /// from acting doesn't.
    /// </summary>
    private bool EnterCell(MovementProgress movement)
    {
        Combatant actor = movement.Actor;
        List<string> entering = movement.Entering!;
        bool stopped = false;
        if (entering.Count > 0 || actor.Creature.Position != movement.Start)
        {
            actor.Creature.Position = movement.Here;
            while (entering.Count > 0 && !actor.Defeated)
            {
                string id = entering[0];
                entering.RemoveAt(0);
                if (_activeFields.FirstOrDefault(field => field.Id == id) is ActiveCellFieldState field)
                {
                    RunCellFieldTrigger(field, actor, movement.Here, "on_enter", "entered");
                }
            }

            actor.Creature.Position = movement.Start;
            stopped = actor.Defeated || HasPreventingCondition(actor);
        }

        movement.Entering = null;
        bool opened = CheckFieldTriggers(actor, movement.Here);
        if (opened && !stopped && movement.ToGoal is not null)
        {
            movement.ToGoal = CostsToReach(actor, movement.Here, movement.Target.Creature.Position!.Value, movement.Within, movement.Blocked, movement.Target);
        }

        return !stopped;
    }

    private bool IsEdge(Cell cell) => cell.X == 0 || cell.Y == 0 || cell.X == _field!.Width - 1 || cell.Y == _field.Height - 1;

    /// <summary>The neighbouring cell on the cheapest way to the goal, the first in neighbour order on a tie, or null if none gets closer.</summary>
    private Cell? StepToward(Combatant actor, Cell here, Dictionary<Cell, int> toGoal, HashSet<Cell> blocked)
    {
        int w = actor.FootprintWidth;
        int h = actor.FootprintHeight;
        int now = toGoal.TryGetValue(here, out int cost) ? cost : int.MaxValue;
        return _field!.Neighbours(here)
            .Where(cell => _field.CanStepFootprint(here, cell, w, h, blocked) && toGoal.ContainsKey(cell))
            .Select(cell => (Cell: cell, Total: _field.FootprintCost(cell, w, h) + toGoal[cell]))
            .Where(entry => entry.Total <= now && toGoal[entry.Cell] < now)
            .OrderBy(entry => entry.Total)
            .Select(entry => (Cell?)entry.Cell)
            .FirstOrDefault();
    }

    /// <summary>The open neighbouring cell that most increases the distance from the goal, or null if none does.</summary>
    private Cell? StepAway(Combatant actor, Cell here, Combatant target, HashSet<Cell> blocked)
    {
        Cell goal = target.Creature.Position!.Value;
        int w = actor.FootprintWidth;
        int h = actor.FootprintHeight;
        int gw = target.FootprintWidth;
        int gh = target.FootprintHeight;
        int now = _field!.FootprintDistance(here, w, h, goal, gw, gh);
        return _field.Neighbours(here)
            .Where(cell => _field.CanStepFootprint(here, cell, w, h, blocked))
            .Select(cell => (Cell: cell, Distance: _field.FootprintDistance(cell, w, h, goal, gw, gh)))
            .Where(entry => entry.Distance > now)
            .OrderByDescending(entry => entry.Distance)
            .Select(entry => (Cell?)entry.Cell)
            .FirstOrDefault();
    }

    private bool CheckFieldTriggers(Combatant actor, Cell at)
    {
        if (_encounter is null || _field is null || !_encounter.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return false;
        }

        bool openedAny = false;
        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            string path = $"$.triggers[{index}]";
            JsonElement atEl = trigger.GetProperty("at");
            if (atEl[0].GetInt32() != at.X || atEl[1].GetInt32() != at.Y)
            {
                index++;
                continue;
            }

            string side = trigger.TryGetProperty("side", out JsonElement sideEl) ? sideEl.GetString()! : "party";
            bool sideMatches = side switch
            {
                "party" => actor.Side == 0,
                "enemies" => actor.Side != 0,
                _ => true,
            };
            if (!sideMatches)
            {
                index++;
                continue;
            }

            bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
            if (once && _firedTriggers.Contains(index))
            {
                index++;
                continue;
            }

            Scope scope = TriggerScope(actor);
            if (trigger.TryGetProperty("when", out _) && !EvaluateBool(_encounter, $"{path}.when", scope))
            {
                index++;
                continue;
            }

            if (once)
            {
                _firedTriggers.Add(index);
            }

            List<Cell> opened = [];
            if (trigger.TryGetProperty("open", out JsonElement openEl))
            {
                foreach (JsonElement cellEl in openEl.EnumerateArray())
                {
                    Cell cell = new(cellEl[0].GetInt32(), cellEl[1].GetInt32());
                    if (_field.OpenCell(cell))
                    {
                        opened.Add(cell);
                        if (!_openedCells.Contains(cell))
                        {
                            _openedCells.Add(cell);
                        }
                    }
                }
            }

            if (trigger.TryGetProperty("set", out JsonElement setMap))
            {
                foreach (JsonProperty prop in setMap.EnumerateObject())
                {
                    string valuePath = $"{path}.set.{prop.Name}";
                    Definition variable = _rules.Reference(_encounter, valuePath);
                    Value value = _evaluator.Evaluate(_rules.Expression(_encounter, valuePath), scope);
                    bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scopeEl) && scopeEl.GetString() == "area";
                    _triggerVariableChanges.Add(new CombatTriggerVariable(variable.Id, areaScoped, value));
                    // Refresh scope so subsequent assignments or later triggers in the same fight see this update.
                    scope = TriggerScope(actor);
                }
            }

            string? eventId = null;
            if (trigger.TryGetProperty("event", out _))
            {
                Definition evt = _rules.Reference(_encounter, $"{path}.event");
                eventId = evt.QualifiedId;
                if (!_triggerEventIds.Contains(eventId))
                {
                    _triggerEventIds.Add(eventId);
                }
            }

            if (opened.Count > 0)
            {
                openedAny = true;
            }

            string? text = trigger.TryGetProperty("text", out JsonElement textEl) ? textEl.GetString() : null;
            Record(new FieldTriggerFact(actor.DisplayName, at, opened, text, eventId), subject: actor);
            index++;
        }

        return openedAny;
    }

    private Scope TriggerScope(Combatant actor)
    {
        Scope baseScope = _setup?.CampaignScope ?? new Scope(actor.Creature, null);
        if (_triggerVariableChanges.Count == 0)
        {
            return baseScope with { Self = actor.Creature };
        }

        Dictionary<string, Value> vars = baseScope.Variables is not null
            ? new Dictionary<string, Value>(baseScope.Variables, StringComparer.Ordinal)
            : new Dictionary<string, Value>(StringComparer.Ordinal);
        Dictionary<string, Value> areaVars = baseScope.AreaVariables is not null
            ? new Dictionary<string, Value>(baseScope.AreaVariables, StringComparer.Ordinal)
            : new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (CombatTriggerVariable change in _triggerVariableChanges)
        {
            if (change.AreaScoped)
            {
                areaVars[change.VariableId] = change.Value;
            }
            else
            {
                vars[change.VariableId] = change.Value;
            }
        }

        return baseScope with
        {
            Self = actor.Creature,
            Variables = vars,
            AreaVariables = areaVars,
        };
    }

    private bool EvaluateBool(Definition owner, string path, Scope scope) =>
        _evaluator.Evaluate(_rules.Expression(owner, path), scope).Boolean;
}
