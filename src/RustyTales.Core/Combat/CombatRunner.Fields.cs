using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Combat;

/// <summary>Persistent cell-bound combat field effects (fire/poison/sleep/energy walls and dispel).</summary>
public sealed partial class CombatRunner
{
    private sealed class ActiveCellField
    {
        public required string Id { get; init; }

        public required string Kind { get; init; }

        public required string Name { get; init; }

        public required string OwnerId { get; init; }

        public required int OwnerSide { get; init; }

        public int RemainingRounds { get; set; }

        public required int PlacedRound { get; init; }

        public required List<Cell> Cells { get; init; }

        public required bool BlocksMovement { get; init; }

        public required bool BlocksSight { get; init; }

        public required string Affects { get; init; }

        public required string SourceDefinitionId { get; init; }

        public required string OperationPath { get; init; }

        public string? UseId { get; init; }

        public string? Color { get; init; }

        public string? Fx { get; init; }
    }

    private readonly List<ActiveCellField> _activeFields = [];
    private int _nextFieldSequence;

    private void ApplyPlaceField(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant target, int before)
    {
        string kind = operation.GetProperty("kind").GetString()!;
        string name = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()!
            : kind;
        int rounds = (int)decimal.Truncate(Number(owner, $"{path}.rounds", scope));
        if (rounds < 1)
        {
            return;
        }

        string atMode = operation.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.String
            ? atEl.GetString()!
            : "target";
        Combatant anchorCombatant = atMode == "self" ? actor : target;
        Cell anchor = anchorCombatant.Creature.Position ?? actor.Creature.Position ?? new Cell(0, 0);
        List<Cell> cells = ResolveFieldCells(owner, operation, path, scope, actor, anchor);
        if (cells.Count == 0)
        {
            return;
        }

        bool blocksMovement = operation.TryGetProperty("blocks_movement", out JsonElement blockMoveEl) && blockMoveEl.GetBoolean();
        bool blocksSight = operation.TryGetProperty("blocks_sight", out JsonElement blockSightEl) && blockSightEl.GetBoolean();
        string affects = operation.TryGetProperty("affects", out JsonElement affectsEl) && affectsEl.ValueKind == JsonValueKind.String
            ? affectsEl.GetString()!
            : "all";
        bool replace = !operation.TryGetProperty("replace", out JsonElement replaceEl) || replaceEl.GetBoolean();
        bool applyOnPlace = operation.TryGetProperty("apply_on_place", out JsonElement applyPlaceEl) && applyPlaceEl.GetBoolean();
        string? color = operation.TryGetProperty("color", out JsonElement colorEl) && colorEl.ValueKind == JsonValueKind.String
            ? colorEl.GetString()
            : null;
        string? fx = operation.TryGetProperty("fx", out JsonElement fxEl) && fxEl.ValueKind == JsonValueKind.String
            ? fxEl.GetString()
            : null;

        if (replace && _activeFields.Count > 0)
        {
            HashSet<Cell> placedSet = [.. cells];
            for (int i = _activeFields.Count - 1; i >= 0; i--)
            {
                _activeFields[i].Cells.RemoveAll(cell => placedSet.Contains(cell));
                if (_activeFields[i].Cells.Count == 0)
                {
                    _activeFields.RemoveAt(i);
                }
            }
        }

        _nextFieldSequence++;
        string fieldId = $"field-{_nextFieldSequence.ToString(CultureInfo.InvariantCulture)}";
        string? useId = _operationFrames.LastOrDefault()?.UseId;
        ActiveCellField field = new()
        {
            Id = fieldId,
            Kind = kind,
            Name = name,
            OwnerId = actor.Id,
            OwnerSide = actor.Side,
            RemainingRounds = rounds,
            PlacedRound = _round,
            Cells = cells,
            BlocksMovement = blocksMovement,
            BlocksSight = blocksSight,
            Affects = affects,
            SourceDefinitionId = owner.QualifiedId,
            OperationPath = path,
            UseId = useId,
            Color = color,
            Fx = fx,
        };
        _activeFields.Add(field);
        SyncFieldBlockers();

        Record(new CellFieldPlacedFact(actor.DisplayName, field.Id, field.Kind, field.Name, field.RemainingRounds, cells.ToArray()), before, actor);

        if (applyOnPlace)
        {
            HashSet<Cell> cellSet = [.. cells];
            foreach (Combatant occupant in Everyone.Where(member => !member.Defeated && member.Creature.Position is Cell pos && cellSet.Contains(pos)).ToList())
            {
                RunCellFieldTrigger(field, occupant, occupant.Creature.Position!.Value, "on_enter", "placed");
            }
        }
    }

    private void ApplyDispelField(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant target, int before)
    {
        string? kindFilter = operation.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
            ? kindEl.GetString()
            : null;
        bool dispelAll = operation.TryGetProperty("all", out JsonElement allEl) && allEl.GetBoolean();
        string ownerFilter = operation.TryGetProperty("owner_side", out JsonElement sideEl) && sideEl.ValueKind == JsonValueKind.String
            ? sideEl.GetString()!
            : "any";

        HashSet<Cell>? area = null;
        if (!dispelAll)
        {
            string atMode = operation.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.String
                ? atEl.GetString()!
                : "target";
            Combatant anchorCombatant = atMode == "self" ? actor : target;
            Cell anchor = anchorCombatant.Creature.Position ?? actor.Creature.Position ?? new Cell(0, 0);
            int radius = operation.TryGetProperty("radius", out _)
                ? Math.Max(0, (int)decimal.Truncate(Number(owner, $"{path}.radius", scope)))
                : 0;
            area = SquareCells(anchor, radius);
        }

        List<string> removedNames = [];
        List<Cell> clearedCells = [];
        for (int i = 0; i < _activeFields.Count;)
        {
            ActiveCellField field = _activeFields[i];
            if (!MatchesDispelFilter(field, kindFilter, ownerFilter, actor.Side))
            {
                i++;
                continue;
            }

            List<Cell> matchedCells = area is null
                ? field.Cells.ToList()
                : field.Cells.Where(area.Contains).ToList();
            if (matchedCells.Count == 0)
            {
                i++;
                continue;
            }

            removedNames.Add(field.Name);
            clearedCells.AddRange(matchedCells);
            foreach (Cell cell in matchedCells)
            {
                field.Cells.Remove(cell);
            }

            if (field.Cells.Count == 0)
            {
                _activeFields.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }

        if (clearedCells.Count > 0)
        {
            SyncFieldBlockers();
        }

        Record(new CellFieldDispelledFact(actor.DisplayName, removedNames, clearedCells.Distinct().OrderBy(c => c.Y).ThenBy(c => c.X).ToArray()), before, actor);
    }

    private static bool MatchesDispelFilter(ActiveCellField field, string? kindFilter, string ownerFilter, int actorSide)
    {
        if (kindFilter is not null && !string.Equals(field.Kind, kindFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ownerFilter switch
        {
            "enemy" => field.OwnerSide != actorSide,
            "ally" => field.OwnerSide == actorSide,
            _ => true,
        };
    }

    private List<Cell> ResolveFieldCells(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Cell anchor)
    {
        HashSet<Cell> raw = [];
        if (operation.TryGetProperty("cells", out JsonElement cellsEl) && cellsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement pair in cellsEl.EnumerateArray())
            {
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2)
                {
                    int dx = pair[0].GetInt32();
                    int dy = pair[1].GetInt32();
                    raw.Add(new Cell(anchor.X + dx, anchor.Y + dy));
                }
            }
        }
        else
        {
            int radius = operation.TryGetProperty("radius", out _)
                ? Math.Max(0, (int)decimal.Truncate(Number(owner, $"{path}.radius", scope)))
                : 0;
            string shape = operation.TryGetProperty("shape", out JsonElement shapeEl) && shapeEl.ValueKind == JsonValueKind.String
                ? shapeEl.GetString()!
                : "square";

            if (shape == "cross")
            {
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        if (Math.Abs(dx) + Math.Abs(dy) <= radius)
                        {
                            raw.Add(new Cell(anchor.X + dx, anchor.Y + dy));
                        }
                    }
                }
            }
            else if (shape == "line")
            {
                Cell actorPos = actor.Creature.Position ?? anchor;
                int vx = anchor.X - actorPos.X;
                int vy = anchor.Y - actorPos.Y;
                // Perpendicular wall across the caster->target axis (defaults to vertical/horizontal cleanly).
                (int stepX, int stepY) = Math.Abs(vx) >= Math.Abs(vy) ? (0, 1) : (1, 0);
                for (int d = -radius; d <= radius; d++)
                {
                    raw.Add(new Cell(anchor.X + (stepX * d), anchor.Y + (stepY * d)));
                }
            }
            else
            {
                raw = SquareCells(anchor, radius);
            }
        }

        IEnumerable<Cell> filtered = _field is null ? raw : raw.Where(_field.Contains);
        return filtered.OrderBy(cell => cell.Y).ThenBy(cell => cell.X).ToList();
    }

    private static HashSet<Cell> SquareCells(Cell anchor, int radius)
    {
        HashSet<Cell> result = [];
        for (int dy = -radius; dy <= radius; dy++)
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                result.Add(new Cell(anchor.X + dx, anchor.Y + dy));
            }
        }

        return result;
    }

    /// <summary>
    /// Runs matching persistent field <c>on_enter</c> operations when <paramref name="actor"/> steps into <paramref name="at"/>.
    /// Returns true if the actor is defeated or prevented from continuing movement.
    /// </summary>
    private bool TriggerCellFieldsOnEnter(Combatant actor, Cell at)
    {
        if (_activeFields.Count == 0 || actor.Defeated)
        {
            return false;
        }

        Cell? previous = actor.Creature.Position;
        actor.Creature.Position = at;
        try
        {
            foreach (ActiveCellField field in _activeFields.ToList())
            {
                if (actor.Defeated)
                {
                    break;
                }

                if (field.Cells.Contains(at))
                {
                    RunCellFieldTrigger(field, actor, at, "on_enter", "entered");
                }
            }
        }
        finally
        {
            actor.Creature.Position = previous;
        }

        return actor.Defeated || HasPreventingCondition(actor);
    }

    private void TriggerCellFieldsOnRoundStart()
    {
        if (_activeFields.Count == 0)
        {
            return;
        }

        foreach (Combatant occupant in Everyone.Where(member => !member.Defeated && member.Creature.Position is not null).ToList())
        {
            Cell pos = occupant.Creature.Position!.Value;
            foreach (ActiveCellField field in _activeFields.ToList())
            {
                if (occupant.Defeated)
                {
                    break;
                }

                if (field.Cells.Contains(pos))
                {
                    RunCellFieldTrigger(field, occupant, pos, "on_round_start", "round start");
                }
            }
        }
    }

    private void TriggerCellFieldsOnTurnStart(Combatant actor)
    {
        if (_activeFields.Count == 0 || actor.Defeated || actor.Creature.Position is not Cell pos)
        {
            return;
        }

        foreach (ActiveCellField field in _activeFields.ToList())
        {
            if (actor.Defeated)
            {
                break;
            }

            if (field.Cells.Contains(pos))
            {
                RunCellFieldTrigger(field, actor, pos, "on_turn_start", "turn start");
            }
        }
    }

    private void TriggerCellFieldsOnTurnEnd(Combatant actor)
    {
        if (_activeFields.Count == 0 || actor.Defeated || actor.Creature.Position is not Cell pos)
        {
            return;
        }

        foreach (ActiveCellField field in _activeFields.ToList())
        {
            if (actor.Defeated)
            {
                break;
            }

            if (field.Cells.Contains(pos))
            {
                RunCellFieldTrigger(field, actor, pos, "on_turn_end", "turn end");
            }
        }
    }

    private void TickCellFieldsAtRoundEnd()
    {
        if (_activeFields.Count == 0)
        {
            return;
        }

        bool changed = false;
        for (int i = 0; i < _activeFields.Count;)
        {
            ActiveCellField field = _activeFields[i];
            if (field.PlacedRound >= _round)
            {
                i++;
                continue;
            }

            field.RemainingRounds--;
            if (field.RemainingRounds > 0)
            {
                i++;
                continue;
            }

            _activeFields.RemoveAt(i);
            changed = true;
            Record(new CellFieldExpiredFact(field.Id, field.Kind, field.Name));
        }

        if (changed)
        {
            SyncFieldBlockers();
        }
    }

    private void RunCellFieldTrigger(ActiveCellField field, Combatant occupant, Cell at, string propertyName, string triggerLabel)
    {
        if (occupant.Defeated || !FieldAffects(field, occupant))
        {
            return;
        }

        Definition? owner = _rules.Definitions.FirstOrDefault(definition => definition.QualifiedId == field.SourceDefinitionId);
        if (owner is null)
        {
            return;
        }

        JsonElement opElement = JsonAtPath(owner.Json, field.OperationPath);
        if (opElement.ValueKind != JsonValueKind.Object
            || !opElement.TryGetProperty(propertyName, out JsonElement operations)
            || operations.ValueKind != JsonValueKind.Array
            || operations.GetArrayLength() == 0)
        {
            return;
        }

        Combatant source = Find(field.OwnerId) ?? occupant;
        IReadOnlyDictionary<string, CompiledExpression>? useParameters = field.UseId is string useId
            ? FindUseById(useId)?.Use.Parameters
            : null;
        Record(new CellFieldTriggeredFact(occupant.DisplayName, field.Id, field.Kind, field.Name, at, triggerLabel), subject: source, targets: [occupant]);
        RunOperations(owner, operations, $"{field.OperationPath}.{propertyName}", new Scope(source.Creature, occupant.Creature, useParameters), source, occupant, source);
        CheckDefeated(occupant);
    }

    private static bool FieldAffects(ActiveCellField field, Combatant occupant)
    {
        return field.Affects switch
        {
            "enemies" => occupant.Side != field.OwnerSide,
            "allies" => occupant.Side == field.OwnerSide,
            _ => true,
        };
    }

    private static bool HasPreventingCondition(Combatant actor)
    {
        return actor.Creature.Conditions.Any(condition =>
            condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) && prevents.GetBoolean());
    }

    private void SyncFieldBlockers()
    {
        if (_field is null)
        {
            return;
        }

        _field.SetFieldBlockers(
            _activeFields.Where(field => field.BlocksMovement).SelectMany(field => field.Cells),
            _activeFields.Where(field => field.BlocksSight).SelectMany(field => field.Cells));
    }

    private List<ActiveCellFieldState> CaptureActiveFields()
    {
        return _activeFields.Select(field => new ActiveCellFieldState(
            field.Id,
            field.Kind,
            field.Name,
            field.OwnerId,
            field.OwnerSide,
            field.RemainingRounds,
            field.PlacedRound,
            field.Cells.ToArray(),
            field.BlocksMovement,
            field.BlocksSight,
            field.Affects,
            field.SourceDefinitionId,
            field.OperationPath,
            field.UseId,
            field.Color,
            field.Fx)).ToList();
    }

    private void RestoreActiveFields(CombatContinuationState state)
    {
        _activeFields.Clear();
        _nextFieldSequence = state.NextFieldSequence;
        if (state.ActiveFields is { Count: > 0 })
        {
            foreach (ActiveCellFieldState saved in state.ActiveFields)
            {
                _activeFields.Add(new ActiveCellField
                {
                    Id = saved.Id,
                    Kind = saved.Kind,
                    Name = saved.Name,
                    OwnerId = saved.OwnerId,
                    OwnerSide = saved.OwnerSide,
                    RemainingRounds = saved.RemainingRounds,
                    PlacedRound = saved.PlacedRound,
                    Cells = saved.Cells.ToList(),
                    BlocksMovement = saved.BlocksMovement,
                    BlocksSight = saved.BlocksSight,
                    Affects = saved.Affects,
                    SourceDefinitionId = saved.SourceDefinitionId,
                    OperationPath = saved.OperationPath,
                    UseId = saved.UseId,
                    Color = saved.Color,
                    Fx = saved.Fx,
                });
            }
        }

        SyncFieldBlockers();
    }

    private IReadOnlyList<CellFieldObservation> ObserveActiveFields()
    {
        return _activeFields.Count == 0
            ? []
            : _activeFields.Select(field => new CellFieldObservation(
                field.Id,
                field.Kind,
                field.Name,
                field.OwnerId,
                field.OwnerSide,
                field.RemainingRounds,
                field.Cells.ToArray(),
                field.BlocksMovement,
                field.BlocksSight,
                field.Affects,
                field.Color,
                field.Fx)).ToArray();
    }
}
