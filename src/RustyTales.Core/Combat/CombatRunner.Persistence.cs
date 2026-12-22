using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>Captures and restores a live combat without replaying its setup.</summary>
public sealed partial class CombatRunner
{
    private readonly List<(CombatFact Fact, CombatFactState State)> _capturedFacts = [];

    /// <summary>
    /// Takes a primitive snapshot of the live owner at its current boundary.
    /// The snapshot contains no evaluator, delegate or random-stream handle;
    /// callers can serialize it with <see cref="CombatContinuationState.ToJson"/>.
    /// </summary>
    public CombatContinuationState Capture()
    {
        CombatContinuationState state = new()
        {
            CombatId = _combat.QualifiedId,
            MaxRounds = _maxRounds,
            Phase = _phase,
            Round = _round,
            CombatInitialized = _combatInitialized,
            RoundOpen = _roundOpen,
            TurnPrepared = _turnPrepared,
            RoundElapsedMs = _roundElapsedMs,
            OwedMs = OwedMs,
            TurnTime = _turnTime,
            TurnIndex = _turnIndex,
            ActiveActorId = _activeActor?.Id,
            LastActorId = _lastActor?.Id ?? _lastActorId,
            FledSide = _fledSide,
            Winner = Winner(),
            TurnOrder = _order.Select(member => member.Id).ToList(),
            TookTurns = _tookTurns.Select(member => member.Id).ToList(),
            PendingDecision = _pendingDecision,
            CommittedUse = _pendingTargetUse is UseOption committedUse && _pendingTargetActor is Combatant committedActor ? CaptureUse(committedActor, committedUse) : null,
            CommittedActorId = _pendingTargetActor?.Id,
            CommittedMaximumTargets = _pendingTargetCap,
            CommittedSpellId = _pendingTargetSpell?.QualifiedId,
            CommittedSpellPower = _pendingTargetSpell is not null ? _pendingTargetSpellPower : null,
            CommittedSpellMaxPower = _pendingTargetSpell is not null ? _pendingTargetSpellMaxPower : null,
            CommittedTargetRollStart = _pendingTargetRollStart,
            CommittedTargetRolls = _pendingTargetRolls.ToList(),
            SummonSequence = _summonSequence,
            FiredTriggers = _firedTriggers.Order().ToList(),
            OpenedCells = _openedCells.ToList(),
            TriggerVariables = _triggerVariableChanges.ToList(),
            TriggerEventIds = _triggerEventIds.ToList(),
            NextFieldSequence = _nextFieldSequence,
            ActiveFields = _activeFields.ToList(),
            TimeStop = _timeStop,
            Lighting = _combatLighting,
            RandomScope = _dice.RandomScope,
            NextRandomKey = _dice.NextRandomKey,
            Facts = CaptureFacts(),
        };

        foreach (Combatant member in Everyone)
        {
            state.Controllers[member.Id] = member.Controller;
            state.Combatants.Add(Capture(member));
        }

        CaptureBehaviorContinuation(state);
        CaptureInterrupts(state);
        CaptureScheduleAndEffects(state);

        return state;
    }

    /// <summary>The facts as saved. The fight is captured after every turn, so what an earlier capture described is kept.</summary>
    private List<CombatFactState> CaptureFacts()
    {
        for (int index = 0; index < _facts.Count; index++)
        {
            CombatFact fact = _facts[index];
            if (index < _capturedFacts.Count && ReferenceEquals(_capturedFacts[index].Fact, fact))
            {
                continue;
            }

            (CombatFact, CombatFactState) captured = (fact, new CombatFactState(fact.Kind, fact.Describe(), fact.Rolls, fact.SubjectIds, fact.TargetIds));
            if (index < _capturedFacts.Count)
            {
                _capturedFacts[index] = captured;
            }
            else
            {
                _capturedFacts.Add(captured);
            }
        }

        return _capturedFacts.Take(_facts.Count).Select(captured => captured.State).ToList();
    }

    /// <summary>Returns the terminal result over the same live sides and facts.</summary>
    public CombatResult Result()
    {
        if (_phase != CombatPhase.Ended)
        {
            throw new InvalidOperationException("A live combat has not ended.");
        }

        return new CombatResult(
            _facts,
            Winner(),
            _round,
            _sides,
            _track,
            _fledSide,
            CollectBehaviorTraces ? _behaviorTraces.ToArray() : null,
            _triggerVariableChanges.Count > 0 ? _triggerVariableChanges.ToArray() : null,
            _triggerEventIds.Count > 0 ? _triggerEventIds.ToArray() : null);
    }

    /// <summary>The initialized sides, including their stable IDs and positions.</summary>
    public IReadOnlyList<CombatSide> Sides => _sides;

    /// <summary>
    /// Restores a live owner from a snapshot. The supplied sides must contain
    /// the same stable combatant IDs; they are already constructed by the
    /// caller, so this method never spawns, deploys, starts tracks, surprises
    /// or rolls the fight again.
    /// </summary>
    public static CombatRunner Restore(
        RuleSet rules,
        Definition combat,
        IReadOnlyList<CombatSide> sides,
        DiceRoller dice,
        CombatContinuationState continuation,
        Definition? encounter = null,
        CombatSetup? setup = null,
        ProjectedBattlefield? projected = null)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        CombatRunner runner = new(rules, combat, sides, dice, encounter, setup, initialize: false, projected);
        runner.RestoreContinuation(continuation);
        return runner;
    }

    /// <summary>Applies a snapshot after the no-initialization constructor ran.</summary>
    private void RestoreContinuation(CombatContinuationState state)
    {
        if (state.Format != CombatContinuationState.CurrentFormat)
        {
            throw new ArgumentException($"Combat continuation format {state.Format} is not supported.", nameof(state));
        }

        if (!string.IsNullOrEmpty(state.CombatId) && !string.Equals(state.CombatId, _combat.QualifiedId, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Combat continuation belongs to '{state.CombatId}', not '{_combat.QualifiedId}'.", nameof(state));
        }

        if (state.MaxRounds < 1)
        {
            throw new ArgumentException("Combat continuation max rounds must be positive.", nameof(state));
        }

        if (state.RandomScope is string scope)
        {
            if (!_dice.IsKeyed || !string.Equals(_dice.RandomScope, scope, StringComparison.Ordinal) || _dice.NextRandomKey != state.NextRandomKey)
            {
                throw new ArgumentException("Combat continuation random scope/cursor does not match the supplied keyed dice roller.", nameof(state));
            }
        }
        else if (_dice.IsKeyed)
        {
            throw new ArgumentException("A legacy combat continuation cannot be restored with a keyed dice roller.", nameof(state));
        }

        Dictionary<string, Combatant> members = Everyone.ToDictionary(member => member.Id, StringComparer.Ordinal);
        if (members.Count != Everyone.Count())
        {
            throw new ArgumentException("Combat sides contain duplicate stable combatant IDs.", nameof(state));
        }

        Dictionary<string, CombatItemCopy> sharedItems = new(StringComparer.Ordinal);
        foreach (CombatantState saved in state.Combatants)
        {
            if (!members.TryGetValue(saved.Id, out Combatant? member))
            {
                if (saved.Summoned
                    && !string.IsNullOrWhiteSpace(saved.MonsterId)
                    && saved.Side >= 0
                    && saved.Side < _sides.Count)
                {
                    Definition monster = Resolve(DefinitionTypes.Monster, saved.MonsterId);
                    member = Combatant.FromMonsterState(_rules, monster, saved.Name ?? monster.Name);
                    member.Id = saved.Id;
                    member.Side = saved.Side;
                    member.Summoned = true;
                    member.BindContextCombatSpells(_rules, _combat);
                    member.Uses.AddRange(Combatant.ReadUses(_rules, _combat, "$.actions", member.Creature.Equipment)
                        .Where(common => !member.Uses.Any(own => own.Action == common.Action && own.Name == common.Name)));
                    CombatSide side = _sides[saved.Side];
                    _sides[saved.Side] = new CombatSide(side.Name, [.. side.Members, member]);
                    members[member.Id] = member;
                }
                else
                {
                    throw new ArgumentException($"Combat continuation names unknown combatant '{saved.Id}'.", nameof(state));
                }
            }

            Restore(member, saved, sharedItems);
        }

        UpdateDepths();

        if (state.Combatants.Count != members.Count)
        {
            throw new ArgumentException("Combat continuation does not contain every combatant.", nameof(state));
        }

        _maxRounds = state.MaxRounds;
        _round = state.Round;
        _started = state.Phase != CombatPhase.NotStarted;
        _combatInitialized = state.CombatInitialized;
        _roundOpen = state.RoundOpen;
        _turnPrepared = state.TurnPrepared;
        _roundElapsedMs = state.RoundElapsedMs;
        OwedMs = state.OwedMs;
        _turnTime = state.TurnTime;
        _turnIndex = state.TurnIndex;
        _phase = state.Phase;
        _fledSide = state.FledSide;
        _summonSequence = state.SummonSequence;
        _firedTriggers.Clear();
        foreach (int fired in state.FiredTriggers)
        {
            _firedTriggers.Add(fired);
        }

        _openedCells.Clear();
        foreach (Cell cell in state.OpenedCells)
        {
            _openedCells.Add(cell);
            _field?.OpenCell(cell);
        }

        _triggerVariableChanges.Clear();
        _triggerVariableChanges.AddRange(state.TriggerVariables);
        _triggerEventIds.Clear();
        _triggerEventIds.AddRange(state.TriggerEventIds);
        RestoreActiveFields(state);
        _timeStop = state.TimeStop;
        _combatLighting = state.Lighting;
        RestoreScheduleAndEffects(state);
        InitializeOriginalSides();
        _pendingDecision = state.PendingDecision;
        _activeActor = FindSaved(members, state.ActiveActorId);
        _turn = _activeActor;
        _lastActor = FindSaved(members, state.LastActorId);
        _lastActorId = state.LastActorId;
        _order = state.TurnOrder.Select(id => FindSaved(members, id)!).ToList();
        _tookTurns = state.TookTurns.Select(id => FindSaved(members, id)!).ToHashSet();
        _facts.Clear();
        foreach (CombatFactState fact in state.Facts)
        {
            RestoredCombatFact restored = new(fact.Kind, fact.Description)
            {
                Rolls = fact.Rolls,
                SubjectIds = fact.SubjectIds,
                TargetIds = fact.TargetIds,
            };
            _facts.Add(restored);
        }
        RestoreCommittedCheckFact(state);

        ClearPendingTargetSelection();
        if (state.CommittedActorId is string actorId
            && members.TryGetValue(actorId, out Combatant? actor)
            && state.CommittedUse is CombatUseState committed
            && RestoreCommittedUse(actor, committed) is UseOption use)
        {
            _pendingTargetActor = actor;
            _pendingTargetUse = use;
            _pendingTargetCandidates = Targets(actor, use, preview: true);
            _pendingTargetCap = state.CommittedMaximumTargets;
            _pendingTargetSpell = state.CommittedSpellId is string committedSpellId
                ? _rules.Find(DefinitionTypes.Spell, committedSpellId, out _)
                : null;
            _pendingTargetSpellPower = state.CommittedSpellPower ?? 1;
            _pendingTargetSpellMaxPower = state.CommittedSpellMaxPower ?? 1;
            _pendingTargetRollStart = state.CommittedTargetRollStart is long rollStart ? (int)rollStart : null;
            _pendingTargetRolls = state.CommittedTargetRolls ?? [];
            _pendingTargetRollsRestored = true;
        }
        RestoreInterrupts(state);
        RestoreBehaviorContinuation(state);
        _previewOwners.Clear();
        SetCombatMoment(_round);
    }

    private CombatUseState CaptureUse(Combatant actor, UseOption use) => new(
        use.Action.QualifiedId,
        use.Name,
        use.Spell?.QualifiedId,
        use.FromItem,
        use.ItemKey,
        use.Item?.QualifiedId,
        UseId(actor, use));

    /// <summary>
    /// The use a save names: the one the creature still has, by its ID and
    /// otherwise by what it is, or for an item since used up, the use that
    /// item gives.
    /// </summary>
    private UseOption? RestoreCommittedUse(Combatant actor, CombatUseState saved)
    {
        bool IsSaved(UseOption use) => use.Action.QualifiedId == saved.ActionId
            && use.Name == saved.Name
            && use.Spell?.QualifiedId == saved.SpellId
            && use.FromItem == saved.FromItem
            && use.ItemKey == saved.ItemKey
            && use.Item?.QualifiedId == saved.ItemId;

        if (saved.UseId is string useId && FindUse(actor, useId) is UseOption byId && IsSaved(byId))
        {
            return byId;
        }

        if (actor.Uses.Concat(actor.Reactions.Select(entry => entry.Use)).FirstOrDefault(IsSaved) is UseOption held)
        {
            return held;
        }

        return saved.ItemId is string itemId
            && _rules.Find(DefinitionTypes.Item, itemId, out _) is Definition item
            && ItemProperties.HasCombatUse(item)
                ? Combatant.ReadItemCombatUse(_rules, item, saved.ItemKey, saved.Name).FirstOrDefault(use => use.Action.QualifiedId == saved.ActionId)
                : null;
    }

    private void RestoreCommittedCheckFact(CombatContinuationState state)
    {
        CombatCheckState? saved = state.PendingCheck;
        if (saved?.FactIndex is not int index || index < 0 || index >= _facts.Count || _facts[index].Kind != "check")
        {
            return;
        }

        Combatant? actor = saved.ById is string actorId ? Find(actorId) : null;
        Definition? check = _rules.Find(DefinitionTypes.Check, saved.CheckId, out _);
        if (actor is null || check is null || _facts[index] is not RestoredCombatFact restored)
        {
            return;
        }

        CheckResult result = new(saved.Roll, saved.Bonus, saved.Modifier, saved.Total, saved.Target, saved.Margin, saved.Success, saved.Tier);
        _facts[index] = new CheckFact(actor.DisplayName, check.Name, result)
        {
            Rolls = state.PendingCheckRolls.Count > 0
                ? state.PendingCheckRolls
                : saved.Rolls ?? restored.Rolls,
            SubjectIds = restored.SubjectIds,
            TargetIds = restored.TargetIds,
        };
    }

    private static Combatant? FindSaved(IReadOnlyDictionary<string, Combatant> members, string? id)
    {
        return id is null ? null : members.TryGetValue(id, out Combatant? member)
            ? member
            : throw new ArgumentException($"Combat continuation names unknown combatant '{id}'.", nameof(id));
    }

    private static CombatantState Capture(Combatant member)
    {
        CombatantState state = new()
        {
            Id = member.Id,
            Name = member.Name,
            MonsterId = member.Creature.Monster?.QualifiedId,
            Side = member.Side,
            OriginalSide = member.OriginalSide >= 0 && member.OriginalSide != member.Side ? member.OriginalSide : null,
            OriginalController = member.OriginalController,
            SideOverrideRounds = member.SideOverrideRounds,
            SideOverrideAppliedThisTurn = member.SideOverrideAppliedThisTurn,
            Transform = member.ActiveTransform is CombatTransformRecord activeTransform
                ? new CombatTransformState(
                    activeTransform.TransformedMonsterId,
                    activeTransform.DisplayName,
                    activeTransform.OriginalMonsterId,
                    new Dictionary<string, decimal>(activeTransform.OriginalValues, StringComparer.Ordinal),
                    new Dictionary<string, decimal?>(activeTransform.OriginalTrackMaximums, StringComparer.Ordinal),
                    activeTransform.TracksMode,
                    activeTransform.RemainingRounds,
                    activeTransform.AppliedThisTurn)
                : null,
            Group = member.Group,
            Row = member.Row,
            ExplicitRow = member.ExplicitRow,
            Board = member.Board is (int x, int y) ? [x, y] : null,
            Identified = member.Identified,
            UnknownName = member.UnknownName,
            Summoned = member.Summoned,
            Defeated = member.Defeated,
            Escaped = member.Escaped,
            SurprisedRounds = member.SurprisedRounds,
            Position = member.Creature.Position,
            Controller = member.Controller,
            Budget = member.Budget.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
            Values = member.Creature.Values.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
            Rolled = member.Creature.Rolled.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
            Preparing = member.Preparing.Select(spell => spell.QualifiedId).ToList(),
            Prepared = member.Prepared.Select(spell => spell.QualifiedId).ToList(),
            CastsLeft = member.CastsLeft.ToDictionary(entry => entry.Key.QualifiedId, entry => entry.Value, StringComparer.Ordinal),
            AppliedThisTurn = member.AppliedThisTurn.Select(condition => condition.QualifiedId).ToList(),
            Age = member.Creature.Age,
            Level = member.Creature.Level,
            AdvancementBonuses = member.Creature.AdvancementBonuses.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
            PendingStatDeltas = member.PendingStatDeltas.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
            PendingLevelDelta = member.PendingLevelDelta,
        };

        foreach ((string id, TrackValue value) in member.Creature.Tracks)
        {
            state.Tracks[id] = value.Current is decimal current ? current : null;
            if (value.Max is decimal maximum)
            {
                state.TrackMaximums[id] = maximum;
            }
        }

        foreach ((string id, ResourcePoolValue pool) in member.Creature.Pools)
        {
            state.Pools[id] = new ResourcePoolValue { Current = pool.Current, Max = pool.Max };
        }

        foreach (Conditions.ActiveCondition entry in member.ActiveConditions.Entries)
        {
            state.Conditions.Add(new CombatConditionState(
                entry.Condition.QualifiedId,
                entry.Expiry,
                new Dictionary<string, decimal>(entry.Values, StringComparer.Ordinal),
                entry.NextEmitGameMs,
                entry.TurnsLeft));
        }

        foreach (CombatItemCopy copy in member.Items)
        {
            state.Items.Add(new CombatItemState(
                copy.Key,
                copy.Item.QualifiedId,
                ItemStates.Changed(copy.Copy),
                copy.Consumed,
                copy.IsEquipped,
                copy.SlotIndex,
                copy.IsSharedPack));
        }

        return state;
    }

    private void Restore(Combatant member, CombatantState state, Dictionary<string, CombatItemCopy> sharedItems)
    {
        if (member.Id != state.Id)
        {
            throw new ArgumentException($"Combat continuation ID '{state.Id}' does not match '{member.Id}'.", nameof(state));
        }

        member.Side = state.Side;
        member.OriginalSide = state.OriginalSide ?? state.Side;
        member.OriginalController = state.OriginalController;
        member.SideOverrideRounds = state.SideOverrideRounds;
        member.SideOverrideAppliedThisTurn = state.SideOverrideAppliedThisTurn;
        if (state.Transform is CombatTransformState savedTransform)
        {
            RestoreTransformForCombatant(member, savedTransform);
        }
        else
        {
            member.ActiveTransform = null;
        }
        member.Group = state.Group;
        member.Row = state.Row > 0 ? state.Row : 1;
        member.ExplicitRow = state.ExplicitRow;
        member.Board = state.Board is [int x, int y] ? (x, y) : null;
        member.Identified = state.Identified;
        member.UnknownName = state.UnknownName;
        member.Summoned = state.Summoned;
        member.Defeated = state.Defeated;
        member.Escaped = state.Escaped;
        member.SurprisedRounds = state.SurprisedRounds;
        member.Controller = state.Controller;
        member.Creature.Age = state.Age;
        if (state.PendingLevelDelta < 0)
        {
            Characters.CharacterMutations.ApplyAlterLevelToCreature(_rules, member.Creature, member.Character, state.PendingLevelDelta, out _);
        }

        if (state.Level is int savedLevel)
        {
            member.Creature.Level = savedLevel;
            if (member.Creature.Monster is not null && member.Creature.Class is not null)
            {
                member.Creature.ClassLevels[member.Creature.Class] = savedLevel;
            }
        }

        if (state.AdvancementBonuses.Count > 0)
        {
            member.Creature.AdvancementBonuses.Clear();
            foreach ((string id, decimal value) in state.AdvancementBonuses)
            {
                member.Creature.AdvancementBonuses[id] = value;
            }
        }

        member.PendingStatDeltas.Clear();
        foreach ((string id, decimal delta) in state.PendingStatDeltas)
        {
            member.PendingStatDeltas[id] = delta;
        }

        member.PendingLevelDelta = state.PendingLevelDelta;

        member.Budget.Clear();
        foreach ((string id, int value) in state.Budget)
        {
            member.Budget[id] = value;
        }

        member.Creature.Values.Clear();
        foreach ((string id, decimal value) in state.Values)
        {
            member.Creature.Values[id] = value;
        }

        member.Creature.Rolled.Clear();
        foreach ((string id, int value) in state.Rolled)
        {
            member.Creature.Rolled[id] = value;
        }

        member.Creature.Tracks.Clear();
        foreach ((string id, decimal? current) in state.Tracks)
        {
            TrackValue track = member.Creature.Track(id);
            track.Current = current;
            track.Max = state.TrackMaximums.TryGetValue(id, out decimal maximum) ? maximum : track.Max;
        }

        member.Creature.Pools.Clear();
        foreach ((string id, ResourcePoolValue pool) in state.Pools)
        {
            member.Creature.Pools[id] = new ResourcePoolValue { Current = pool.Current, Max = pool.Max };
        }

        member.Creature.Position = state.Position;
        member.ActiveConditions.Clear();
        foreach (CombatConditionState condition in state.Conditions)
        {
            Definition definition = Resolve(DefinitionTypes.Condition, condition.ConditionId);
            member.ActiveConditions.Apply(definition, condition.Expiry, condition.Values, condition.NextEmitGameMs, replaceValues: true, replaceExpiry: true);
            member.ActiveConditions.Find(definition)!.TurnsLeft = condition.TurnsLeft;
        }

        member.AppliedThisTurn.Clear();
        foreach (string id in state.AppliedThisTurn)
        {
            member.AppliedThisTurn.Add(Resolve(DefinitionTypes.Condition, id));
        }

        member.Preparing.Clear();
        foreach (string id in state.Preparing)
        {
            member.Preparing.Add(ResolveSpell(id));
        }

        member.Prepared.Clear();
        foreach (string id in state.Prepared)
        {
            member.Prepared.Add(ResolveSpell(id));
        }

        member.CastsLeft.Clear();
        foreach ((string id, int count) in state.CastsLeft)
        {
            member.CastsLeft[ResolveSpell(id)] = count;
        }

        if (state.Items.Count > 0)
        {
            member.Items.Clear();
            List<Definition> restoredEquipment = [];
            foreach (CombatItemState savedItem in state.Items)
            {
                CombatItemCopy copy;
                if (savedItem.IsSharedPack && sharedItems.TryGetValue(savedItem.Key, out CombatItemCopy? existingShared))
                {
                    copy = existingShared;
                }
                else
                {
                    copy = new CombatItemCopy
                    {
                        Key = savedItem.Key,
                        Copy = ItemStates.Read(
                            Resolve(DefinitionTypes.Item, savedItem.ItemId),
                            savedItem.State ?? new Dictionary<string, System.Text.Json.JsonElement>(),
                            $"$.continuation.items.{savedItem.Key}",
                            (_, _) => { }),
                        Consumed = savedItem.Consumed,
                        IsEquipped = savedItem.IsEquipped,
                        SlotIndex = savedItem.SlotIndex,
                        IsSharedPack = savedItem.IsSharedPack,
                    };
                    if (savedItem.IsSharedPack)
                    {
                        sharedItems[savedItem.Key] = copy;
                    }
                }

                member.Items.Add(copy);
                if (copy.IsEquipped && !copy.Consumed)
                {
                    restoredEquipment.Add(copy.Item);
                }
            }

            if (member.Character is not null)
            {
                member.Creature.Equipment.Clear();
                member.Creature.Equipment.AddRange(restoredEquipment);
                member.RefreshUsesAndReactions(_rules, _combat);
            }
        }
    }

    private Definition Resolve(DefinitionType type, string id)
    {
        return _rules.Find(type, id, out string? problem)
            ?? throw new ArgumentException(problem ?? $"Unknown {type.Name} '{id}'.", nameof(id));
    }

    private Definition ResolveSpell(string id)
    {
        return Resolve(DefinitionTypes.Spell, id);
    }
}
