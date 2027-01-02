using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

public sealed partial class CombatRunner
{
    private int _maxRounds;
    private int _round;
    private bool _started;
    private bool _roundOpen;
    private bool _turnPrepared;
    private int _turnIndex;
    private List<Combatant> _order = [];
    private HashSet<Combatant> _tookTurns = [];
    private CombatPhase _phase = CombatPhase.NotStarted;
    private CombatDecision? _pendingDecision;
    private Combatant? _activeActor;
    private UseOption? _pendingTargetUse;
    private Combatant? _pendingTargetActor;
    private List<Combatant> _pendingTargetCandidates = [];
    private int? _pendingTargetCap;
    private decimal? _pendingTargetBudget;
    private Definition? _pendingTargetSpell;
    private int _pendingTargetSpellPower = 1;
    private int _pendingTargetSpellMaxPower = 1;
    private int? _pendingTargetRollStart;
    private IReadOnlyList<DiceRoll> _pendingTargetRolls = [];
    private bool _pendingTargetRollsRestored;
    private string? _lastActorId;
    private readonly Dictionary<Creature, Combatant> _previewOwners = [];

    /// <summary>Current phase without advancing the fight.</summary>
    public CombatPhase Phase => _phase;

    /// <summary>Current round; zero means the opening setup has not started a round.</summary>
    public int Round => _round;

    /// <summary>The actor whose turn is active, if a turn is in progress.</summary>
    public Combatant? ActiveActor => _activeActor;

    /// <summary>The pending decision, if a manual or optional controller must answer.</summary>
    public CombatDecision? PendingDecision => _pendingDecision;

    /// <summary>The one live state owner exposes its current fact list read-only.</summary>
    public IReadOnlyList<CombatFact> Facts => _facts;

    private void AssignStableIds()
    {
        HashSet<string> used = new(StringComparer.Ordinal);
        for (int side = 0; side < _sides.Count; side++)
        {
            for (int index = 0; index < _sides[side].Members.Count; index++)
            {
                Combatant member = _sides[side].Members[index];
                string candidate = string.IsNullOrWhiteSpace(member.Id) ? $"side-{side + 1}-member-{index + 1}" : member.Id;
                string stable = candidate;
                int suffix = 2;
                while (!used.Add(stable))
                {
                    stable = $"{candidate}-{suffix++}";
                }

                member.Id = stable;
            }
        }
    }

    /// <summary>Starts a live owner and advances only through automatic work.</summary>
    public CombatObservation Start(int maxRounds)
    {
        if (_started)
        {
            return Observe();
        }

        if (maxRounds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRounds), "A combat needs at least one round.");
        }

        _maxRounds = maxRounds;
        InitializeCombat();
        _started = true;
        _phase = CombatPhase.Advancing;
        return Advance();
    }

    public CombatObservation Start() => Start(RoundLimit(_combat));

    private void InitializeCombat()
    {
        if (_combatInitialized)
        {
            return;
        }

        InitializeOriginalSides();
        foreach (Combatant combatant in Everyone)
        {
            CheckDefeated(combatant);
        }

        RollSurprise();
        SetCombatMoment(0);
        foreach (Combatant combatant in Everyone)
        {
            Refill(combatant);
        }

        _combatInitialized = true;
    }

    public CombatObservation Advance()
    {
        if (!_started)
        {
            return Start();
        }

        try
        {
            while (_phase is CombatPhase.Advancing)
            {
                if (RaiseFalls())
                {
                    continue;
                }

                if (OwedMs is not null)
                {
                    if (!PlayOwedTime())
                    {
                        break;
                    }

                    continue;
                }

                int? winner = Winner();
                if (winner is not null || StandingSides() <= 1 || (_round >= _maxRounds && !_roundOpen))
                {
                    // A round of simultaneous turns passes whole, even when it ends the fight.
                    if (_plan is { Stage: not RoundPlanStage.Over } plan)
                    {
                        EndPlan(plan);
                        continue;
                    }

                    EndCombat(winner);
                    break;
                }

                if (!_roundOpen)
                {
                    BeginRound();
                    if (_phase == CombatPhase.Ended)
                    {
                        break;
                    }
                }

                TakeNextTurn();
            }
        }
        catch (CombatSuspendedException)
        {
            // The optional decision has already committed every value needed
            // to resume. Observation itself is side-effect free.
        }

        return Observe();
    }

    public CombatObservation Observe()
    {
        return new CombatObservation(
            _phase,
            _round,
            _activeActor?.Id,
            _pendingDecision,
            Winner(),
            _fledSide,
            _facts.ToList(),
            Everyone.Select(member => new CombatantObservation(
                member.Id,
                member.DisplayName,
                member.Side,
                member.Controller,
                member.Defeated,
                member.Escaped,
                member.SurprisedRounds,
                member.Creature.Position,
                member.Budget.ToDictionary(entry => entry.Key, entry => entry.Value),
                member.Creature.Tracks.ToDictionary(entry => entry.Key, entry => entry.Value.Current),
                member.Group,
                member.Row,
                member.Identified,
                member.Creature.Template?.QualifiedId,
                member.Summoned,
                member.Creature.Conditions.Count == 0
                    ? null
                    : member.Creature.Conditions.Select(condition => condition.QualifiedId).ToList(),
                member.Depth,
                member.Board,
                _evaluator.AllLocationDefenses(member.Creature, _combat),
                member.OriginalSide >= 0 ? member.OriginalSide : member.Side,
                member.ActiveTransform?.Form.QualifiedId,
                member.FootprintWidth,
                member.FootprintHeight,
                member.Creature.Conditions.Count == 0
                    ? null
                    : member.Creature.Conditions.Select(condition => string.IsNullOrWhiteSpace(condition.Name) ? condition.QualifiedId : condition.Name).ToList())).ToList(),
            _lastBehaviorTrace is null || !CollectBehaviorTraces ? null : _lastBehaviorTrace) with
        {
            BehaviorTraces = CollectBehaviorTraces ? _behaviorTraces.ToArray() : [],
            OpenedCells = _openedCells.ToArray(),
            ActiveFields = ObserveActiveFields(),
            TimeStop = _timeStop,
            Lighting = _combatLighting,
            Clock = ObserveClock(),
            ScheduledSlots = ObserveScheduledSlots(),
            CombatantOrders = ObserveCombatantOrders(),
            TimedEffects = ObserveTimedEffects(),
            Plan = ObservePlan(),
            SurrenderedSide = _surrenderedSide,
            InPlace = _inPlace,
            WorldOrigin = _worldOrigin,
            CellSize = _cellSize,
            CanDisengage = CanSideZeroDisengage(),
            Field = ObserveField(),
        };
    }

    private CombatFieldObservation? ObserveField()
    {
        if (_field is null)
        {
            return null;
        }

        List<CombatTerrainObservation> terrain = _field.Terrain
            .OrderBy(entry => entry.Key.Y)
            .ThenBy(entry => entry.Key.X)
            .Select(entry => new CombatTerrainObservation(
                entry.Key,
                entry.Value.Key,
                entry.Value.Name,
                entry.Value.Passable,
                entry.Value.Cost,
                entry.Value.BlocksSight))
            .ToList();
        List<CombatBlockedEdgeObservation> edges = _field.BlockedEdges
            .OrderBy(entry => entry.Key.From.Y)
            .ThenBy(entry => entry.Key.From.X)
            .ThenBy(entry => entry.Key.To.Y)
            .ThenBy(entry => entry.Key.To.X)
            .Select(entry => new CombatBlockedEdgeObservation(
                entry.Key.From,
                entry.Key.To,
                entry.Value.BlocksMovement,
                entry.Value.BlocksSight))
            .ToList();
        List<CombatFloorLevelObservation>? floorLevels = _field.HasMultiStory
            ? _field.FloorHeights
                .OrderBy(entry => entry.Key.Floor)
                .ThenBy(entry => entry.Key.Y)
                .ThenBy(entry => entry.Key.X)
                .Select(entry => new CombatFloorLevelObservation(entry.Key, entry.Value))
                .ToList()
            : null;
        List<CombatVerticalLinkObservation>? verticalLinks = _field.VerticalLinks.Count > 0
            ? _field.VerticalLinks
                .OrderBy(entry => entry.Key.Floor)
                .ThenBy(entry => entry.Key.Y)
                .ThenBy(entry => entry.Key.X)
                .SelectMany(entry => entry.Value.Select(to => new CombatVerticalLinkObservation(entry.Key, to)))
                .ToList()
            : null;
        return new CombatFieldObservation(
            _field.Width,
            _field.Height,
            _field.Zones,
            _field.Diagonal,
            terrain,
            edges,
            _field.MovementUnit,
            _field.StrideMetres,
            _field.StrideCells,
            floorLevels,
            verticalLinks);
    }

    public bool SetController(string actorId, CombatControlMode mode)
    {
        Combatant? actor = Find(actorId);
        if (actor is null)
        {
            return false;
        }

        actor.Controller = mode;
        if (_pendingDecision is not null && _pendingDecision.ActorId == actorId && mode == CombatControlMode.Automatic && _phase == CombatPhase.AwaitingInterrupt)
        {
            try
            {
                SubmitDecision(new CombatCommand.Decide(_pendingDecision.Id));
            }
            catch (CombatSuspendedException)
            {
                // A nested optional choice remains visible to the caller.
            }

            return true;
        }

        if (_plan is { Stage: RoundPlanStage.Ordering } && _pendingDecision?.ActorId == actorId && mode == CombatControlMode.Automatic)
        {
            PassOver();
            return true;
        }

        if (_pendingDecision is not null && _pendingDecision.ActorId == actorId && mode == CombatControlMode.Automatic)
        {
            try
            {
                if (_pendingTargetUse is not null && _pendingTargetActor == actor)
                {
                    ResolveCommittedTargetsAutomatically(actor);
                }
                else
                {
                    _pendingDecision = null;
                    ResolveAutomaticTurn(actor);
                }
            }
            catch (CombatSuspendedException)
            {
                // The automatic takeover may expose an optional reaction or
                // post-roll choice. Its committed operation remains live.
                return true;
            }

            if (_phase == CombatPhase.AwaitingInterrupt)
            {
                return true;
            }

            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            Advance();
        }

        return true;
    }

    /// <summary>
    /// Resolves one currently waiting manual actor's turn with the automatic
    /// resolver, without changing that actor's controller. This is the
    /// temporary assist used by the CLI; a persistent controller change still
    /// goes through <see cref="SetController"/>.
    /// </summary>
    public CombatCommandResult StepAutomaticTurn(string actorId)
    {
        if (_phase is not CombatPhase.AwaitingAction
            || _activeActor is null
            || _activeActor.Id != actorId
            || _activeActor.Controller != CombatControlMode.Manual)
        {
            return CombatCommandResult.Refused("That manual actor is not waiting for an automatic turn.", Observe());
        }

        Combatant actor = _activeActor;
        if (_plan is RoundPlan plan)
        {
            plan.LeftToThemselves.Add(actorId);
            return CombatCommandResult.AcceptedResult(PassOver());
        }

        CombatControlMode controller = actor.Controller;
        try
        {
            actor.Controller = CombatControlMode.Automatic;
            if (_pendingTargetUse is not null && _pendingTargetActor == actor)
            {
                ResolveCommittedTargetsAutomatically(actor);
            }
            else
            {
                _pendingDecision = null;
                ResolveAutomaticTurn(actor);
            }

            if (_phase == CombatPhase.AwaitingInterrupt)
            {
                actor.Controller = controller;
                return CombatCommandResult.AcceptedResult(Observe());
            }

            // Advance while the actor is still manual. Otherwise the normal
            // automatic advance path can immediately run this actor again or
            // consume the rest of the fight before the temporary assist ends.
            actor.Controller = controller;
            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return CombatCommandResult.AcceptedResult(Advance());
        }
        catch (CombatSuspendedException)
        {
            // The optional decision owns the committed continuation. Keep it
            // visible to the caller while restoring the actor's controller.
            actor.Controller = controller;
            return CombatCommandResult.AcceptedResult(Observe());
        }
        finally
        {
            actor.Controller = controller;
        }
    }

    private void ResolveCommittedTargetsAutomatically(Combatant actor)
    {
        if (_pendingTargetUse is not UseOption use
            || _pendingTargetActor != actor
            || (_pendingTargetCap is null && _pendingTargetBudget is null))
        {
            return;
        }

        int? cap = _pendingTargetCap;
        decimal? budget = _pendingTargetBudget;
        List<Combatant> candidates = _pendingTargetCandidates.ToList();
        Definition? committedSpell = _pendingTargetSpell;
        int committedPower = _pendingTargetSpellPower;
        int committedMaxPower = _pendingTargetSpellMaxPower;
        int? rollsBefore = _pendingTargetRollStart;
        bool restoredRolls = _pendingTargetRollsRestored;
        IReadOnlyList<DiceRoll>? committedRolls = restoredRolls ? _pendingTargetRolls : null;
        ClearPendingTargetSelection();
        _pendingDecision = null;
        using (UseSpell(committedSpell, committedPower, committedMaxPower))
        {
            ResolveChosenAction(
                actor,
                use,
                candidates,
                path: null,
                alreadyPaid: true,
                committedMaxTargets: cap,
                committedTargetBudget: budget,
                rollsBefore: restoredRolls ? null : rollsBefore,
                committedRolls: committedRolls,
                explicitTargets: false);
        }

        ResolveAutomaticTurn(actor);
    }

    public CombatCommandResult Submit(CombatCommand command)
    {
        if (_phase is CombatPhase.NotStarted)
        {
            return CombatCommandResult.Refused("Combat has not started.", Observe());
        }

        if (command is CombatCommand.Surrender surrender)
        {
            if (_phase is CombatPhase.Ended)
            {
                return CombatCommandResult.Refused("Combat has already ended.", Observe());
            }

            if (surrender.Side == 0 && !CanSideZeroVoluntarilySurrender())
            {
                return CombatCommandResult.Refused("Surrender is not permitted in this fight.", Observe());
            }

            if (!SurrenderSide(surrender.Side))
            {
                return CombatCommandResult.Refused($"Side {surrender.Side} cannot surrender.", Observe());
            }

            return CombatCommandResult.AcceptedResult(Observe());
        }

        if (command is CombatCommand.Disengage disengage)
        {
            if (_phase is CombatPhase.Ended)
            {
                return CombatCommandResult.Refused("Combat has already ended.", Observe());
            }

            if (disengage.Side == 0 && !CanSideZeroDisengage())
            {
                return CombatCommandResult.Refused("Disengaging is not permitted in this fight.", Observe());
            }

            if (!DisengageSide(disengage.Side))
            {
                return CombatCommandResult.Refused($"Side {disengage.Side} cannot disengage.", Observe());
            }

            return CombatCommandResult.AcceptedResult(Observe());
        }

        if (command is CombatCommand.Decide decision)
        {
            if (_phase is not CombatPhase.AwaitingInterrupt || _pendingDecision is null)
            {
                return CombatCommandResult.Refused("Combat is not waiting for an interrupt decision.", Observe());
            }

            try
            {
                return SubmitDecision(decision);
            }
            catch (CombatSuspendedException)
            {
                // A reaction or post-roll can itself expose one nested
                // decision. The outer answer remains accepted exactly once.
                return CombatCommandResult.AcceptedResult(Observe());
            }
        }

        if (_phase is not CombatPhase.AwaitingAction || _pendingDecision is null)
        {
            return CombatCommandResult.Refused("Combat is not waiting for an action command.", Observe());
        }

        if (_plan is RoundPlan plan)
        {
            return SubmitToPlan(plan, command);
        }

        if (command is CombatCommand.TakeBack or CombatCommand.Ready)
        {
            return Refused("Orders are only given, and taken back, in simultaneous turns.");
        }

        if (_pendingTargetUse is not null && command is CombatCommand.EndTurn)
        {
            return Refused("Choose the committed action's targets before ending the turn.");
        }

        try
        {
            return command switch
            {
                CombatCommand.EndTurn end => SubmitEndTurn(end),
                CombatCommand.UseAction use => SubmitAction(use),
                _ => CombatCommandResult.Refused("The combat command is not supported.", Observe()),
            };
        }
        catch (CombatSuspendedException)
        {
            return CombatCommandResult.AcceptedResult(Observe());
        }
    }

    private CombatCommandResult SubmitEndTurn(CombatCommand.EndTurn command)
    {
        if (!IsActiveActor(command.ActorId))
        {
            return Refused("That actor does not own the pending turn.");
        }

        FinishCurrentTurn();
        _phase = CombatPhase.Advancing;
        return CombatCommandResult.AcceptedResult(Advance());
    }

    /// <summary>A use a command asks for, found and checked against the choices its actor has.</summary>
    /// <param name="Candidates">Every target the use could be given.</param>
    /// <param name="FreeMove">Whether it is only a move along the command's path, at no one.</param>
    private sealed record CheckedUse(UseOption Use, CombatActionChoice Choice, List<Combatant> Targets, List<Combatant> Candidates, bool FreeMove, bool AreaCellAim = false);

    /// <summary>
    /// Checks <paramref name="command"/> against <paramref name="decision"/>, what <paramref name="actor"/> can do now,
    /// changing nothing and rolling nothing. Returns why it can't be done, or null and the use. What power a spell is
    /// cast at, and so how far it can move someone, is left to whoever commits it.
    /// </summary>
    private string? CheckUse(Combatant actor, CombatDecision decision, CombatCommand.UseAction command, out CheckedUse? result)
    {
        result = null;
        CombatActionChoice? choice = decision.Actions.FirstOrDefault(candidate => candidate.Id == command.ActionId);
        if (choice is null)
        {
            List<CombatActionChoice> byActionId = decision.Actions
                .Where(candidate => candidate.ActionId == command.ActionId)
                .ToList();
            if (byActionId.Count > 1)
            {
                List<CombatActionChoice> distinct = byActionId
                    .GroupBy(candidate => (candidate.Name, candidate.ItemId, candidate.SpellId))
                    .Select(group => group.First())
                    .ToList();
                // Prefer weapon/item-backed uses over innate unarmed fallbacks (e.g., Long sword over Punch).
                List<CombatActionChoice> itemBacked = distinct
                    .Where(candidate => candidate.IsEquipmentUse || candidate.ItemId is not null)
                    .ToList();
                if (itemBacked.Count > 0)
                {
                    distinct = itemBacked;
                }

                if (distinct.Count > 1)
                {
                    string options = string.Join(", ", distinct.Select(candidate => $"{candidate.Name} ({candidate.Id})"));
                    return $"Action '{command.ActionId}' is ambiguous for {actor.Name}: {options}. Specify an exact choice id.";
                }

                choice = distinct.FirstOrDefault();
            }
            else
            {
                choice = byActionId.FirstOrDefault();
            }
        }
        if (choice is null)
        {
            return $"Action '{command.ActionId}' is not a legal action for {actor.Name}.";
        }

        UseOption? use = FindUse(actor, choice.Id);
        if (use is null)
        {
            return "That action is no longer available to the active actor.";
        }

        // A pure movement action with an explicit path to any reachable cell needs no enemy target.
        bool freeMove = choice.IsMoveAction
            && command.Path is not null
            && command.Path.Count > 0
            && (command.TargetIds.Count == 0 || (command.TargetIds.Count == 1 && command.TargetIds[0] == actor.Id));
        bool areaCellAim = false;
        List<Combatant> candidates = [];
        List<Combatant> targets = [];
        if (freeMove)
        {
            targets.Add(actor);
        }
        else if (HasAreaShape(use) && _field is not null && (command.TargetCell is not null || (command.TargetIds.Count == 0 && ResolveAreaSpec(actor, use, preview: true)?.Origin == "self")))
        {
            ResolvedAreaSpec areaSpec = ResolveAreaSpec(actor, use, preview: true)!;
            if (actor.Creature.Position is not Cell casterCell)
            {
                return $"{actor.Name} has no position on the combat field.";
            }

            Cell aimCell = command.TargetCell ?? casterCell;
            if (!_field.Contains(aimCell))
            {
                return $"Target cell ({aimCell.X}, {aimCell.Y}) is outside the combat field.";
            }

            if (areaSpec.Origin == "self" && areaSpec.Shape is "radius" or "circle" or "square")
            {
                if (command.TargetCell is Cell explicitSelfCell && explicitSelfCell != casterCell)
                {
                    return $"{use.Name} is centered on {actor.Name} and cannot be aimed at another cell.";
                }
            }
            else if (areaSpec.Origin != "self")
            {
                if (PreviewRange(actor, use) is decimal maxRange && _field.Distance(casterCell, aimCell) > maxRange)
                {
                    return $"Target cell ({aimCell.X}, {aimCell.Y}) is out of range for {use.Name}.";
                }

                if (!_field.CanSee(casterCell, aimCell))
                {
                    return $"{actor.Name} cannot see target cell ({aimCell.X}, {aimCell.Y}).";
                }
            }

            areaCellAim = true;
            foreach (CombatTargetChoice offered in choice.Targets)
            {
                if (Find(offered.Id) is Combatant candidate)
                {
                    candidates.Add(candidate);
                }
            }
        }
        else
        {
            string targetKind = use.Action.Json.GetProperty("target").GetString()!;
            bool hasMaximumTargets = HasTargetCap(use.Action);
            bool hasPortions = use.Action.Json.TryGetProperty("portions", out _);
            if (!hasMaximumTargets
                && !hasPortions
                && targetKind is not ("all_enemies" or "all_allies" or "enemy_group" or "ally_group")
                && command.TargetIds.Count != 1)
            {
                return $"Action '{use.Name}' accepts exactly one target.";
            }

            if (hasPortions && choice.PortionCount is int portionCount && command.TargetIds.Count > portionCount)
            {
                return $"Action '{use.Name}' has only {portionCount} portion{(portionCount == 1 ? "" : "s")}; choose at most one target per portion.";
            }

            foreach (CombatTargetChoice offered in choice.Targets)
            {
                Combatant? candidate = Find(offered.Id);
                if (candidate is null)
                {
                    return $"Target '{offered.Id}' is no longer in the combat.";
                }

                candidates.Add(candidate);
            }

            foreach (string targetId in command.TargetIds)
            {
                Combatant? target = candidates.FirstOrDefault(candidate => candidate.Id == targetId);
                if (target is null)
                {
                    return $"Target '{targetId}' is not legal for {use.Name}.";
                }

                targets.Add(target);
            }

            if (targets.Count == 0 && !HasTargetCap(use.Action))
            {
                return $"Action '{use.Name}' needs at least one target.";
            }

            if (targets.Count == 0)
            {
                if (command.Path is not null && !ActionHasMove(use.Action))
                {
                    return $"Action '{use.Name}' does not move.";
                }

                if (command.Path is not null)
                {
                    return "Choose targets before selecting a movement path.";
                }
            }
            else
            {
                if (targetKind is "enemy_group" or "ally_group" && !hasMaximumTargets && !hasPortions && targets.Count == 1)
                {
                    int chosenGroup = targets[0].Group;
                    targets = candidates.Where(candidate => candidate.Group == chosenGroup).ToList();
                }

                if (!TryValidateExplicitTargets(actor, use, targets, candidates, choice.PortionCount, out string? cardinalityReason))
                {
                    return cardinalityReason!;
                }

                if (command.Path is not null && !ActionHasMove(use.Action))
                {
                    return $"Action '{use.Name}' does not move.";
                }

                if (command.Path is not null
                    && !HasMovementPath(choice, targets[0].Id, command.Path))
                {
                    return "The requested movement path is obstructed, out of range or unaffordable for the selected target.";
                }
            }
        }

        if (!Affordable(actor, use.Action))
        {
            return $"{actor.Name} cannot afford {use.Name}.";
        }

        if ((use.Spell is not null || use.DeviceSpell is not null) && _setup?.AntiMagic == true)
        {
            return "Magic fails in an anti-magic zone.";
        }

        if (use.Spell is Definition spell && !actor.CanCast(spell))
        {
            return $"{actor.Name} cannot cast {use.Name}.";
        }

        if (use.DeviceSpell is not null && !CanKnowDeviceSpell(actor, use))
        {
            return $"{actor.Name} does not know {use.DeviceSpell.Name}.";
        }

        if (!actor.CanUseItem(use))
        {
            return $"{actor.Name} has no uses remaining for {use.Name}.";
        }

        if (!actor.CanUseAmmo(_rules, use))
        {
            return $"{actor.Name} has no ammunition remaining for {use.Name}.";
        }

        result = new CheckedUse(use, choice, targets, candidates, freeMove, areaCellAim);
        return null;
    }

    private CombatCommandResult SubmitAction(CombatCommand.UseAction command)
    {
        if (!IsActiveActor(command.ActorId))
        {
            return Refused("That actor does not own the pending turn.");
        }

        if (_pendingTargetUse is not null)
        {
            return SubmitCommittedTargets(command);
        }

        Combatant actor = _activeActor!;
        if (CheckUse(actor, _pendingDecision!, command, out CheckedUse? asked) is string refusal)
        {
            return Refused(refusal);
        }

        if (_plan is not null)
        {
            return PlaceOrder(actor, asked!, command);
        }

        if (command.Otherwise is not null)
        {
            return Refused("Only an order in simultaneous turns can have a fallback; this action happens now.");
        }

        (UseOption use, CombatActionChoice choice, List<Combatant> targets, List<Combatant> candidates, bool freeMove, _) = asked!;
        if (!TryChooseUsePower(actor, use, command.Power, out int power, out int maxPower, out string? powerProblem))
        {
            return Refused(powerProblem!);
        }

        using SpellInUse spellInUse = UseSpell(use.Spell ?? use.DeviceSpell, power, maxPower);
        bool isFreeMovePath = choice.IsMoveAction && command.Path is { Count: > 0 } && freeMove;
        if (isFreeMovePath && !CanMoveAlong(actor, use, choice, command.Path!, power, maxPower, preview: false))
        {
            return Refused(PathRefusal);
        }

        if (targets.Count == 0 && HasTargetCap(use.Action) && !HasAreaShape(use))
        {
            return CommitTargetSelection(actor, use, choice, candidates, power, maxPower);
        }

        if (CommitPrice(actor, use, ref choice, power, maxPower, out IReadOnlyDictionary<string, decimal>? committedSpellCosts, out IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts) is CombatCommandResult unpaid)
        {
            return unpaid;
        }

        ResolveChosenAction(
            actor,
            use,
            targets,
            command.Path,
            committedPortions: choice.PortionCount,
            committedSpellCosts: committedSpellCosts,
            committedSpellPoolCosts: committedSpellPoolCosts,
            explicitTargets: targets.Count > 0 && (!command.AutomaticTargets || !HasTargetBudget(use.Action)),
            targetCell: command.TargetCell);
        _pendingDecision = null;
        return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
    }

    private const string PathRefusal = "The requested movement path is obstructed, out of range or unaffordable for the selected power.";

    /// <summary>
    /// Whether a use that only moves can take its actor along <paramref name="path"/>. A spell's reach depends on the
    /// power it is cast at, so its paths are worked out for that power rather than read from the choice (R12003-15).
    /// </summary>
    private bool CanMoveAlong(Combatant actor, UseOption use, CombatActionChoice choice, IReadOnlyList<Cell> path, int power, int maxPower, bool preview) =>
        use.Spell is not null || use.DeviceSpell is not null
            ? FreeMoveChoices(actor, use, preview, powerOverride: power, maxPowerOverride: maxPower).Any(move => move.Path.SequenceEqual(path))
            : HasFreeMovementPath(choice, path);

    /// <summary>The power a use is cast or invoked at: the one asked for, if it allows it, or its default.</summary>
    private bool TryChooseUsePower(Combatant actor, UseOption use, int? requested, out int power, out int maxPower, out string? problem)
    {
        power = 1;
        maxPower = 1;
        problem = null;
        if (use.Spell is Definition spell)
        {
            RustyTales.Core.Domains.SpellPowerBounds bounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, spell, _dice);
            maxPower = bounds.Max;
            return RustyTales.Core.Domains.SpellPower.TryChoosePower(bounds, requested, spell, out power, out problem);
        }

        if (use.DeviceSpell is Definition deviceSpell)
        {
            RustyTales.Core.Domains.SpellPowerBounds bounds = ResolveUsePowerBounds(actor, use, _dice);
            power = requested ?? bounds.Default;
            maxPower = bounds.Max;
            if (power < bounds.Min || power > bounds.Max)
            {
                problem = $"{use.Name} can only invoke {deviceSpell.Name} at power {bounds.Min}–{bounds.Max} (requested {power}).";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Settles what a chosen use's spell costs, keeping the price on the
    /// choice. Returns null once it can be paid, or the result to give when
    /// it can't: a refusal, or an accepted command if finding out drew a
    /// random price.
    /// </summary>
    private CombatCommandResult? CommitPrice(
        Combatant actor,
        UseOption use,
        ref CombatActionChoice choice,
        int power,
        int maxPower,
        out IReadOnlyDictionary<string, decimal>? costs,
        out IReadOnlyDictionary<string, decimal>? poolCosts)
    {
        costs = choice.SpellCosts;
        poolCosts = choice.SpellPoolCosts;
        if (PricedSpellOf(use) is null
            || TryCommitSpellCosts(actor, use, choice, power, maxPower, out choice, out costs, out poolCosts, out string? reason, out bool newlyCommitted, out bool consumedRandomness))
        {
            return null;
        }

        if (!newlyCommitted && !consumedRandomness)
        {
            return Refused(reason!);
        }

        if ((consumedRandomness && costs is null) || (_resolvingBehavior && newlyCommitted))
        {
            if (UseId(actor, use) is string actionId)
            {
                _behaviorRejectedActionIds?.Add(actionId);
                RemovePendingActionChoice(actionId);
            }
        }

        Record(new TurnSkippedFact(actor.DisplayName, reason!), subject: actor);
        return CombatCommandResult.AcceptedResult(Observe());
    }

    /// <summary>
    /// Pays for a use, then rolls its target limits: <c>max_targets</c> (up to available candidates)
    /// and/or <c>target_budget</c>. Returns false when no targets can be affected (zero cap or zero budget).
    /// </summary>
    private bool PayAndCommitTargets(
        Combatant actor,
        UseOption use,
        Definition budget,
        IReadOnlyDictionary<string, decimal>? spellCosts,
        IReadOnlyDictionary<string, decimal>? spellPoolCosts,
        int available,
        out int? committedMaxTargets,
        out decimal? committedTargetBudget,
        bool isReaction = false)
    {
        Spend(actor, budget);
        PayUse(actor, use, spellCosts, spellPoolCosts, payItem: false);
        committedMaxTargets = null;
        committedTargetBudget = null;
        Scope scope = new(actor.Creature, null, use.Parameters, Item: use.ItemCopy);
        if (HasMaximumTargets(use.Action))
        {
            decimal maximum = Number(use.Action, "$.max_targets", scope);
            committedMaxTargets = (int)Math.Clamp(decimal.Floor(maximum), 0, available);
        }

        if (HasTargetBudget(use.Action))
        {
            decimal totalBudget = Number(use.Action, "$.target_budget", scope);
            committedTargetBudget = Math.Max(0m, totalBudget);
        }

        if (committedMaxTargets == 0 || (committedTargetBudget is decimal tb && tb <= 0m))
        {
            HandleZeroTargetItemUse(actor, use);
            Definition? itemDef = use.Item ?? use.FromItemDef ?? use.ItemCopy?.Item;
            Definition? spellDef = use.Spell ?? use.DeviceSpell;
            bool isItemUse = use.Item is not null;
            RaiseCombatActionResolved(
                actor,
                use,
                itemDef,
                spellDef,
                isItemUse,
                isReaction,
                [],
                succeeded: false,
                hit: false,
                outcome: "no_target",
                damageDealt: 0m,
                hits: 0,
                misses: 0,
                defeatedTargets: []);
            return false;
        }

        return true;
    }

    private CombatCommandResult CommitTargetSelection(Combatant actor, UseOption use, CombatActionChoice choice, IReadOnlyList<Combatant> candidates, int chosenPower, int chosenMaxPower)
    {
        if (CommitPrice(actor, use, ref choice, chosenPower, chosenMaxPower, out IReadOnlyDictionary<string, decimal>? committedSpellCosts, out IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts) is CombatCommandResult unpaid)
        {
            return unpaid;
        }

        int rollsBefore = _dice.Rolls.Count;
        if (!PayAndCommitTargets(actor, use, use.Action, committedSpellCosts, committedSpellPoolCosts, candidates.Count, out int? cap, out decimal? targetBudget))
        {
            _pendingDecision = null;
            return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
        }

        if (targetBudget is decimal tb && !candidates.Any(candidate => TargetCost(actor, use, candidate) <= tb))
        {
            HandleZeroTargetItemUse(actor, use);
            Definition? itemDef = use.Item ?? use.FromItemDef ?? use.ItemCopy?.Item;
            Definition? spellDef = use.Spell ?? use.DeviceSpell;
            Record(new ActionFact(actor.DisplayName, use.Name, "nobody", use.Action, use.Spell, itemDef), rollsBefore, actor, []);
            RaiseCombatActionResolved(
                actor,
                use,
                itemDef,
                spellDef,
                use.Item is not null,
                isReaction: false,
                [],
                succeeded: false,
                hit: false,
                outcome: "no_target",
                damageDealt: 0m,
                hits: 0,
                misses: 0,
                defeatedTargets: []);
            _pendingDecision = null;
            return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
        }

        _pendingTargetUse = use;
        _pendingTargetActor = actor;
        _pendingTargetCandidates = candidates.ToList();
        _pendingTargetCap = cap;
        _pendingTargetBudget = targetBudget;
        _pendingTargetSpell = _activeSpell;
        _pendingTargetSpellPower = _activeSpellPower;
        _pendingTargetSpellMaxPower = _activeSpellMaxPower;
        _pendingTargetRollStart = rollsBefore;
        _pendingTargetRolls = _dice.Rolls.Skip(rollsBefore).ToList();
        _pendingTargetRollsRestored = false;
        _pendingDecision = new CombatDecision(
            $"targets:{actor.Id}:{_round}:{_facts.Count}",
            CombatDecisionKind.Targets,
            actor.Id,
            _round,
            [choice with { Targets = candidates.Select(ToTargetChoice).ToList() }],
            [],
            false,
            ActionId: choice.Id,
            MaximumTargets: cap,
            TargetBudget: targetBudget);
        _phase = CombatPhase.AwaitingAction;
        return CombatCommandResult.AcceptedResult(Observe());
    }

    private CombatCommandResult SubmitCommittedTargets(CombatCommand.UseAction command)
    {
        if (_pendingTargetActor is null || _pendingTargetUse is null || (_pendingTargetCap is null && _pendingTargetBudget is null) || _pendingDecision is null)
        {
            return Refused("There is no committed target choice to answer.");
        }

        if (_pendingDecision.ActionId is not null && command.ActionId != _pendingDecision.ActionId)
        {
            return Refused("That target choice belongs to another action.");
        }

        if (command.TargetIds.Count == 0)
        {
            return Refused(_pendingTargetCap is int onlyCap
                ? $"Choose between one and {onlyCap} target{(onlyCap == 1 ? "" : "s")}."
                : "Choose at least one target.");
        }

        if (_pendingTargetCap is int cap && command.TargetIds.Count > cap)
        {
            return Refused($"Choose between one and {cap} target{(cap == 1 ? "" : "s")}.");
        }

        List<Combatant> targets = [];
        foreach (string targetId in command.TargetIds)
        {
            Combatant? target = _pendingTargetCandidates.FirstOrDefault(candidate => candidate.Id == targetId);
            if (target is null || targets.Contains(target))
            {
                return Refused($"Target '{targetId}' is not legal for {_pendingTargetUse.Name}.");
            }

            targets.Add(target);
        }

        if (_pendingTargetBudget is decimal committedBudget)
        {
            decimal totalCost = targets.Sum(target => TargetCost(_pendingTargetActor, _pendingTargetUse, target));
            if (totalCost > committedBudget)
            {
                return Refused(FormattableString.Invariant($"Selected targets cost {totalCost:0.##}, exceeding committed budget {committedBudget:0.##}."));
            }
        }

        if (command.Path is not null && !ActionHasMove(_pendingTargetUse.Action))
        {
            return Refused($"Action '{_pendingTargetUse.Name}' does not move.");
        }

        CombatActionChoice? committedChoice = _pendingDecision.Actions.FirstOrDefault(action => action.Id == _pendingDecision.ActionId);
        if (command.Path is not null
            && (committedChoice is null || !HasMovementPath(committedChoice, targets[0].Id, command.Path)))
        {
            return Refused("The requested movement path is obstructed, out of range or unaffordable for the selected target.");
        }

        Combatant actor = _pendingTargetActor;
        UseOption use = _pendingTargetUse;
        int? committedCap = _pendingTargetCap;
        decimal? budget = _pendingTargetBudget;
        Definition? committedSpell = _pendingTargetSpell;
        int committedPower = _pendingTargetSpellPower;
        int committedMaxPower = _pendingTargetSpellMaxPower;
        int? rollsBefore = _pendingTargetRollStart;
        bool restoredRolls = _pendingTargetRollsRestored;
        IReadOnlyList<DiceRoll>? committedRolls = restoredRolls ? _pendingTargetRolls : null;
        ClearPendingTargetSelection();
        using (UseSpell(committedSpell, committedPower, committedMaxPower))
        {
            ResolveChosenAction(actor, use, targets, command.Path, alreadyPaid: true, committedMaxTargets: committedCap, committedTargetBudget: budget, rollsBefore: restoredRolls ? null : rollsBefore, committedRolls: committedRolls, explicitTargets: true);
        }

        _pendingDecision = null;
        return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
    }

    private void ClearPendingTargetSelection()
    {
        _pendingTargetUse = null;
        _pendingTargetActor = null;
        _pendingTargetCandidates = [];
        _pendingTargetCap = null;
        _pendingTargetBudget = null;
        _pendingTargetSpell = null;
        _pendingTargetSpellPower = 1;
        _pendingTargetSpellMaxPower = 1;
        _pendingTargetRollStart = null;
        _pendingTargetRolls = [];
        _pendingTargetRollsRestored = false;
    }

    private static bool HasFreeMovementPath(CombatActionChoice choice, IReadOnlyList<Cell> path)
    {
        return choice.FreeMoves is not null
            && choice.FreeMoves.Any(move => move.Path.SequenceEqual(path));
    }

    private static bool HasMovementPath(
        CombatActionChoice choice,
        string targetId,
        IReadOnlyList<Cell> path)
    {
        return choice.Moves.Any(move =>
            move.Path.SequenceEqual(path)
            && (move.TargetIds is IReadOnlyList<string> associated
                ? associated.Contains(targetId, StringComparer.Ordinal)
                : choice.Targets.Count == 1 && choice.Targets[0].Id == targetId));
    }

    private bool TryValidateExplicitTargets(
        Combatant actor,
        UseOption use,
        IReadOnlyList<Combatant> targets,
        IReadOnlyList<Combatant> candidates,
        int? committedPortions,
        out string? reason)
    {
        Definition action = use.Action;
        string kind = action.Json.GetProperty("target").GetString()!;
        bool hasMaximum = HasTargetCap(action);
        bool hasPortions = action.Json.TryGetProperty("portions", out _);

        if (!hasPortions && targets.Select(target => target.Id).Distinct(StringComparer.Ordinal).Count() != targets.Count)
        {
            reason = $"Action '{use.Name}' cannot target the same combatant more than once.";
            return false;
        }

        if (hasMaximum)
        {
            reason = null;
            return true;
        }

        if (hasPortions)
        {
            int? knownPortions = committedPortions;
            if (knownPortions is int count && targets.Count > count)
            {
                reason = $"Action '{use.Name}' has only {count} portion{(count == 1 ? "" : "s")}; choose at most one target per portion.";
                return false;
            }

            reason = null;
            return true;
        }

        if (kind is "enemy_group" or "ally_group")
        {
            List<int> groups = targets.Select(target => target.Group).Distinct().ToList();
            if (groups.Count != 1)
            {
                reason = $"Action '{use.Name}' targets a single group; do not mix targets from different groups.";
                return false;
            }

            int group = groups[0];
            HashSet<string> legal = candidates
                .Where(candidate => candidate.Group == group)
                .Select(candidate => candidate.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (targets.Count != legal.Count || targets.Any(target => !legal.Contains(target.Id)))
            {
                reason = $"Action '{use.Name}' must target one member of a group or every legal member of that group.";
                return false;
            }

            reason = null;
            return true;
        }

        if (kind is "all_enemies" or "all_allies")
        {
            HashSet<string> legal = candidates.Select(candidate => candidate.Id).ToHashSet(StringComparer.Ordinal);
            if (targets.Count != legal.Count || targets.Any(target => !legal.Contains(target.Id)))
            {
                reason = $"Action '{use.Name}' must name every legal target exactly once.";
                return false;
            }

            reason = null;
            return true;
        }

        if (targets.Count != 1)
        {
            reason = $"Action '{use.Name}' accepts exactly one target.";
            return false;
        }

        reason = null;
        return true;
    }

    private int? PreviewPortionCount(Combatant actor, UseOption use)
    {
        decimal? count = PreviewNumber(use.Action, "$.portions", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy));
        if (count is not decimal known)
        {
            return null;
        }

        int resolved = (int)Math.Clamp(decimal.Floor(known), 0, int.MaxValue);
        int? ammo = actor.AmmoRemaining(_rules, use, out ItemProperties.AmmoSpec? spec);
        if (spec is not null && ammo is int avail)
        {
            resolved = Math.Min(resolved, avail / Math.Max(1, spec.PerShot));
        }

        return resolved;
    }

    private int? PreviewSwingCount(Combatant actor, UseOption use, Combatant? target)
    {
        Scope scope = new(actor.Creature, target?.Creature, use.Parameters, Item: use.ItemCopy);
        decimal? count = null;
        if (use.Action.Json.TryGetProperty("swings", out _))
        {
            count = PreviewNumber(use.Action, "$.swings", scope);
        }
        else if (ItemProperties.ResolveAmmoSpec(_rules, use.Item ?? use.FromItemDef ?? use.ItemCopy?.Item, use.Action) is { ShotsOwner: { } owner, ShotsPath: { } path })
        {
            count = PreviewNumber(owner, path, scope);
        }

        if (count is not decimal known)
        {
            return null;
        }

        int resolved = (int)Math.Clamp(decimal.Floor(known), 0, int.MaxValue);
        int? ammo = actor.AmmoRemaining(_rules, use, out ItemProperties.AmmoSpec? spec);
        if (spec is not null && ammo is int avail)
        {
            resolved = Math.Min(resolved, avail / Math.Max(1, spec.PerShot));
        }

        return resolved;
    }

    private CombatCommandResult Refused(string reason) => CombatCommandResult.Refused(reason, Observe());

    private CombatDecision BuildDecision(Combatant actor, IReadOnlyList<UseOption>? excludedUses = null)
    {
        List<CombatActionChoice> actions = [];
        HashSet<int> includedUses = [];
        foreach ((UseOption use, List<Combatant> candidates, IReadOnlyDictionary<string, decimal>? spellCosts, int? portionCount) in EnumerateOptions(actor, preview: true, allCandidates: true))
        {
            if (excludedUses is not null && excludedUses.Contains(use))
            {
                continue;
            }

            int index = actor.Uses.IndexOf(use);
            if (index < 0)
            {
                continue;
            }

            if (_behaviorRejectedActionIds?.Contains(ActionUseId(actor, index, use)) == true)
            {
                continue;
            }

            List<CombatMoveChoice> moves = [];
            if (ActionHasMove(use.Action))
            {
                foreach (Combatant target in candidates)
                {
                    moves.AddRange(MoveChoices(actor, use, target, preview: true));
                }
            }

            bool isPureMove = IsPureMoveAction(use.Action);
            List<CombatMoveChoice>? freeMoves = isPureMove ? FreeMoveChoices(actor, use, preview: true) : null;
            decimal? range = PreviewRange(actor, use);
            int? ammoRemaining = actor.AmmoRemaining(_rules, use, out ItemProperties.AmmoSpec? ammoSpec);
            int? swingCount = (use.Action.Json.TryGetProperty("swings", out _) || ammoSpec?.ShotsPath is not null)
                ? PreviewSwingCount(actor, use, candidates.FirstOrDefault())
                : null;

            int? powerMin = null;
            int? powerMax = null;
            int? powerDefault = null;
            IReadOnlyDictionary<string, decimal>? spellPoolCosts = null;
            if (use.Spell is not null || use.DeviceSpell is not null)
            {
                RustyTales.Core.Domains.SpellPowerBounds bounds = ResolveUsePowerBounds(actor, use, null);
                powerMin = bounds.Min;
                powerMax = bounds.Max;
                powerDefault = bounds.Default;
                if (PricedSpellOf(use) is Definition pricedSpell)
                {
                    spellPoolCosts = RustyTales.Core.Domains.SpellPower.TryPreviewPoolCosts(_rules, actor.Creature, pricedSpell, bounds.Default, bounds.Max);
                }
            }

            ResolvedAreaSpec? areaSpec = ResolveAreaSpec(actor, use, preview: true);
            includedUses.Add(index);
            actions.Add(new CombatActionChoice(
                ActionUseId(actor, index, use),
                use.Action.QualifiedId,
                use.Name,
                (use.Spell ?? use.DeviceSpell)?.QualifiedId,
                use.Action.Json.GetProperty("cost").EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetInt32()),
                candidates.Select(ToTargetChoice).ToList(),
                moves,
                TargetKind(use.Action),
                TargetMode(use.Action),
                portionCount,
                spellCosts,
                isPureMove,
                freeMoves,
                range,
                use.Item?.QualifiedId,
                actor.ItemCharges(use),
                use.FromItem is not null,
                swingCount,
                SpellPoolCosts: spellPoolCosts,
                PowerMin: powerMin,
                PowerMax: powerMax,
                PowerDefault: powerDefault,
                AreaShape: areaSpec?.Shape,
                AreaSize: areaSpec?.Size,
                AreaOrigin: areaSpec?.Origin,
                AreaHits: areaSpec?.Hits,
                AmmoRemaining: ammoRemaining,
                AmmoKind: ammoSpec?.Label));
        }

        // Also offer affordable pure move actions (Stride / Move / Close) for free
        // grid positioning even when adjacent to an enemy, plus record unavailable
        // non-move actions so the UI can show clear click-site error feedback.
        List<CombatUnavailableAction> unavailable = [];
        for (int index = 0; index < actor.Uses.Count; index++)
        {
            if (includedUses.Contains(index))
            {
                continue;
            }

            UseOption use = actor.Uses[index];
            string actionChoiceId = ActionUseId(actor, index, use);
            if (_behaviorRejectedActionIds?.Contains(actionChoiceId) == true)
            {
                continue;
            }

            Dictionary<string, int> cost = use.Action.Json.GetProperty("cost")
                .EnumerateObject()
                .ToDictionary(entry => entry.Name, entry => entry.Value.GetInt32());
            bool affordable = Affordable(actor, use.Action);
            bool available = true;
            if (affordable && use.Action.Json.TryGetProperty("available", out _))
            {
                try
                {
                    available = PreviewBoolean(use.Action, "$.available", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy)) is true;
                }
                catch (RuleFailure)
                {
                    available = false;
                }
            }

            if (IsPureMoveAction(use.Action) && affordable && available && _field is not null && actor.Creature.Position is not null)
            {
                IReadOnlyDictionary<string, decimal>? spellCosts = null;
                IReadOnlyDictionary<string, decimal>? spellPoolCosts = null;
                int? movePowerMin = null;
                int? movePowerMax = null;
                int? movePowerDefault = null;
                bool spellOrItemBlocked = !actor.CanUseItem(use);
                if (!spellOrItemBlocked && use.DeviceSpell is Definition pureMoveDevSpell)
                {
                    if (_setup?.AntiMagic == true
                        || !CanKnowDeviceSpell(actor, use)
                        || (!use.DeviceIgnoreCosts && !actor.CanCast(pureMoveDevSpell)))
                    {
                        spellOrItemBlocked = true;
                    }
                }

                if (!spellOrItemBlocked && use.Spell is Definition pureMoveKnownSpell)
                {
                    spellOrItemBlocked = (_setup?.AntiMagic == true) || !actor.CanCast(pureMoveKnownSpell);
                }

                if (!spellOrItemBlocked && (use.Spell is not null || use.DeviceSpell is not null))
                {
                    try
                    {
                        RustyTales.Core.Domains.SpellPowerBounds moveBounds = ResolveUsePowerBounds(actor, use, null);
                        movePowerMin = moveBounds.Min;
                        movePowerMax = moveBounds.Max;
                        movePowerDefault = moveBounds.Default;
                        if (PricedSpellOf(use) is Definition pureMoveSpell && !actor.CastsLeft.ContainsKey(pureMoveSpell))
                        {
                            IReadOnlyDictionary<string, decimal>? minTrackCosts = PreviewSpellCostValuesAt(actor, pureMoveSpell, moveBounds.Min, moveBounds.Max);
                            IReadOnlyDictionary<string, decimal>? minPoolCosts = RustyTales.Core.Domains.SpellPower.TryPreviewPoolCosts(_rules, actor.Creature, pureMoveSpell, moveBounds.Min, moveBounds.Max);
                            if (minTrackCosts is not null && minPoolCosts is not null)
                            {
                                spellOrItemBlocked = !SpellAffordableAt(
                                    actor,
                                    pureMoveSpell,
                                    moveBounds.Min,
                                    moveBounds.Max,
                                    minTrackCosts,
                                    minPoolCosts,
                                    ignoreKnown: use.DeviceSpell is not null && use.DeviceIgnoreKnown);
                            }

                            if (!spellOrItemBlocked)
                            {
                                spellCosts = PreviewSpellCostValuesAt(actor, pureMoveSpell, moveBounds.Default, moveBounds.Max);
                                spellPoolCosts = RustyTales.Core.Domains.SpellPower.TryPreviewPoolCosts(_rules, actor.Creature, pureMoveSpell, moveBounds.Default, moveBounds.Max);
                            }
                        }
                    }
                    catch (RuleFailure)
                    {
                        spellOrItemBlocked = true;
                    }
                }

                if (!spellOrItemBlocked)
                {
                    List<CombatMoveChoice> freeMoves = FreeMoveChoices(actor, use, preview: true);
                    if (freeMoves.Count > 0)
                    {
                        includedUses.Add(index);
                        actions.Add(new CombatActionChoice(
                            actionChoiceId,
                            use.Action.QualifiedId,
                            use.Name,
                            (use.Spell ?? use.DeviceSpell)?.QualifiedId,
                            cost,
                            [],
                            [],
                            TargetKind(use.Action),
                            TargetMode(use.Action),
                            null,
                            spellCosts,
                            IsMoveAction: true,
                            FreeMoves: freeMoves,
                            Range: null,
                            ItemId: use.Item?.QualifiedId,
                            ItemCharges: actor.ItemCharges(use),
                            IsEquipmentUse: use.FromItem is not null,
                            SpellPoolCosts: spellPoolCosts,
                            PowerMin: movePowerMin,
                            PowerMax: movePowerMax,
                            PowerDefault: movePowerDefault));
                        continue;
                    }
                }
            }

            if (!IsPureMoveAction(use.Action))
            {
                string reason = !affordable
                    ? "Not enough actions remaining"
                    : !actor.CanUseItem(use)
                        ? "No item uses remaining"
                    : !actor.CanUseAmmo(_rules, use)
                        ? "Out of ammunition"
                    : SpellUnavailabilityReason(actor, use) is string spellReason
                        ? spellReason
                        : !available
                            ? "Condition prevents this action"
                            : "No valid targets in range";
                unavailable.Add(new CombatUnavailableAction(
                    actionChoiceId,
                    use.Action.QualifiedId,
                    use.Name,
                    (use.Spell ?? use.DeviceSpell)?.QualifiedId,
                    cost,
                    TargetKind(use.Action),
                    PreviewRange(actor, use),
                    reason));
            }
        }

        actions = FilterActionChoicesWithHook(actor, actions, unavailable);

        return new CombatDecision(
            $"decision:{actor.Id}:{_round}:{_facts.Count}{(_plan is null ? "" : $":{_plan.Orders.Count(order => order.ActorId == actor.Id)}")}",
            CombatDecisionKind.Action,
            actor.Id,
            _round,
            actions,
            actions.SelectMany(action => action.Moves).Distinct().ToList(),
            true,
            UnavailableActions: unavailable.Count > 0 ? unavailable : null);
    }

    private CombatTargetChoice ToTargetChoice(Combatant target)
    {
        decimal? current = target.Creature.Tracks.TryGetValue(_track.Id, out TrackValue? value) ? value.Current : null;
        decimal? maximum = PreviewMaximum(target);
        return new CombatTargetChoice(
            target.Id,
            target.DisplayName,
            target.Side,
            target.Defeated,
            target.Escaped,
            target.Creature.Position,
            current,
            maximum,
            target.Group,
            target.Row,
            target.Identified,
            target.Depth);
    }

    private static string ActionUseId(Combatant actor, int index, UseOption use) =>
        $"{actor.Id}/use/{index}/{use.Action.QualifiedId}";

    private static string ReactionUseId(Combatant actor, int index, Definition reaction) =>
        $"{actor.Id}/reaction/{index}/{reaction.QualifiedId}";

    /// <summary>Stable identity for one action use, including item-filled and reaction uses.</summary>
    private string? UseId(Combatant actor, UseOption use)
    {
        for (int index = 0; index < actor.Uses.Count; index++)
        {
            if (ReferenceEquals(actor.Uses[index], use))
            {
                return ActionUseId(actor, index, use);
            }
        }

        for (int index = 0; index < actor.Reactions.Count; index++)
        {
            (Definition reaction, UseOption reactionUse) = actor.Reactions[index];
            if (ReferenceEquals(reactionUse, use))
            {
                return ReactionUseId(actor, index, reaction);
            }
        }

        // UseOption is a record, so a reconstructed equivalent can still be
        // identified when a caller did not retain the original reference.
        for (int index = 0; index < actor.Uses.Count; index++)
        {
            if (Equals(actor.Uses[index], use))
            {
                return ActionUseId(actor, index, use);
            }
        }

        for (int index = 0; index < actor.Reactions.Count; index++)
        {
            (Definition reaction, UseOption reactionUse) = actor.Reactions[index];
            if (Equals(reactionUse, use))
            {
                return ReactionUseId(actor, index, reaction);
            }
        }

        return null;
    }

    private UseOption? FindUse(Combatant actor, string id)
    {
        for (int index = 0; index < actor.Uses.Count; index++)
        {
            UseOption use = actor.Uses[index];
            if (ActionUseId(actor, index, use) == id)
            {
                return use;
            }
        }

        for (int index = 0; index < actor.Reactions.Count; index++)
        {
            (Definition reaction, UseOption use) = actor.Reactions[index];
            if (ReactionUseId(actor, index, reaction) == id)
            {
                return use;
            }
        }

        List<UseOption> actionMatches = actor.Uses.Where(use => use.Action.QualifiedId == id || use.Action.Id == id).ToList();
        return actionMatches.Count == 1 ? actionMatches[0] : null;
    }

    private static bool HasMaximumTargets(Definition action) => action.Json.TryGetProperty("max_targets", out _);

    private static bool HasTargetBudget(Definition action) => action.Json.TryGetProperty("target_budget", out _);

    private static bool HasTargetCap(Definition action) => HasMaximumTargets(action) || HasTargetBudget(action);

    private decimal TargetCost(Combatant actor, UseOption use, Combatant target) =>
        use.Action.Json.TryGetProperty("target_cost", out _)
            ? Math.Max(0m, Number(use.Action, "$.target_cost", new Scope(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy)))
            : 1m;

    private List<Combatant> SelectCommittedTargets(
        Combatant actor,
        UseOption use,
        IReadOnlyList<Combatant> candidates,
        int? committedMaxTargets,
        decimal? committedTargetBudget,
        bool preserveOrder)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        Definition action = use.Action;
        IEnumerable<Combatant> ordered = candidates;
        if (!preserveOrder)
        {
            if (committedTargetBudget is not null)
            {
                string order = action.Json.TryGetProperty("target_order", out JsonElement ordEl) && ordEl.ValueKind == JsonValueKind.String
                    ? ordEl.GetString()!
                    : "default";
                ordered = order switch
                {
                    "cheapest" => candidates.OrderBy(target => TargetCost(actor, use, target)),
                    "costliest" => candidates.OrderByDescending(target => TargetCost(actor, use, target)),
                    "prefer" when action.Json.TryGetProperty("prefer", out _) =>
                        candidates.OrderByDescending(target => Number(action, "$.prefer", new Scope(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy))),
                    "default" when action.Json.TryGetProperty("prefer", out _) =>
                        candidates.OrderByDescending(target => Number(action, "$.prefer", new Scope(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy))),
                    _ => candidates,
                };
            }
            else if (action.Json.TryGetProperty("prefer", out _))
            {
                ordered = candidates.OrderByDescending(target => Number(action, "$.prefer", new Scope(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy)));
            }
        }

        if (committedTargetBudget is not decimal budget)
        {
            return committedMaxTargets is int cap ? ordered.Take(cap).ToList() : ordered.ToList();
        }

        if (budget <= 0m)
        {
            return [];
        }

        decimal remaining = budget;
        List<Combatant> selected = [];
        foreach (Combatant candidate in ordered)
        {
            if (committedMaxTargets is int cap && selected.Count >= cap)
            {
                break;
            }

            decimal cost = TargetCost(actor, use, candidate);
            if (cost > remaining)
            {
                continue;
            }

            selected.Add(candidate);
            remaining -= cost;
            if (remaining <= 0m)
            {
                break;
            }
        }

        return selected;
    }

    private static string? TargetKind(Definition action) =>
        action.Json.TryGetProperty("target", out JsonElement target) ? target.GetString() : null;

    private static string TargetMode(Definition action)
    {
        if (HasTargetBudget(action))
        {
            return "budget";
        }

        if (HasMaximumTargets(action))
        {
            return "maximum";
        }

        if (TargetKind(action) is "enemy_group" or "ally_group")
        {
            return "group";
        }

        if (TargetKind(action) is "all_enemies" or "all_allies")
        {
            return "all";
        }

        return action.Json.TryGetProperty("portions", out _) ? "portions" : "one";
    }

    private string? SpellUnavailabilityReason(Combatant actor, UseOption use)
    {
        if (use.Spell is null && use.DeviceSpell is null)
        {
            return null;
        }

        if (_setup?.AntiMagic == true)
        {
            return "Magic fails in an anti-magic zone";
        }

        if (use.DeviceSpell is Definition deviceSpell)
        {
            if (!CanKnowDeviceSpell(actor, use))
            {
                return "Cannot cast this spell";
            }

            if (!use.DeviceIgnoreCosts && !actor.CanCast(deviceSpell))
            {
                return "No spell uses remaining";
            }
        }

        if (use.Spell is Definition knownSpell && !actor.CanCast(knownSpell))
        {
            return "No spell uses remaining";
        }

        if (PricedSpellOf(use) is not Definition pricedSpell || actor.CastsLeft.ContainsKey(pricedSpell))
        {
            return null;
        }

        bool ignoreKnown = use.DeviceSpell is not null && use.DeviceIgnoreKnown;
        if (!ignoreKnown && RustyTales.Core.Domains.SpellAccess.LevelProblem(_rules, actor.DisplayName, actor.Creature, pricedSpell) is string levelProblem)
        {
            return levelProblem;
        }

        if (!RustyTales.Core.Domains.SpellItemCosts.CanPayCombat(_rules, actor, _sides[actor.Side].Members, pricedSpell, out string? itemReason))
        {
            return itemReason ?? "Missing required casting items";
        }

        try
        {
            RustyTales.Core.Domains.SpellPowerBounds bounds = ResolveUsePowerBounds(actor, use, null);
            IReadOnlyDictionary<string, decimal>? minPoolCosts = RustyTales.Core.Domains.SpellPower.TryPreviewPoolCosts(_rules, actor.Creature, pricedSpell, bounds.Min, bounds.Max);
            if (minPoolCosts is not null && !RustyTales.Core.Domains.SpellPower.CanPayPools(actor.Creature, actor.DisplayName, pricedSpell, minPoolCosts, out string? poolReason))
            {
                return poolReason ?? "Not enough spell resources";
            }

            if (pricedSpell.Json.TryGetProperty("cost", out JsonElement costEl))
            {
                IReadOnlyDictionary<string, decimal>? minTrackCosts = PreviewSpellCostValuesAt(actor, pricedSpell, bounds.Min, bounds.Max);
                if (minTrackCosts is not null)
                {
                    foreach (JsonProperty entry in costEl.EnumerateObject())
                    {
                        Definition track = _rules.Reference(pricedSpell, $"$.cost.{entry.Name}");
                        decimal have = _evaluator.TrackCurrent(actor.Creature, track);
                        decimal needed = minTrackCosts[entry.Name];
                        if (have < needed)
                        {
                            return FormattableString.Invariant($"Not enough {track.Name} (needs {needed:0.##}, has {have:0.##})");
                        }
                    }
                }
            }
        }
        catch (RuleFailure)
        {
            return "Spell cannot be cast right now";
        }

        return null;
    }

    private bool CanTakeAutomaticMoveStep(Combatant actor, UseOption use, Combatant target)
    {
        if (_field is null || actor.Creature.Position is not Cell start || target.Creature.Position is not Cell goalCell || target == actor)
        {
            return false;
        }

        if (FindMoveOperation(use.Action.Json) is not JsonElement operation)
        {
            return false;
        }

        string? movePath = FindMovePath(use.Action.Json);
        if (string.IsNullOrEmpty(movePath) || !operation.TryGetProperty("distance", out _))
        {
            return false;
        }

        Scope scope = new(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy);
        decimal? previewAllowed;
        try
        {
            previewAllowed = PreviewNumber(use.Action, $"{movePath}.distance", scope);
        }
        catch (RuleFailure)
        {
            return false;
        }

        if (previewAllowed is decimal knownAllowed && _field.MovementBudgetCells(knownAllowed, _cellSize) <= 0)
        {
            return false;
        }

        int? previewBudget = previewAllowed is decimal budgetRaw ? _field.MovementBudgetCells(budgetRaw, _cellSize) : null;
        int actorW = actor.FootprintWidth;
        int actorH = actor.FootprintHeight;
        int goalW = target.FootprintWidth;
        int goalH = target.FootprintHeight;

        bool away = operation.TryGetProperty("toward", out JsonElement toward) && toward.GetString() == "away";
        if (away)
        {
            if (operation.TryGetProperty("beyond", out _))
            {
                decimal? previewBeyond;
                try
                {
                    previewBeyond = PreviewNumber(use.Action, $"{movePath}.beyond", scope);
                }
                catch (RuleFailure)
                {
                    return false;
                }

                if (previewBeyond is decimal knownBeyond && _field.FootprintDistance(start, actorW, actorH, goalCell, goalW, goalH) >= knownBeyond)
                {
                    return false;
                }
            }

            HashSet<Cell> awayBlocked = BlockedCells(actor);
            Cell? awayStep = StepAway(actor, start, target, awayBlocked);
            if (awayStep is not Cell step)
            {
                return false;
            }

            return previewBudget is null || _field.FootprintCost(step, actorW, actorH) <= previewBudget.Value;
        }

        decimal? previewWithin = 1m;
        if (operation.TryGetProperty("within", out _))
        {
            try
            {
                previewWithin = PreviewNumber(use.Action, $"{movePath}.within", scope);
            }
            catch (RuleFailure)
            {
                return false;
            }
        }

        // Preserve dice-based within thresholds for committed evaluation without rolling during inspection.
        if (previewWithin is not decimal knownWithin)
        {
            return true;
        }

        if (_field.FootprintDistance(start, actorW, actorH, goalCell, goalW, goalH) <= knownWithin
            && _field.CanSeeFootprint(start, actorW, actorH, goalCell, goalW, goalH))
        {
            return false;
        }

        HashSet<Cell> blocked = BlockedCells(actor);
        Cell? firstStep = StepToward(actor, start, CostsToReach(actor, start, goalCell, knownWithin, blocked, target), blocked);
        if (firstStep is not Cell towardStep)
        {
            return false;
        }

        return previewBudget is null || _field.FootprintCost(towardStep, actorW, actorH) <= previewBudget.Value;
    }

    private static bool ActionHasMove(Definition action) => ContainsOperation(action.Json, "move");

    /// <summary>
    /// True for single-operation tactical movement actions without a check, outcomes, save, or
    /// edge escape (including both toward-target moves and non-escape retreats).
    /// </summary>
    private static bool IsNonEscapeSingleMoveAction(Definition action)
    {
        if (!ActionHasMove(action)
            || action.Json.TryGetProperty("check", out _)
            || action.Json.TryGetProperty("outcomes", out _)
            || action.Json.TryGetProperty("save", out _))
        {
            return false;
        }

        if (!action.Json.TryGetProperty("always", out JsonElement always) || always.ValueKind != JsonValueKind.Array || always.GetArrayLength() != 1)
        {
            return false;
        }

        JsonElement op = always[0];
        if (op.ValueKind != JsonValueKind.Object || !op.TryGetProperty("op", out JsonElement opName) || opName.GetString() != "move")
        {
            return false;
        }

        if (op.TryGetProperty("escape", out JsonElement esc) && esc.ValueKind == JsonValueKind.True)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// True for dedicated tactical movement actions (Stride, Close, Move, etc.) whose
    /// sole effect is moving without a check, escape-only flee, damage, or healing.
    /// </summary>
    private static bool IsPureMoveAction(Definition action)
    {
        if (!IsNonEscapeSingleMoveAction(action))
        {
            return false;
        }

        JsonElement op = action.Json.GetProperty("always")[0];
        // Keep away-only withdraw/flee actions distinct from general movement.
        if (op.TryGetProperty("toward", out JsonElement toward) && toward.GetString() == "away")
        {
            return false;
        }

        return true;
    }

    private List<CombatMoveChoice> FreeMoveChoices(
        Combatant actor,
        UseOption use,
        bool preview = false,
        int? powerOverride = null,
        int? maxPowerOverride = null)
    {
        if (_field is null || actor.Creature.Position is not Cell start)
        {
            return [];
        }

        JsonElement? op = FindMoveOperation(use.Action.Json);
        string? movePath = FindMovePath(use.Action.Json);
        if (op is not JsonElement operation || string.IsNullOrEmpty(movePath) || !operation.TryGetProperty("distance", out _))
        {
            return [];
        }

        decimal? distance;
        try
        {
            Definition? scopeSpell = use.Spell ?? use.DeviceSpell;
            int scopePower = powerOverride ?? 1;
            int scopeMaxPower = maxPowerOverride ?? scopePower;
            if (powerOverride is null && (use.Spell is not null || use.DeviceSpell is not null))
            {
                RustyTales.Core.Domains.SpellPowerBounds bounds = ResolveUsePowerBounds(actor, use, null);
                // When previewing selectable destinations on a decision, expose every cell
                // reachable up to max power; SubmitAction re-checks exact reachability at
                // the cast's selected power (R12003-15).
                scopePower = preview ? bounds.Max : (_activeSpell == scopeSpell ? _activeSpellPower : bounds.Default);
                scopeMaxPower = bounds.Max;
            }

            Scope scope = new(
                actor.Creature,
                null,
                use.Parameters,
                Item: use.ItemCopy,
                Spell: scopeSpell,
                SpellPower: scopePower,
                SpellMaxPower: scopeMaxPower);
            distance = preview ? PreviewNumber(use.Action, $"{movePath}.distance", scope) : Number(use.Action, $"{movePath}.distance", scope);
        }
        catch (RuleFailure)
        {
            return [];
        }

        if (distance is not decimal knownDistance || knownDistance <= 0)
        {
            return [];
        }

        int budget = _field.MovementBudgetCells(knownDistance, _cellSize);
        if (budget <= 0)
        {
            return [];
        }

        HashSet<Cell> blocked = BlockedCells(actor);
        Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> paths = Reachable(actor, start, budget, blocked);
        return paths
            .Where(entry => entry.Key != start)
            .OrderBy(entry => entry.Value.Cost)
            .ThenBy(entry => entry.Key.Floor)
            .ThenBy(entry => entry.Key.X)
            .ThenBy(entry => entry.Key.Y)
            .Select(entry => new CombatMoveChoice(entry.Key, entry.Value.Path, entry.Value.Cost))
            .ToList();
    }

    private decimal? PreviewRange(Combatant actor, UseOption use)
    {
        if (!use.Action.Json.TryGetProperty("range", out _))
        {
            return null;
        }

        try
        {
            return PreviewNumber(use.Action, "$.range", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy));
        }
        catch (RuleFailure)
        {
            return null;
        }
    }

    private static bool ContainsOperation(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("op", out JsonElement operation) && operation.GetString() == name)
            {
                return true;
            }

            return element.EnumerateObject().Any(property => ContainsOperation(property.Value, name));
        }

        return element.ValueKind == JsonValueKind.Array && element.EnumerateArray().Any(item => ContainsOperation(item, name));
    }

    private JsonElement? FindMoveOperation(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("op", out JsonElement operation) && operation.GetString() == "move")
            {
                return element;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (FindMoveOperation(property.Value) is JsonElement found)
                {
                    return found;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (FindMoveOperation(item) is JsonElement found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private List<CombatMoveChoice> MoveChoices(Combatant actor, UseOption use, Combatant target, bool preview = false)
    {
        if (_field is null || actor.Creature.Position is not Cell start || target.Creature.Position is not Cell goal)
        {
            return [];
        }

        if (!TryMovementSpec(use, actor, target, preview, out _, out _, out decimal allowed, out decimal within, out decimal? beyond, out bool away))
        {
            return [];
        }

        int budget = _field.MovementBudgetCells(allowed, _cellSize);
        HashSet<Cell> blocked = BlockedCells(actor);
        Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> paths = Reachable(actor, start, budget, blocked);
        return paths
            .Where(entry => entry.Key != start && MovementDestinationAllowed(actor, entry.Key, target, within, beyond, away))
            .OrderBy(entry => entry.Value.Cost)
            .ThenBy(entry => entry.Key.Floor)
            .ThenBy(entry => entry.Key.X)
            .ThenBy(entry => entry.Key.Y)
            .Select(entry => new CombatMoveChoice(entry.Key, entry.Value.Path, entry.Value.Cost, [target.Id]))
            .ToList();
    }

    private string? FindMovePath(JsonElement element, string path = "$")
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("op", out JsonElement operation) && operation.GetString() == "move")
            {
                return path;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                string? found = FindMovePath(property.Value, $"{path}.{property.Name}");
                if (found is not null)
                {
                    return found;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                string? found = FindMovePath(item, $"{path}[{index++}]");
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private bool TryMovementSpec(UseOption use, Combatant actor, Combatant target, bool preview, out JsonElement operation, out string movePath, out decimal allowed, out decimal within, out decimal? beyond, out bool away)
    {
        operation = FindMoveOperation(use.Action.Json) ?? default;
        movePath = FindMovePath(use.Action.Json) ?? "";
        allowed = 0;
        within = 1;
        beyond = null;
        away = false;
        if (operation.ValueKind == JsonValueKind.Undefined || movePath.Length == 0 || !operation.TryGetProperty("distance", out _))
        {
            return false;
        }

        Scope scope = new(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy);
        decimal? distance = preview ? PreviewNumber(use.Action, $"{movePath}.distance", scope) : Number(use.Action, $"{movePath}.distance", scope);
        if (distance is not decimal knownDistance || knownDistance < 0)
        {
            return false;
        }

        allowed = knownDistance;
        away = operation.TryGetProperty("toward", out JsonElement toward) && toward.GetString() == "away";
        if (operation.TryGetProperty("within", out _))
        {
            decimal? value = preview ? PreviewNumber(use.Action, $"{movePath}.within", scope) : Number(use.Action, $"{movePath}.within", scope);
            if (value is not decimal knownWithin)
            {
                return false;
            }

            within = knownWithin;
        }

        if (operation.TryGetProperty("beyond", out _))
        {
            beyond = preview ? PreviewNumber(use.Action, $"{movePath}.beyond", scope) : Number(use.Action, $"{movePath}.beyond", scope);
            if (beyond is null)
            {
                return false;
            }
        }

        return true;
    }

    private bool MovementDestinationAllowed(Combatant actor, Cell destination, Combatant target, decimal within, decimal? beyond, bool away)
    {
        Cell goal = target.Creature.Position!.Value;
        int dist = _field!.FootprintDistance(destination, actor.FootprintWidth, actor.FootprintHeight, goal, target.FootprintWidth, target.FootprintHeight);
        if (_field.Zones)
        {
            return away ? beyond is not decimal far || dist >= far : dist <= within;
        }

        if (away)
        {
            return beyond is not decimal far || dist >= far;
        }

        return dist <= within && _field.CanSeeFootprint(destination, actor.FootprintWidth, actor.FootprintHeight, goal, target.FootprintWidth, target.FootprintHeight);
    }

    private HashSet<Cell> BlockedCells(Combatant actor)
    {
        return _field!.Zones
            ? []
            : Everyone.Where(member => member != actor && !member.Defeated && member.Creature.Position is not null)
                .SelectMany(member => member.OccupiedCells())
                .ToHashSet();
    }

    private Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> Reachable(Combatant actor, Cell start, int budget, HashSet<Cell> blocked) =>
        _field!.ReachableWithin(start, budget, actor.FootprintWidth, actor.FootprintHeight, blocked);

    private decimal PreviewMissing(Combatant combatant)
    {
        decimal current = combatant.Creature.Tracks.TryGetValue(_track.Id, out TrackValue? value) && value.Current is decimal present ? present : 0;
        return (PreviewMaximum(combatant) ?? current) - current;
    }

    private decimal? PreviewMaximum(Combatant combatant)
    {
        if (combatant.Creature.Tracks.TryGetValue(_track.Id, out TrackValue? value) && value.Max is decimal own)
        {
            return own;
        }

        return _rules.TryExpression(_track, "$.max", out _)
            ? PreviewNumber(_track, "$.max", new Scope(combatant.Creature, null))
            : null;
    }

    private decimal? PreviewNumber(Definition owner, string path, Scope scope)
    {
        try
        {
            return _previewEvaluator.Evaluate(_rules.Expression(owner, path), PreviewScope(scope)).Number;
        }
        catch (Exception exception) when (exception is ExpressionException or OverflowException)
        {
            return null;
        }
    }

    private bool? PreviewBoolean(Definition owner, string path, Scope scope)
    {
        try
        {
            return _previewEvaluator.Evaluate(_rules.Expression(owner, path), PreviewScope(scope)).Boolean;
        }
        catch (Exception exception) when (exception is ExpressionException or OverflowException)
        {
            return null;
        }
    }

    private Scope PreviewScope(Scope scope)
    {
        Creature? self = scope.Self is Creature selfCreature ? CloneForPreview(selfCreature) : null;
        Creature? target = scope.Target is Creature targetCreature ? CloneForPreview(targetCreature) : null;
        return scope with { Self = self, Target = target };
    }

    private Creature CloneForPreview(Creature source)
    {
        Creature clone = new(source.Label)
        {
            Class = source.Class,
            Race = source.Race,
            Template = source.Template,
            Level = source.Level,
            Position = source.Position,
            Row = source.Row,
            Depth = source.Depth,
            Group = source.Group,
            Age = source.Age,
            AdvancingClasses = source.AdvancingClasses,
            FormerLevel = source.FormerLevel,
        };
        foreach ((Definition key, int value) in source.ClassLevels)
        {
            clone.ClassLevels[key] = value;
        }

        clone.LevelsTaken.AddRange(source.LevelsTaken);
        foreach ((string key, TrackValue value) in source.Tracks)
        {
            clone.Tracks[key] = new TrackValue { Current = value.Current, Max = value.Max };
        }

        foreach ((string key, decimal value) in source.Values)
        {
            clone.Values[key] = value;
        }

        foreach ((string key, decimal value) in source.AdvancementBonuses)
        {
            clone.AdvancementBonuses[key] = value;
        }

        clone.KeyedModifiers.AddRange(source.KeyedModifiers);

        source.ActiveConditions.CopyInto(clone.ActiveConditions);

        foreach ((string key, int value) in source.Rolled)
        {
            clone.Rolled[key] = value;
        }

        clone.Features.AddRange(source.Features);
        clone.Equipment.AddRange(source.Equipment);
        if (Everyone.FirstOrDefault(member => member.Creature == source) is Combatant owner)
        {
            _previewOwners[clone] = owner;
        }

        return clone;
    }

    private CombatObservation AdvanceAfterAction()
    {
        if (StandingSides() <= 1 || _activeActor is null || _activeActor.Defeated)
        {
            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return _resolvingBehavior ? Observe() : Advance();
        }

        CombatDecision decision = BuildDecision(_activeActor);
        if (decision.Actions.Count == 0 && decision.Moves.Count == 0)
        {
            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return _resolvingBehavior ? Observe() : Advance();
        }

        _pendingDecision = decision;
        _phase = CombatPhase.AwaitingAction;
        return Observe();
    }

    private bool IsActiveActor(string actorId) => _pendingDecision?.ActorId == actorId && _activeActor?.Id == actorId;

    private Combatant? Find(string id) => Everyone.FirstOrDefault(member => member.Id == id);

    private void BeginRound()
    {
        _round++;
        _roundElapsedMs = 0;
        SetCombatMoment(_round);
        Record(new RoundFact(_round));
        RunRoundStart();
        ScheduleRound();
    }

    /// <summary>The rest of a round's start, after the hazards creatures stand in have acted.</summary>
    private void ScheduleRound()
    {
        if (RolledByRound)
        {
            foreach (Combatant member in Everyone)
            {
                member.Creature.Rolled.Clear();
            }
        }

        RaiseRoundStartAndSchedule();
        FinishBeginRoundSetup();
    }

    private void FinishBeginRoundSetup()
    {
        if (_phase == CombatPhase.Ended)
        {
            return;
        }

        if (Simultaneous)
        {
            _order = Everyone.ToList();
            _plan = new RoundPlan();
        }
        else if (!IsActionSlotsSchedule)
        {
            bool rollEachRound = _combat.Json.TryGetProperty("initiative_each", out JsonElement initiativeEach) && initiativeEach.GetString() == "round";
            if (!ElectiveInitiative && (_order.Count == 0 || rollEachRound))
            {
                _order = TurnOrder();
            }
        }

        _tookTurns.Clear();
        _turnIndex = 0;
        _roundOpen = true;
    }

    private void TakeNextTurn()
    {
        if (_plan is RoundPlan plan)
        {
            TakePlanStep(plan);
        }
        else
        {
            if (!IsActionSlotsSchedule && _pendingCasts.Count > 0 && TryResolveDuePendingCast(PeekNextActor()))
            {
                return;
            }

            if (NextActor() is Combatant next)
            {
                BeginTurn(next);
            }
            else if (!OweRestOfRound())
            {
                FinishRound();
            }
        }
    }

    private Combatant? PeekNextActor()
    {
        if (IsActionSlotsSchedule || ElectiveInitiative)
        {
            return null;
        }

        for (int i = _turnIndex; i < _order.Count; i++)
        {
            if (!_tookTurns.Contains(_order[i]))
            {
                return _order[i];
            }
        }

        return null;
    }

    private Combatant? NextActor()
    {
        if (IsActionSlotsSchedule)
        {
            return NextScheduledActor();
        }

        if (ElectiveInitiative)
        {
            if (TakeResumedInitiative(out Combatant? resumed))
            {
                return resumed;
            }

            Combatant? next = NextElective(_lastActor, _tookTurns);
            if (next is not null)
            {
                _lastActor = next;
                _lastActorId = next.Id;
            }

            return next;
        }

        while (_turnIndex < _order.Count)
        {
            Combatant next = _order[_turnIndex++];
            if (!_tookTurns.Contains(next))
            {
                return next;
            }
        }

        return null;
    }

    private void BeginTurn(Combatant actor)
    {
        _activeActor = actor;
        _turn = actor;
        _turnTime = actor.Defeated ? CombatTurnTime.None : _timeStop is null ? CombatTurnTime.Share : CombatTurnTime.Stopped;
        if (ElectiveInitiative)
        {
            _lastActorId = actor.Id;
        }

        if (actor.Defeated)
        {
            if (DownedConditions && !actor.Escaped)
            {
                DownedTurn(actor);
            }

            FinishCurrentTurn();
            return;
        }

        if (IsFrozenByTimeStop(actor))
        {
            Record(new TurnSkippedFact(actor.DisplayName, "time stopped"), subject: actor);
            FinishCurrentTurn();
            return;
        }

        bool firstSlotThisRound = !IsActionSlotsSchedule || !_tookTurns.Contains(actor);
        _turnPrepared = true;
        if (firstSlotThisRound)
        {
            if (!RolledByRound)
            {
                actor.Creature.Rolled.Clear();
            }

            CountDown(actor, atStart: true);
            if (actor.SurprisedRounds > 0)
            {
                Record(new TurnSkippedFact(actor.DisplayName, "surprised"), subject: actor);
                FinishCurrentTurn();
                return;
            }

            RunTurnBoundary(CombatBoundary.TurnStart, actor, downed: false);
        }
        else if (actor.SurprisedRounds > 0)
        {
            Record(new TurnSkippedFact(actor.DisplayName, "surprised"), subject: actor);
            FinishCurrentTurn();
            return;
        }

        TakeTurn(actor);
    }

    /// <summary>A creature's turn once its start has passed: it flees, can't act, acts by itself or waits for its player.</summary>
    private void TakeTurn(Combatant actor)
    {
        if (actor.Defeated)
        {
            FinishCurrentTurn();
            return;
        }

        if (IsActionSlotsSchedule && TryResolvePendingCastSlot(actor))
        {
            FinishCurrentTurn();
            return;
        }

        if (ShouldFlee(actor))
        {
            Flee(actor);
            FinishCurrentTurn();
            return;
        }

        if (EvaluateCreatureMorale(actor))
        {
            FinishCurrentTurn();
            return;
        }

        if (PreventingCondition(actor) is Definition preventing)
        {
            Record(new TurnSkippedFact(actor.DisplayName, preventing.Name.ToLowerInvariant()), subject: actor);
            FinishCurrentTurn();
            return;
        }

        Refill(actor);
        if (_plan is RoundPlan plan)
        {
            plan.Planners.Add(actor.Id);
            plan.Waiting.Add(actor.Id);
            FinishCurrentTurn();
            return;
        }

        if (AskCombatOrderHook("execute", actor, ActiveSlot?.ActionId, null, ActiveSlot?.TargetIds))
        {
            FinishCurrentTurn();
            return;
        }

        if (IsActionSlotsSchedule && TryExecuteScheduledAction(actor))
        {
            FinishCurrentTurn();
            return;
        }

        if (actor.Controller == CombatControlMode.Automatic)
        {
            ResolveAutomaticTurn(actor);
            FinishCurrentTurn();
            return;
        }

        CombatDecision decision = BuildDecision(actor);
        if (decision.Actions.Count == 0 && decision.Moves.Count == 0)
        {
            Record(new TurnSkippedFact(actor.DisplayName, "no action it can take"), subject: actor);
            FinishCurrentTurn();
            return;
        }

        _pendingDecision = decision;
        _phase = CombatPhase.AwaitingAction;
    }

    /// <summary>Takes the rest of an automatic turn. <paramref name="acted"/> says it has already taken an action, before a player's choice held it up.</summary>
    private void ResolveAutomaticTurn(Combatant actor, bool acted = false)
    {
        if (!acted && TryRunAiChooseActionHook(actor))
        {
            return;
        }

        if (HasBehavior(actor))
        {
            ResolveBehaviorAutomaticTurn(actor);
            return;
        }

        if (_plan is RoundPlan plan)
        {
            ChooseOrders(plan, actor);
            return;
        }

        List<UseOption> rejectedPrices = [];
        while (!actor.Defeated && StandingSides() > 1)
        {
            (UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)? chosen = Choose(actor, rejectedPrices);
            if (chosen is not { } selected)
            {
                break;
            }

            (UseOption use, List<Combatant> targets, IReadOnlyDictionary<string, decimal>? spellCosts, int? portionCount) = selected;
            TryChooseUsePower(actor, use, null, out int autoPower, out int autoMaxPower, out _);
            using SpellInUse spell = UseSpell(use.Spell ?? use.DeviceSpell, autoPower, autoMaxPower);
            if (!TryResolveSpellCosts(
                actor,
                use,
                autoPower,
                autoMaxPower,
                spellCosts,
                offeredPoolCosts: null,
                out IReadOnlyDictionary<string, decimal>? committedSpellCosts,
                out IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts,
                out _))
            {
                // A random price belongs to the selected action. Once this
                // selection proves unaffordable, skip this exact use for the
                // current automatic turn and let the normal ordering choose
                // a different action without drawing it again.
                rejectedPrices.Add(use);
                continue;
            }

            ResolveChosenAction(
                actor,
                use,
                targets,
                null,
                committedPortions: portionCount,
                committedSpellCosts: committedSpellCosts,
                committedSpellPoolCosts: committedSpellPoolCosts,
                explicitTargets: false);
            acted = true;
        }

        if (!acted && !actor.Defeated)
        {
            Record(new TurnSkippedFact(actor.DisplayName, "no action it can take"), subject: actor);
        }
    }

    /// <summary>Pays for a use a player, a schedule or the creature itself chose, and resolves it on the targets it can take.</summary>
    private void ResolveChosenAction(
        Combatant actor,
        UseOption use,
        List<Combatant> targets,
        IReadOnlyList<Cell>? path,
        bool alreadyPaid = false,
        int? committedMaxTargets = null,
        decimal? committedTargetBudget = null,
        int? rollsBefore = null,
        IReadOnlyList<DiceRoll>? committedRolls = null,
        int? committedPortions = null,
        IReadOnlyDictionary<string, decimal>? committedSpellCosts = null,
        IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts = null,
        bool explicitTargets = false,
        Cell? targetCell = null,
        bool resolvingPendingCast = false)
    {
        if (!resolvingPendingCast && _plan is null)
        {
            decimal delay = ComputeActionDelay(actor, use);
            if (delay > 0m)
            {
                int? queuedMaxTargets = committedMaxTargets;
                decimal? queuedTargetBudget = committedTargetBudget;
                if (!alreadyPaid)
                {
                    if (HasTargetCap(use.Action))
                    {
                        int availableForMax = HasAreaShape(use) && _field is not null
                            ? Math.Max(1, Everyone.Count())
                            : targets.Count;
                        if (!PayAndCommitTargets(actor, use, use.Action, committedSpellCosts, committedSpellPoolCosts, availableForMax, out queuedMaxTargets, out queuedTargetBudget))
                        {
                            return;
                        }
                    }
                    else
                    {
                        Spend(actor, use.Action);
                        PayUse(actor, use, committedSpellCosts, committedSpellPoolCosts, payItem: false);
                    }
                }

                // Capture the exact UseOption (including DeviceSpellId and UseId) BEFORE default item/scroll
                // erasure or depletion so delayed resolution restores the exact spell (#13370 R13370-13).
                CombatUseState capturedUse = CaptureUse(actor, use);

                // For delayed items/devices, ask item.use hook ONCE before default charge/scroll payment so hooks
                // see untouched charges and can claim/preserve them; otherwise spend immediately to prevent
                // double-queuing a single remaining charge (#13370 R13370-9 & R13370-12).
                if (use.Item is not null)
                {
                    if (AskItemUseHook(actor, use, targets))
                    {
                        string targetDesc = targets.Count > 0 ? string.Join(", ", targets.Select(target => target.DisplayName)) : "nobody";
                        Record(new ActionFact(actor.DisplayName, use.Name, targetDesc, use.Action, use.Spell, use.Item), subject: actor, targets: targets);
                        RaiseCombatActionResolved(
                            actor,
                            use,
                            use.Item,
                            use.Spell ?? use.DeviceSpell,
                            isItemUse: true,
                            isReaction: _interrupted.Count > 0,
                            targets.Select(t => t.Id).ToList(),
                            succeeded: true,
                            hit: true,
                            outcome: "handled",
                            damageDealt: 0m,
                            hits: 0,
                            misses: 0,
                            defeatedTargets: []);
                        return;
                    }

                    PayItemUse(actor, use);
                }

                if (QueueDelayedCast(actor, use, targets, targetCell, delay, queuedMaxTargets, queuedTargetBudget, capturedUse, explicitTargets))
                {
                    return;
                }
            }
        }

        bool fromArea = HasAreaShape(use) && _field is not null;
        if (fromArea)
        {
            targets = ResolveAreaTargets(actor, use, targetCell, targets.FirstOrDefault(), out _);
            explicitTargets = true;
        }

        if (!alreadyPaid && HasTargetCap(use.Action))
        {
            rollsBefore = _dice.Rolls.Count;
            if (!PayAndCommitTargets(actor, use, use.Action, committedSpellCosts, committedSpellPoolCosts, targets.Count, out committedMaxTargets, out committedTargetBudget))
            {
                return;
            }

            alreadyPaid = true;
        }
        else if (!alreadyPaid)
        {
            Spend(actor, use.Action);
        }

        Act(
            actor,
            use,
            targets,
            explicitTargets ? targets : null,
            committedMaxTargets,
            rollsBefore,
            alreadyPaid,
            committedRolls,
            committedPortions,
            committedSpellCosts,
            committedSpellPoolCosts,
            path,
            itemAlreadyPaid: resolvingPendingCast,
            committedTargetBudget: committedTargetBudget,
            preserveTargetOrder: explicitTargets && (!fromArea || committedTargetBudget is null));
    }

    private void FinishCurrentTurn()
    {
        if (_activeActor is null)
        {
            return;
        }

        if (_turnPrepared && !TurnsEndWithRound)
        {
            _turnPrepared = false;
            EndTurn(_activeActor);
        }

        if (_plan is RoundPlan plan)
        {
            // Only a turn that started ends with the round.
            if (plan.Stage == RoundPlanStage.Starting && !_turnPrepared)
            {
                _endedTurns.Add(_activeActor);
            }

            plan.Waiting.RemoveAll(id => plan.Stage == RoundPlanStage.Ordering && id == _activeActor.Id);
            _turnTime = CombatTurnTime.None;
        }

        if (ActiveSlot is CombatScheduleSlotState slot)
        {
            SetSlot(slot with { Executed = true });
            _activeSlotId = null;
        }

        _tookTurns.Add(_activeActor);
        OweTurnTime();
        ClearPendingTargetSelection();
        _turn = null;
        _turnPrepared = false;
        _activeActor = null;
        _pendingDecision = null;
    }

    private void FinishRound()
    {
        if (TurnsEndWithRound)
        {
            foreach (Combatant actedMember in _tookTurns.ToList())
            {
                if (_endedTurns.Add(actedMember) && !actedMember.Defeated && !actedMember.Escaped)
                {
                    _activeActor = actedMember;
                    _turn = actedMember;
                    EndTurn(actedMember);
                    _turn = null;
                    _activeActor = null;
                }
            }
        }

        RunDownedTurnsForLiveRound();
        TickTimedEffects("round_end", null);
        TickTimedEffects("round_end", null, fallbackRoundEnd: true);
        FinishRoundAfterEffects();
    }

    private void FinishRoundAfterEffects()
    {
        TickCellFieldsAtRoundEnd();
        TickCombatLightingAtRoundEnd();
        _roundOpen = false;
        _activeSlotId = null;
        _order = ElectiveInitiative ? [] : _order;
        _tookTurns.Clear();
        _endedTurns.Clear();
        _plan = null;
        int? winner = Winner();
        if (winner is not null || StandingSides() <= 1 || _round >= _maxRounds)
        {
            EndCombat(winner);
        }
    }

    private void RunDownedTurnsForLiveRound()
    {
        if (!DownedConditions || StandingSides() <= 1)
        {
            return;
        }

        foreach (Combatant downed in Everyone.Where(member => member.Defeated && !member.Escaped && !_tookTurns.Contains(member)).ToList())
        {
            _activeActor = downed;
            _turn = downed;
            DownedTurn(downed);
            _turn = null;
            _activeActor = null;
            _tookTurns.Add(downed);
        }
    }

    private void EndCombat(int? winner)
    {
        if (_phase == CombatPhase.Ended)
        {
            return;
        }

        RevertPartyTemporaryEffectsOnCombatEnd();
        foreach (Combatant member in Everyone)
        {
            StopCountingTurns(member);
        }

        _pendingDecision = null;
        _turn = null;
        _activeActor = null;
        _plan = null;
        _phase = CombatPhase.Ended;
        Record(new EndFact(winner is int side ? _sides[side].Name : null, _round));
    }

    private void SetCombatMoment(int round)
    {
        CombatMoment moment = new(
            round,
            Everyone.Any(member => member.SurprisedRounds > 0),
            Distance,
            Nearest,
            CanSee,
            AlliesNear,
            Tick: _currentTick,
            Slot: ActiveSlot?.SlotIndex ?? 0,
            EffectPower: TimedEffectPowerFor,
            SideMetric: SideMetricFor,
            LeaderDown: IsLeaderDown);
        _evaluator.Combat = moment;
        _previewEvaluator.Combat = moment;
    }

    private CombatResult RunAllAutomatic(int maxRounds)
    {
        foreach (Combatant member in Everyone)
        {
            member.Controller = CombatControlMode.Automatic;
        }

        Start(maxRounds);
        while (_phase != CombatPhase.Ended)
        {
            if (_pendingDecision is null)
            {
                Advance();
                continue;
            }

            throw new InvalidOperationException("Automatic combat reached an unresolved decision.");
        }

        return new CombatResult(
            _facts,
            Winner(),
            _round,
            _sides,
            _track,
            _fledSide,
            CollectBehaviorTraces ? _behaviorTraces.ToArray() : null,
            SurrenderedSide: _surrenderedSide,
            DroppedItems: _droppedItems.Count > 0 ? _droppedItems.ToArray() : null);
    }
}
