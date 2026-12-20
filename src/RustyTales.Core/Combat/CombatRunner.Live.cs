using System.Text.Json;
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
    private IReadOnlyList<Cell>? _requestedPath;
    private bool _requestedPathConsumed;
    private IReadOnlyList<Combatant>? _requestedTargets;
    private UseOption? _pendingTargetUse;
    private Combatant? _pendingTargetActor;
    private List<Combatant> _pendingTargetCandidates = [];
    private int? _pendingTargetCap;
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
                int? winner = Winner();
                if (winner is not null || StandingSides() <= 1 || (_round >= _maxRounds && !_roundOpen))
                {
                    EndCombat(winner);
                    break;
                }

                if (!_roundOpen)
                {
                    BeginRound();
                }

                Combatant? next = NextActor();
                if (next is null)
                {
                    FinishRound();
                    continue;
                }

                BeginTurn(next);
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
                member.Creature.Monster?.QualifiedId,
                member.Summoned,
                member.Creature.Conditions.Count == 0
                    ? null
                    : member.Creature.Conditions.Select(condition => condition.QualifiedId).ToList(),
                member.Depth,
                member.Board,
                _evaluator.AllLocationDefenses(member.Creature, _combat),
                member.OriginalSide >= 0 ? member.OriginalSide : member.Side,
                member.ActiveTransform?.TransformedMonsterId)).ToList(),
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
        };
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
            || _pendingTargetCap is not int cap)
        {
            return;
        }

        List<Combatant> candidates = _pendingTargetCandidates.ToList();
        Definition? committedSpell = _pendingTargetSpell;
        int committedPower = _pendingTargetSpellPower;
        int committedMaxPower = _pendingTargetSpellMaxPower;
        int? rollsBefore = _pendingTargetRollStart;
        bool restoredRolls = _pendingTargetRollsRestored;
        IReadOnlyList<DiceRoll>? committedRolls = restoredRolls ? _pendingTargetRolls : null;
        ClearPendingTargetSelection();
        _pendingDecision = null;
        Definition? prevSpell = _activeSpell;
        int prevPower = _activeSpellPower;
        int prevMaxPower = _activeSpellMaxPower;
        if (committedSpell is not null)
        {
            _activeSpell = committedSpell;
            _activeSpellPower = committedPower;
            _activeSpellMaxPower = committedMaxPower;
        }
        try
        {
            ResolveChosenAction(
                actor,
                use,
                candidates,
                path: null,
                alreadyPaid: true,
                committedMaxTargets: cap,
                rollsBefore: restoredRolls ? null : rollsBefore,
                committedRolls: committedRolls,
                explicitTargets: false);
        }
        finally
        {
            _activeSpell = prevSpell;
            _activeSpellPower = prevPower;
            _activeSpellMaxPower = prevMaxPower;
        }

        ResolveAutomaticTurn(actor);
    }

    public CombatCommandResult Submit(CombatCommand command)
    {
        if (_phase is CombatPhase.NotStarted)
        {
            return CombatCommandResult.Refused("Combat has not started.", Observe());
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
        CombatActionChoice? choice = _pendingDecision!.Actions.FirstOrDefault(candidate => candidate.Id == command.ActionId);
        if (choice is null)
        {
            List<CombatActionChoice> byActionId = _pendingDecision.Actions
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
                    return Refused($"Action '{command.ActionId}' is ambiguous for {actor.Name}: {options}. Specify an exact choice id.");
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
            return Refused($"Action '{command.ActionId}' is not a legal action for {actor.Name}.");
        }

        UseOption? use = FindUse(actor, choice.Id);
        if (use is null)
        {
            return Refused("That action is no longer available to the active actor.");
        }

        // Contemporary free tactical movement: a pure movement action with an explicit
        // path to any reachable cell does not need an enemy target.
        bool freeMoveCandidate = choice.IsMoveAction
            && command.Path is not null
            && command.Path.Count > 0
            && (command.TargetIds.Count == 0 || (command.TargetIds.Count == 1 && command.TargetIds[0] == actor.Id));
        if (freeMoveCandidate)
        {
            if (!Affordable(actor, use.Action))
            {
                return Refused($"{actor.Name} cannot afford {use.Name}.");
            }

            if ((use.Spell is not null || use.DeviceSpell is not null) && _setup?.AntiMagic == true)
            {
                return Refused("Magic fails in an anti-magic zone.");
            }

            if (use.Spell is Definition moveSpell && !actor.CanCast(moveSpell))
            {
                return Refused($"{actor.Name} cannot cast {use.Name}.");
            }

            if (use.DeviceSpell is not null && !CanKnowDeviceSpell(actor, use))
            {
                return Refused($"{actor.Name} does not know {use.DeviceSpell.Name}.");
            }

            if (!actor.CanUseItem(use))
            {
                return Refused($"{actor.Name} has no uses remaining for {use.Name}.");
            }

            Definition? prevMoveSpell = _activeSpell;
            int prevMovePower = _activeSpellPower;
            int prevMoveMaxPower = _activeSpellMaxPower;
            int moveChosenPower = 1;
            int moveChosenMaxPower = 1;
            if (use.Spell is Definition castMoveSpell)
            {
                RustyTales.Core.Domains.SpellPowerBounds moveBounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, castMoveSpell, _dice);
                if (!RustyTales.Core.Domains.SpellPower.TryChoosePower(moveBounds, command.Power, castMoveSpell, out moveChosenPower, out string? movePowerError))
                {
                    return Refused(movePowerError!);
                }

                moveChosenMaxPower = moveBounds.Max;
                _activeSpell = castMoveSpell;
                _activeSpellPower = moveChosenPower;
                _activeSpellMaxPower = moveChosenMaxPower;
            }
            else if (use.DeviceSpell is Definition moveDevSpell)
            {
                RustyTales.Core.Domains.SpellPowerBounds devBounds = ResolveUsePowerBounds(actor, use, _dice);
                moveChosenPower = command.Power ?? devBounds.Default;
                if (moveChosenPower < devBounds.Min || moveChosenPower > devBounds.Max)
                {
                    return Refused($"{use.Name} can only invoke {moveDevSpell.Name} at power {devBounds.Min}–{devBounds.Max} (requested {moveChosenPower}).");
                }

                moveChosenMaxPower = devBounds.Max;
                _activeSpell = moveDevSpell;
                _activeSpellPower = moveChosenPower;
                _activeSpellMaxPower = moveChosenMaxPower;
            }

            try
            {
                // Validate path reachability at the chosen power (not power 1) so power-scaled
                // movement spells like Blink accept legal higher-power destinations and reject
                // destinations beyond the selected power (R12003-15).
                bool validPath = (use.Spell is not null || use.DeviceSpell is not null)
                    ? FreeMoveChoices(actor, use, preview: false, powerOverride: moveChosenPower, maxPowerOverride: moveChosenMaxPower)
                        .Any(move => move.Path.SequenceEqual(command.Path!))
                    : HasFreeMovementPath(choice, command.Path!);
                if (!validPath)
                {
                    return Refused("The requested movement path is obstructed, out of range or unaffordable for the selected power.");
                }

                CombatActionChoice moveCommittedChoice = choice;
                IReadOnlyDictionary<string, decimal>? moveSpellCosts = choice.SpellCosts;
                IReadOnlyDictionary<string, decimal>? moveSpellPoolCosts = choice.SpellPoolCosts;
                if (PricedSpellOf(use) is not null
                    && !TryCommitSpellCosts(
                        actor,
                        use,
                        moveCommittedChoice,
                        moveChosenPower,
                        moveChosenMaxPower,
                        out moveCommittedChoice,
                        out moveSpellCosts,
                        out moveSpellPoolCosts,
                        out string? moveSpellReason,
                        out bool moveNewlyCommitted,
                        out bool moveConsumedRandomness))
                {
                    if (moveNewlyCommitted || moveConsumedRandomness)
                    {
                        return AcceptedCommittedSpellPrice(
                            actor,
                            use,
                            moveSpellReason!,
                            removeFailedChoice: (moveConsumedRandomness && moveSpellCosts is null)
                                || (_resolvingBehavior && moveNewlyCommitted));
                    }

                    return Refused(moveSpellReason!);
                }

                ResolveChosenAction(
                    actor,
                    use,
                    [actor],
                    command.Path,
                    committedPortions: choice.PortionCount,
                    committedSpellCosts: moveSpellCosts,
                    committedSpellPoolCosts: moveSpellPoolCosts,
                    explicitTargets: true);
                _pendingDecision = null;
                return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
            }
            finally
            {
                _activeSpell = prevMoveSpell;
                _activeSpellPower = prevMovePower;
                _activeSpellMaxPower = prevMoveMaxPower;
            }
        }

        string targetKind = use.Action.Json.GetProperty("target").GetString()!;
        bool hasMaximumTargets = HasMaximumTargets(use.Action);
        bool hasPortions = use.Action.Json.TryGetProperty("portions", out _);
        if (!hasMaximumTargets
            && !hasPortions
            && targetKind is not ("all_enemies" or "all_allies" or "enemy_group" or "ally_group")
            && command.TargetIds.Count != 1)
        {
            return Refused($"Action '{use.Name}' accepts exactly one target.");
        }

        if (hasPortions && choice.PortionCount is int portionCount && command.TargetIds.Count > portionCount)
        {
            return Refused($"Action '{use.Name}' has only {portionCount} portion{(portionCount == 1 ? "" : "s")}; choose at most one target per portion.");
        }

        List<Combatant> candidates = [];
        foreach (CombatTargetChoice offered in choice.Targets)
        {
            Combatant? candidate = Find(offered.Id);
            if (candidate is null)
            {
                return Refused($"Target '{offered.Id}' is no longer in the combat.");
            }

            candidates.Add(candidate);
        }

        List<Combatant> targets = [];
        foreach (string targetId in command.TargetIds)
        {
            Combatant? target = candidates.FirstOrDefault(candidate => candidate.Id == targetId);
            if (target is null)
            {
                return Refused($"Target '{targetId}' is not legal for {use.Name}.");
            }

            targets.Add(target);
        }

        if (targets.Count == 0 && !HasMaximumTargets(use.Action))
        {
            return Refused($"Action '{use.Name}' needs at least one target.");
        }

        if (targets.Count == 0)
        {
            if (command.Path is not null && !ActionHasMove(use.Action))
            {
                return Refused($"Action '{use.Name}' does not move.");
            }

            if (command.Path is not null)
            {
                return Refused("Choose targets before selecting a movement path.");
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
                return Refused(cardinalityReason!);
            }

            if (command.Path is not null && !ActionHasMove(use.Action))
            {
                return Refused($"Action '{use.Name}' does not move.");
            }

            if (command.Path is not null
                && !HasMovementPath(choice, targets[0].Id, command.Path))
            {
                return Refused("The requested movement path is obstructed, out of range or unaffordable for the selected target.");
            }
        }

        if (!Affordable(actor, use.Action))
        {
            return Refused($"{actor.Name} cannot afford {use.Name}.");
        }

        if ((use.Spell is not null || use.DeviceSpell is not null) && _setup?.AntiMagic == true)
        {
            return Refused("Magic fails in an anti-magic zone.");
        }

        if (use.Spell is Definition spell && !actor.CanCast(spell))
        {
            return Refused($"{actor.Name} cannot cast {use.Name}.");
        }

        if (use.DeviceSpell is not null && !CanKnowDeviceSpell(actor, use))
        {
            return Refused($"{actor.Name} does not know {use.DeviceSpell.Name}.");
        }

        if (!actor.CanUseItem(use))
        {
            return Refused($"{actor.Name} has no uses remaining for {use.Name}.");
        }

        Definition? prevSpell = _activeSpell;
        int prevPower = _activeSpellPower;
        int prevMaxPower = _activeSpellMaxPower;
        int chosenPower = 1;
        int chosenMaxPower = 1;
        if (use.Spell is Definition castSpell)
        {
            RustyTales.Core.Domains.SpellPowerBounds powerBounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, castSpell, _dice);
            if (!RustyTales.Core.Domains.SpellPower.TryChoosePower(powerBounds, command.Power, castSpell, out chosenPower, out string? powerError))
            {
                return Refused(powerError!);
            }

            chosenMaxPower = powerBounds.Max;
            _activeSpell = castSpell;
            _activeSpellPower = chosenPower;
            _activeSpellMaxPower = chosenMaxPower;
        }
        else if (use.DeviceSpell is Definition devSpell)
        {
            RustyTales.Core.Domains.SpellPowerBounds devBounds = ResolveUsePowerBounds(actor, use, _dice);
            chosenPower = command.Power ?? devBounds.Default;
            if (chosenPower < devBounds.Min || chosenPower > devBounds.Max)
            {
                return Refused($"{use.Name} can only invoke {devSpell.Name} at power {devBounds.Min}–{devBounds.Max} (requested {chosenPower}).");
            }

            chosenMaxPower = devBounds.Max;
            _activeSpell = devSpell;
            _activeSpellPower = chosenPower;
            _activeSpellMaxPower = chosenMaxPower;
        }

        try
        {
            if (targets.Count == 0 && HasMaximumTargets(use.Action))
            {
                return CommitTargetSelection(actor, use, choice, candidates, chosenPower, chosenMaxPower);
            }

            CombatActionChoice committedChoice = choice;
            IReadOnlyDictionary<string, decimal>? committedSpellCosts = choice.SpellCosts;
            IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts = choice.SpellPoolCosts;
            if (PricedSpellOf(use) is not null
                && !TryCommitSpellCosts(
                    actor,
                    use,
                    committedChoice,
                    chosenPower,
                    chosenMaxPower,
                    out committedChoice,
                    out committedSpellCosts,
                    out committedSpellPoolCosts,
                    out string? spellReason,
                    out bool newlyCommitted,
                    out bool consumedRandomness))
            {
                if (newlyCommitted || consumedRandomness)
                {
                    return AcceptedCommittedSpellPrice(
                        actor,
                        use,
                        spellReason!,
                        removeFailedChoice: (consumedRandomness && committedSpellCosts is null)
                            || (_resolvingBehavior && newlyCommitted));
                }

                return Refused(spellReason!);
            }

            if (PricedSpellOf(use) is not null)
            {
                choice = committedChoice;
            }

            if (HasMaximumTargets(use.Action))
            {
                return CommitExplicitTargetSelection(actor, use, targets, command.Path, committedSpellCosts, committedSpellPoolCosts, choice.PortionCount);
            }

            ResolveChosenAction(
                actor,
                use,
                targets,
                command.Path,
                committedPortions: choice.PortionCount,
                committedSpellCosts: committedSpellCosts,
                committedSpellPoolCosts: committedSpellPoolCosts,
                explicitTargets: true);
            _pendingDecision = null;
            return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
        }
        finally
        {
            _activeSpell = prevSpell;
            _activeSpellPower = prevPower;
            _activeSpellMaxPower = prevMaxPower;
        }
    }

    private CombatCommandResult CommitTargetSelection(Combatant actor, UseOption use, CombatActionChoice choice, IReadOnlyList<Combatant> candidates, int chosenPower, int chosenMaxPower)
    {
        CombatActionChoice committedChoice = choice;
        IReadOnlyDictionary<string, decimal>? committedSpellCosts = choice.SpellCosts;
        IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts = choice.SpellPoolCosts;
        if (PricedSpellOf(use) is not null
            && !TryCommitSpellCosts(
                actor,
                use,
                choice,
                chosenPower,
                chosenMaxPower,
                out committedChoice,
                out committedSpellCosts,
                out committedSpellPoolCosts,
                out string? spellReason,
                out bool newlyCommitted,
                out bool consumedRandomness))
        {
            if (newlyCommitted || consumedRandomness)
            {
                return AcceptedCommittedSpellPrice(
                    actor,
                    use,
                    spellReason!,
                    removeFailedChoice: (consumedRandomness && committedSpellCosts is null)
                        || (_resolvingBehavior && newlyCommitted));
            }

            return Refused(spellReason!);
        }

        if (PricedSpellOf(use) is not null)
        {
            choice = committedChoice;
        }

        int rollsBefore = _dice.Rolls.Count;
        Spend(actor, use.Action);
        PayUse(actor, use, committedSpellCosts, committedSpellPoolCosts, payItem: false);
        decimal maximum = Number(use.Action, "$.max_targets", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy));
        int cap = (int)Math.Clamp(decimal.Floor(maximum), 0, candidates.Count);
        if (cap == 0)
        {
            HandleZeroTargetItemUse(actor, use);
            _pendingDecision = null;
            return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
        }

        _pendingTargetUse = use;
        _pendingTargetActor = actor;
        _pendingTargetCandidates = candidates.ToList();
        _pendingTargetCap = cap;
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
            MaximumTargets: cap);
        _phase = CombatPhase.AwaitingAction;
        return CombatCommandResult.AcceptedResult(Observe());
    }

    private CombatCommandResult CommitExplicitTargetSelection(
        Combatant actor,
        UseOption use,
        List<Combatant> targets,
        IReadOnlyList<Cell>? path,
        IReadOnlyDictionary<string, decimal>? committedSpellCosts,
        IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts,
        int? committedPortions)
    {
        int rollsBefore = _dice.Rolls.Count;
        Spend(actor, use.Action);
        PayUse(actor, use, committedSpellCosts, committedSpellPoolCosts, payItem: false);
        decimal maximum = Number(use.Action, "$.max_targets", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy));
        int cap = (int)Math.Clamp(decimal.Floor(maximum), 0, targets.Count);
        if (cap == 0)
        {
            HandleZeroTargetItemUse(actor, use);
            _pendingDecision = null;
            return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
        }

        ResolveChosenAction(
            actor,
            use,
            targets,
            path,
            alreadyPaid: true,
            committedMaxTargets: cap,
            rollsBefore: rollsBefore,
            committedRolls: null,
            committedPortions: committedPortions,
            committedSpellCosts: committedSpellCosts,
            committedSpellPoolCosts: committedSpellPoolCosts,
            explicitTargets: true);
        _pendingDecision = null;
        return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
    }

    private CombatCommandResult SubmitCommittedTargets(CombatCommand.UseAction command)
    {
        if (_pendingTargetActor is null || _pendingTargetUse is null || _pendingTargetCap is not int cap || _pendingDecision is null)
        {
            return Refused("There is no committed target choice to answer.");
        }

        if (_pendingDecision.ActionId is not null && command.ActionId != _pendingDecision.ActionId)
        {
            return Refused("That target choice belongs to another action.");
        }

        if (command.TargetIds.Count == 0 || command.TargetIds.Count > cap)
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
        Definition? committedSpell = _pendingTargetSpell;
        int committedPower = _pendingTargetSpellPower;
        int committedMaxPower = _pendingTargetSpellMaxPower;
        int? rollsBefore = _pendingTargetRollStart;
        bool restoredRolls = _pendingTargetRollsRestored;
        IReadOnlyList<DiceRoll>? committedRolls = restoredRolls ? _pendingTargetRolls : null;
        ClearPendingTargetSelection();
        Definition? prevSpell = _activeSpell;
        int prevPower = _activeSpellPower;
        int prevMaxPower = _activeSpellMaxPower;
        if (committedSpell is not null)
        {
            _activeSpell = committedSpell;
            _activeSpellPower = committedPower;
            _activeSpellMaxPower = committedMaxPower;
        }
        try
        {
            ResolveChosenAction(actor, use, targets, command.Path, alreadyPaid: true, committedMaxTargets: cap, rollsBefore: restoredRolls ? null : rollsBefore, committedRolls: committedRolls, explicitTargets: true);
        }
        finally
        {
            _activeSpell = prevSpell;
            _activeSpellPower = prevPower;
            _activeSpellMaxPower = prevMaxPower;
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
        bool hasMaximum = HasMaximumTargets(action);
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
        return count is decimal known
            ? (int)Math.Clamp(decimal.Floor(known), 0, int.MaxValue)
            : null;
    }

    private int? PreviewSwingCount(Combatant actor, UseOption use, Combatant? target)
    {
        decimal? count = PreviewNumber(use.Action, "$.swings", new Scope(actor.Creature, target?.Creature, use.Parameters, Item: use.ItemCopy));
        return count is decimal known
            ? (int)Math.Clamp(decimal.Floor(known), 0, int.MaxValue)
            : null;
    }

    private CombatCommandResult Refused(string reason) => CombatCommandResult.Refused(reason, Observe());

    private CombatCommandResult AcceptedCommittedSpellPrice(
        Combatant actor,
        UseOption use,
        string reason,
        bool removeFailedChoice = false)
    {
        if (removeFailedChoice)
        {
            if (UseId(actor, use) is string actionId)
            {
                _behaviorRejectedActionIds?.Add(actionId);
                RemovePendingActionChoice(actionId);
            }
        }

        Record(new TurnSkippedFact(actor.DisplayName, reason), subject: actor);
        return CombatCommandResult.AcceptedResult(Observe());
    }

    private CombatDecision BuildDecision(Combatant actor)
    {
        List<CombatActionChoice> actions = [];
        HashSet<int> includedUses = [];
        foreach ((UseOption use, List<Combatant> candidates, IReadOnlyDictionary<string, decimal>? spellCosts, int? portionCount) in EnumerateOptions(actor, preview: true, allCandidates: true))
        {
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
            int? swingCount = use.Action.Json.TryGetProperty("swings", out _)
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
                PowerDefault: powerDefault));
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
                    : use.Spell is Definition && _setup?.AntiMagic == true
                        ? "Magic fails in an anti-magic zone"
                    : use.Spell is Definition spell && !actor.CanCast(spell)
                        ? "No spell uses remaining"
                        : !available
                            ? "Condition prevents this action"
                            : "No valid targets in range";
                unavailable.Add(new CombatUnavailableAction(
                    actionChoiceId,
                    use.Action.QualifiedId,
                    use.Name,
                    use.Spell?.QualifiedId,
                    cost,
                    TargetKind(use.Action),
                    PreviewRange(actor, use),
                    reason));
            }
        }

        actions = FilterActionChoicesWithHook(actor, actions, unavailable);

        return new CombatDecision(
            $"decision:{actor.Id}:{_round}:{_facts.Count}",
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

    private static string? TargetKind(Definition action) =>
        action.Json.TryGetProperty("target", out JsonElement target) ? target.GetString() : null;

    private static string TargetMode(Definition action)
    {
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

    private static bool ActionHasMove(Definition action) => ContainsOperation(action.Json, "move");

    /// <summary>
    /// True for dedicated tactical movement actions (Stride, Close, Move, etc.) whose
    /// sole effect is moving without a check, escape-only flee, damage, or healing.
    /// </summary>
    private static bool IsPureMoveAction(Definition action)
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

        HashSet<Cell> blocked = BlockedCells(actor);
        Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> paths = Reachable(actor, start, (int)Math.Floor(knownDistance), blocked);
        return paths
            .Where(entry => entry.Key != start)
            .OrderBy(entry => entry.Value.Cost)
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

        HashSet<Cell> blocked = BlockedCells(actor);
        Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> paths = Reachable(actor, start, (int)Math.Floor(allowed), blocked);
        return paths
            .Where(entry => entry.Key != start && MovementDestinationAllowed(entry.Key, goal, within, beyond, away))
            .OrderBy(entry => entry.Value.Cost)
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

    private bool MovementDestinationAllowed(Cell destination, Cell goal, decimal within, decimal? beyond, bool away)
    {
        if (_field!.Zones)
        {
            return away ? beyond is not decimal far || _field.Distance(destination, goal) >= far : _field.Distance(destination, goal) <= within;
        }

        if (away)
        {
            return beyond is not decimal far || _field.Distance(destination, goal) >= far;
        }

        return _field.Distance(destination, goal) <= within && _field.CanSee(destination, goal);
    }

    private HashSet<Cell> BlockedCells(Combatant actor)
    {
        return _field!.Zones
            ? []
            : Everyone.Where(member => member != actor && !member.Defeated && member.Creature.Position is not null)
                .Select(member => member.Creature.Position!.Value)
                .ToHashSet();
    }

    private Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> Reachable(Combatant actor, Cell start, int budget, HashSet<Cell> blocked)
    {
        HashSet<GridCell> blockedGrid = blocked.Select(cell => (GridCell)cell).ToHashSet();
        Dictionary<GridCell, (int Cost, IReadOnlyList<GridCell> Path)> found = GridSearch.ReachableWithin(_field!, start, budget, blockedGrid);
        Dictionary<Cell, (int Cost, IReadOnlyList<Cell> Path)> paths = new(found.Count);
        foreach ((GridCell dest, (int cost, IReadOnlyList<GridCell> steps)) in found)
        {
            paths[dest] = (cost, steps.Select(step => (Cell)step).ToList());
        }

        return paths;
    }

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

    private bool PreviewSpellAffordable(Combatant caster, Definition spell)
    {
        if (RustyTales.Core.Domains.SpellAccess.LevelProblem(_rules, caster.Name, caster.Creature, spell) is not null)
        {
            return false;
        }

        if (!RustyTales.Core.Domains.SpellItemCosts.CanPayCombat(_rules, caster, _sides[caster.Side].Members, spell, out _))
        {
            return false;
        }

        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return true;
        }

        return cost.EnumerateObject().All(entry =>
        {
            Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
            decimal? amount = PreviewNumber(spell, $"$.cost.{entry.Name}", new Scope(caster.Creature, null));
            decimal current = caster.Creature.Tracks.TryGetValue(track.Id, out TrackValue? value) && value.Current is decimal present ? present : 0;
            return amount is null || current >= amount.Value;
        });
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
            Monster = source.Monster,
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

    private Combatant FindUseActor(string id) => Find(id) ?? throw new InvalidOperationException($"Unknown combatant '{id}'.");

    private void BeginRound()
    {
        _round++;
        SetCombatMoment(_round);
        Record(new RoundFact(_round));
        TriggerCellFieldsOnRoundStart();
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
        if (!IsActionSlotsSchedule)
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

            foreach (Definition condition in actor.Creature.Conditions.ToList())
            {
                if (condition.Json.TryGetProperty("each_turn", out JsonElement operations))
                {
                    RunOperations(condition, operations, "$.each_turn", ConditionScope(actor, condition), actor, null);
                    if (actor.Defeated)
                    {
                        FinishCurrentTurn();
                        return;
                    }
                }
            }

            TriggerCellFieldsOnTurnStart(actor);
            if (actor.Defeated)
            {
                FinishCurrentTurn();
                return;
            }
        }
        else if (actor.SurprisedRounds > 0)
        {
            Record(new TurnSkippedFact(actor.DisplayName, "surprised"), subject: actor);
            FinishCurrentTurn();
            return;
        }

        if (ShouldFlee(actor))
        {
            Escape(actor);
            FinishCurrentTurn();
            return;
        }

        Definition? preventing = actor.Creature.Conditions.FirstOrDefault(condition =>
            condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) && prevents.GetBoolean());
        if (preventing is not null)
        {
            Record(new TurnSkippedFact(actor.DisplayName, preventing.Name.ToLowerInvariant()), subject: actor);
            FinishCurrentTurn();
            return;
        }

        Refill(actor);
        if (AskCombatOrderHook("execute", actor, _activeSlot?.ActionId, null, _activeSlot?.TargetIds))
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

    private void ResolveAutomaticTurn(Combatant actor)
    {
        if (HasBehavior(actor))
        {
            ResolveBehaviorAutomaticTurn(actor);
            return;
        }

        bool acted = false;
        List<UseOption> rejectedPrices = [];
        while (!actor.Defeated && StandingSides() > 1)
        {
            (UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)? chosen = Choose(actor, rejectedPrices);
            if (chosen is not { } selected)
            {
                break;
            }

            (UseOption use, List<Combatant> targets, IReadOnlyDictionary<string, decimal>? spellCosts, int? portionCount) = selected;
            Definition? prevSpell = _activeSpell;
            int prevPower = _activeSpellPower;
            int prevMaxPower = _activeSpellMaxPower;
            int autoPower = 1;
            int autoMaxPower = 1;
            if (use.Spell is Definition autoSpell)
            {
                RustyTales.Core.Domains.SpellPowerBounds autoBounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, autoSpell, _dice);
                autoPower = autoBounds.Default;
                autoMaxPower = autoBounds.Max;
                _activeSpell = autoSpell;
                _activeSpellPower = autoPower;
                _activeSpellMaxPower = autoMaxPower;
            }
            else if (use.DeviceSpell is Definition autoDevSpell)
            {
                RustyTales.Core.Domains.SpellPowerBounds autoDevBounds = ResolveUsePowerBounds(actor, use, _dice);
                autoPower = autoDevBounds.Default;
                autoMaxPower = autoDevBounds.Max;
                _activeSpell = autoDevSpell;
                _activeSpellPower = autoPower;
                _activeSpellMaxPower = autoMaxPower;
            }

            try
            {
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
            finally
            {
                _activeSpell = prevSpell;
                _activeSpellPower = prevPower;
                _activeSpellMaxPower = prevMaxPower;
            }
        }

        if (!acted && !actor.Defeated)
        {
            Record(new TurnSkippedFact(actor.DisplayName, "no action it can take"), subject: actor);
        }
    }

    private void ResolveChosenAction(
        Combatant actor,
        UseOption use,
        List<Combatant> targets,
        IReadOnlyList<Cell>? path,
        bool alreadyPaid = false,
        int? committedMaxTargets = null,
        int? rollsBefore = null,
        IReadOnlyList<DiceRoll>? committedRolls = null,
        int? committedPortions = null,
        IReadOnlyDictionary<string, decimal>? committedSpellCosts = null,
        IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts = null,
        bool explicitTargets = false)
    {
        if (!alreadyPaid)
        {
            Spend(actor, use.Action);
        }

        _requestedPath = path;
        _requestedPathConsumed = false;
        _requestedTargets = targets;
        try
        {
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
                committedSpellPoolCosts);
        }
        finally
        {
            _requestedPath = null;
            _requestedPathConsumed = false;
            _requestedTargets = null;
        }
    }

    private void FinishCurrentTurn()
    {
        if (_activeActor is null)
        {
            return;
        }

        if (_turnPrepared && !IsActionSlotsSchedule)
        {
            EndTurn(_activeActor);
        }

        if (_activeSlot is not null)
        {
            _activeSlot.Executed = true;
            _activeSlot = null;
        }

        _tookTurns.Add(_activeActor);
        ClearPendingTargetSelection();
        _turn = null;
        _turnPrepared = false;
        _activeActor = null;
        _pendingDecision = null;
    }

    private void FinishRound()
    {
        if (IsActionSlotsSchedule)
        {
            foreach (Combatant actedMember in _tookTurns.ToList())
            {
                if (!actedMember.Defeated && !actedMember.Escaped)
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
        _activeSlot = null;
        _order = ElectiveInitiative ? [] : _order;
        _tookTurns.Clear();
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
        _pendingDecision = null;
        _turn = null;
        _activeActor = null;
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
            Slot: _activeSlot?.SlotIndex ?? 0,
            EffectPower: TimedEffectPowerFor);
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
            CollectBehaviorTraces ? _behaviorTraces.ToArray() : null);
    }
}
