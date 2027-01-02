using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>
/// The choices a fight waits for outside a player's own turn: a reaction, a
/// post-roll resource, who goes next. Each is offered by throwing out of the
/// resolver with its progress kept, saved with the fight, and answered by
/// carrying on from there.
/// </summary>
public sealed partial class CombatRunner
{
    /// <summary>Set while a choice unwinds the stack, so what it unwinds through is kept to carry on with.</summary>
    private bool _suspending;
    private InterruptFrame? _pendingInterrupt;
    private PendingPostRollFrame? _pendingPostRoll;
    private PendingInitiativeFrame? _pendingInitiative;
    private Combatant? _resumedInitiative;

    /// <summary>The operation lists running now, outermost first.</summary>
    private readonly List<OperationFrame> _operationFrames = [];

    private sealed class CombatSuspendedException : Exception
    {
        public CombatSuspendedException() : base("Combat is waiting for an explicit decision.")
        {
        }
    }

    /// <summary>A check operation waiting for its post-roll choice. A check an action makes for itself is in the action's own progress instead.</summary>
    private sealed record CheckOperationContext(
        Definition Owner,
        string Path,
        Scope Scope,
        Combatant Actor,
        Combatant? Target,
        Combatant? Source);

    private sealed class OperationFrame
    {
        public required Definition Owner { get; init; }
        public required JsonElement Operations { get; init; }
        public required string Path { get; init; }
        public required Scope Scope { get; init; }
        public required Combatant Actor { get; init; }
        public Combatant? Target { get; init; }
        public Combatant? Source { get; init; }

        /// <summary>The action use the operations came from, and whose it is.</summary>
        public UseOption? Use { get; init; }
        public Combatant? User { get; init; }

        /// <summary>The next operation to run.</summary>
        public int Index { get; set; }
    }

    private sealed record ReactionCandidate(
        Definition Reaction,
        UseOption Use,
        string OptionId,
        decimal Cost,
        int ReactionIndex = -1);

    private sealed record PostRollCandidate(
        int Index,
        Definition Track,
        decimal Cost,
        decimal Score,
        decimal? Bonus,
        bool Reroll,
        string Name,
        string OptionId);

    private sealed class PendingPostRollFrame
    {
        public required Definition Check { get; init; }
        public required Combatant By { get; init; }
        public required Combatant Against { get; init; }
        public required CheckResult Initial { get; init; }
        public required IReadOnlyList<PostRollCandidate> Candidates { get; init; }
        public CheckOperationContext? Operation { get; init; }
        public ActionProgress? Action { get; init; }
        public MovementProgress? Movement { get; init; }
    }

    private sealed class PendingInitiativeFrame
    {
        public Combatant? Last { get; init; }
        public required Combatant Chooser { get; init; }
        public required IReadOnlyList<Combatant> Candidates { get; init; }
        public required IReadOnlyDictionary<string, decimal> Scores { get; init; }
    }

    private static ReactionCandidate ReactionChoice(Combatant reactor, Definition reaction, UseOption use)
    {
        return new ReactionCandidate(
            reaction,
            use,
            $"reaction:{reactor.Id}:{reaction.QualifiedId}",
            ReactionCost(reaction),
            reactor.Reactions.FindIndex(candidate => ReferenceEquals(candidate.Reaction, reaction) && ReferenceEquals(candidate.Use, use)));
    }

    private static decimal ReactionCost(Definition reaction)
    {
        return reaction.Json.TryGetProperty("cost", out JsonElement cost)
            && cost.TryGetProperty("reaction", out JsonElement amount)
            && amount.ValueKind == JsonValueKind.Number
                ? amount.GetDecimal()
                : 0;
    }

    /// <summary>Stops here until the reactor's player chooses one of the frame's reactions or none.</summary>
    [DoesNotReturn]
    private void SuspendReaction(InterruptFrame frame)
    {
        _pendingInterrupt = frame;
        CombatInterruptState interrupt = CaptureInterrupt(frame);
        Suspend(new CombatDecision(
            $"interrupt:{frame.Reactor.Id}:{_round}:{_facts.Count}",
            CombatDecisionKind.Interrupt,
            frame.Reactor.Id,
            _round,
            [],
            [],
            false,
            interrupt.OperationOwner,
            interrupt.OperationPath,
            frame.Candidates.Select(candidate => new CombatDecisionOption(
                candidate.OptionId,
                candidate.Reaction.Name,
                "reaction",
                candidate.Reaction.QualifiedId,
                null,
                null,
                candidate.Cost,
                Index: candidate.ReactionIndex)).ToList(),
            interrupt));
    }

    [DoesNotReturn]
    private void Suspend(CombatDecision decision)
    {
        _pendingDecision = decision;
        _phase = CombatPhase.AwaitingInterrupt;
        _suspending = true;
        throw new CombatSuspendedException();
    }

    private CombatInterruptState CaptureInterrupt(InterruptFrame frame)
    {
        string? useId = frame.Action is null ? null : UseId(frame.Action.Actor, frame.Action.Use);
        return new CombatInterruptState(
            frame.Trigger,
            frame.Reactor.Id,
            frame.Source.Id,
            frame.Candidates.Count == 1 ? frame.Candidates[0].Reaction.QualifiedId : null,
            frame.Action?.Use.Action.QualifiedId,
            frame.Damage?.Target.Id ?? frame.Action?.Target.Id,
            frame.Damage?.Track.QualifiedId,
            frame.Damage?.Amount,
            frame.Damage?.Owner.QualifiedId ?? frame.Action?.Use.Action.QualifiedId ?? _combat.QualifiedId,
            frame.Damage?.Path ?? (frame.Action is null ? "$" : "$.action"),
            useId,
            frame.Damage?.DamageType);
    }

    private CombatInterruptFrameState CaptureFrame(InterruptFrame frame)
    {
        return new CombatInterruptFrameState
        {
            Interrupt = CaptureInterrupt(frame),
            Rolls = frame.Damage?.Rolls(_dice).ToList() ?? [],
            Action = CaptureAction(frame.Action),
            Movement = CaptureMovement(frame.Movement),
            FrameStart = frame.FrameStart,
        };
    }

    private CombatActionState? CaptureAction(ActionProgress? action)
    {
        return action is null
            ? null
            : new CombatActionState(
                action.Actor.Id,
                CaptureUse(action.Actor, action.Use),
                action.Target.Id,
                action.Stage,
                action.Repeat,
                action.Targets.Select(target => target.Id).ToList(),
                action.Count,
                action.Started,
                action.FrameStart,
                action.Check,
                action.Hit,
                action.LocationCheck,
                action.Path,
                action.Spell?.QualifiedId,
                action.SpellPower,
                action.SpellMaxPower,
                action.ItemDefinition?.QualifiedId,
                action.ResolvedSpell?.QualifiedId,
                action.IsItemUse,
                action.IsReaction,
                action.Hits,
                action.Misses,
                action.LastOutcome,
                action.TotalDamageDealt,
                action.ResolvedTargets.ToList(),
                action.DefeatedTargets.ToList(),
                action.Interrupted,
                action.AnyBlowCompleted,
                action.SharedUseValues is not null ? new Dictionary<string, decimal>(action.SharedUseValues, StringComparer.Ordinal) : null);
    }

    private static CombatMovementState? CaptureMovement(MovementProgress? movement)
    {
        return movement is null
            ? null
            : new CombatMovementState(
                movement.Actor.Id,
                movement.Target.Id,
                movement.Start,
                movement.Here,
                movement.Allowed,
                movement.Within,
                movement.Beyond,
                movement.Away,
                movement.Escape,
                movement.Enemies.Count > 0,
                movement.Spent,
                movement.Steps,
                movement.PendingStep,
                movement.EnemiesAsked,
                movement.Entering,
                movement.Path,
                movement.FrameStart);
    }

    private void CaptureInterrupts(CombatContinuationState state)
    {
        state.PendingInterrupt = _pendingInterrupt is null ? null : CaptureFrame(_pendingInterrupt);
        state.PendingCheck = _pendingDecision?.Check;
        state.PendingCheckRolls = _pendingDecision?.Check?.FactIndex is int factIndex
            && factIndex >= 0
            && factIndex < _facts.Count
                ? _facts[factIndex].Rolls.ToList()
                : [];
        if (_pendingPostRoll is PendingPostRollFrame postRoll)
        {
            state.PendingCheckAction = CaptureAction(postRoll.Action);
            state.PendingCheckMovement = CaptureMovement(postRoll.Movement);
            state.PendingCheckOperation = postRoll.Operation is CheckOperationContext operation
                ? new CombatOperationState(operation.Owner.QualifiedId, operation.Path, operation.Actor.Id, operation.Target?.Id, operation.Source?.Id)
                : null;
        }

        state.OperationStack = _operationFrames.Select(frame => new CombatOperationState(
            frame.Owner.QualifiedId,
            frame.Path,
            frame.Actor.Id,
            frame.Target?.Id,
            frame.Source?.Id,
            frame.Index,
            frame.User?.Id,
            frame.Use is UseOption use && frame.User is Combatant user ? CaptureUse(user, use) : null,
            frame.Scope.Check,
            frame.Scope.Outer,
            frame.Scope.Hit,
            frame.Scope.ConditionValues,
            frame.Scope.Spell?.QualifiedId,
            frame.Scope.SpellPower,
            frame.Scope.SpellMaxPower,
            frame.Scope.UseValues is not null ? new Dictionary<string, decimal>(frame.Scope.UseValues, StringComparer.Ordinal) : null)).ToList();
        state.ParentInterrupts = _interrupted.Select(CaptureFrame).ToList();
        state.Boundary = _boundary is BoundaryProgress boundary
            ? new CombatBoundaryState(boundary.Boundary, boundary.Actor?.Id, boundary.Downed, boundary.Steps.ToList())
            : null;
        state.EndedTurns = _endedTurns.Select(member => member.Id).ToList();
    }

    private void RestoreInterrupts(CombatContinuationState state)
    {
        _suspending = false;
        _action = null;
        _movement = null;
        _pendingInterrupt = null;
        _pendingPostRoll = null;
        _pendingInitiative = null;
        _operationFrames.Clear();
        _operationFrames.AddRange(state.OperationStack.Select(RestoreOperationFrame));
        _interrupted.Clear();
        _interrupted.AddRange(state.ParentInterrupts.Select(frame => RestoreFrame(frame, null)));
        _boundary = state.Boundary is CombatBoundaryState boundary
            ? new BoundaryProgress
            {
                Boundary = boundary.Boundary,
                Actor = boundary.ActorId is string actorId ? Saved(actorId) : null,
                Downed = boundary.Downed,
                Steps = boundary.Steps.ToList(),
            }
            : null;
        _endedTurns.Clear();
        _endedTurns.UnionWith(state.EndedTurns.Select(Saved));
        switch (state.PendingDecision?.Kind)
        {
            case CombatDecisionKind.Interrupt when state.PendingInterrupt is CombatInterruptFrameState interrupt:
                _pendingInterrupt = RestoreFrame(interrupt, state.PendingDecision.Options);
                break;
            case CombatDecisionKind.Initiative when state.PendingDecision.Interrupt is CombatInterruptState interrupt:
                RestoreInitiative(interrupt, state.PendingDecision);
                break;
            case CombatDecisionKind.PostRoll when state.PendingCheck is CombatCheckState check:
                RestorePostRoll(check, state);
                break;
        }
    }

    private Combatant Saved(string id) => Find(id) ?? throw new ArgumentException($"The saved fight names '{id}', who isn't in it.", nameof(id));

    private Definition? SavedDefinition(DefinitionType type, string? id)
    {
        return id is null
            ? null
            : _rules.Find(type, id, out string? problem) ?? throw new ArgumentException(problem, nameof(id));
    }

    /// <summary>The definition whose operations were running: a use's own action, which a spell cast in context has built for it, or a loaded one.</summary>
    private Definition SavedOwner(string id, UseOption? use)
    {
        return use?.Action.QualifiedId == id
            ? use.Action
            : _rules.Definitions.FirstOrDefault(definition => definition.QualifiedId == id)
                ?? throw new ArgumentException($"The saved fight runs operations of '{id}', which there is no definition for.", nameof(id));
    }

    private UseOption SavedUse(Combatant actor, CombatUseState saved)
    {
        return RestoreCommittedUse(actor, saved)
            ?? throw new ArgumentException($"The saved fight has {actor.Name} using '{saved.Name}', which it can no longer do.", nameof(saved));
    }

    private OperationFrame RestoreOperationFrame(CombatOperationState saved)
    {
        Combatant actor = Saved(saved.ActorId);
        Combatant? target = saved.TargetId is string targetId ? Saved(targetId) : null;
        Combatant? user = saved.UserId is string userId ? Saved(userId) : null;
        UseOption? use = user is not null && saved.Use is CombatUseState savedUse ? SavedUse(user, savedUse) : null;
        Definition owner = SavedOwner(saved.OwnerId, use);
        return new OperationFrame
        {
            Owner = owner,
            Operations = JsonAtPath(owner.Json, saved.Path),
            Path = saved.Path,
            Scope = new Scope(
                actor.Creature,
                target?.Creature,
                use?.Parameters,
                saved.Check,
                Outer: saved.Outer,
                ConditionValues: saved.ConditionValues,
                Item: use?.ItemCopy,
                Spell: SavedDefinition(DefinitionTypes.Spell, saved.SpellId),
                SpellPower: saved.SpellPower,
                SpellMaxPower: saved.SpellMaxPower,
                Hit: saved.Hit,
                UseValues: saved.UseValues is not null ? new Dictionary<string, decimal>(saved.UseValues, StringComparer.Ordinal) : null),
            Actor = actor,
            Target = target,
            Source = saved.SourceId is string sourceId ? Saved(sourceId) : null,
            User = user,
            Use = use,
            Index = saved.Index,
        };
    }

    private InterruptFrame RestoreFrame(CombatInterruptFrameState saved, IReadOnlyList<CombatDecisionOption>? options)
    {
        CombatInterruptState interrupt = saved.Interrupt;
        Combatant reactor = Saved(interrupt.ReactorId);
        Combatant source = Saved(interrupt.SourceId);
        ActionProgress? action = RestoreAction(saved.Action);
        PendingDamage? damage = null;
        if (interrupt is { TrackId: string trackId, TargetId: string targetId, PendingDamage: decimal amount, OperationOwner: string ownerId, OperationPath: string path })
        {
            damage = new PendingDamage
            {
                Owner = SavedOwner(ownerId, action?.Use),
                Path = path,
                Target = Saved(targetId),
                Source = source,
                Track = SavedDefinition(DefinitionTypes.Track, trackId)!,
                DamageType = interrupt.DamageType,
                Amount = amount,
                RollsBefore = _dice.Rolls.Count,
                SavedRolls = saved.Rolls,
            };
        }

        return new InterruptFrame
        {
            Trigger = interrupt.Trigger,
            Reactor = reactor,
            Source = source,
            Damage = damage,
            Action = action,
            Movement = RestoreMovement(saved.Movement),
            FrameStart = saved.FrameStart,
            Candidates = RestoreReactionCandidates(reactor, options),
        };
    }

    private ActionProgress? RestoreAction(CombatActionState? saved)
    {
        if (saved is null)
        {
            return null;
        }

        Combatant actor = Saved(saved.ActorId);
        ActionProgress restored = new()
        {
            Actor = actor,
            Use = SavedUse(actor, saved.Use),
            Repeat = saved.Repeat,
            Targets = saved.TargetIds.Select(Saved).ToList(),
            Count = saved.Count,
            Started = saved.Started,
            Target = Saved(saved.TargetId),
            Stage = saved.Stage,
            Check = saved.Check,
            Hit = saved.Hit,
            LocationCheck = saved.LocationCheck,
            Path = saved.Path,
            FrameStart = saved.FrameStart,
            Spell = SavedDefinition(DefinitionTypes.Spell, saved.SpellId),
            SpellPower = saved.SpellPower,
            SpellMaxPower = saved.SpellMaxPower,
            ItemDefinition = SavedDefinition(DefinitionTypes.Item, saved.ItemDefinitionId),
            ResolvedSpell = SavedDefinition(DefinitionTypes.Spell, saved.ResolvedSpellId),
            IsItemUse = saved.IsItemUse,
            IsReaction = saved.IsReaction,
            Hits = saved.Hits,
            Misses = saved.Misses,
            LastOutcome = saved.LastOutcome,
            TotalDamageDealt = saved.TotalDamageDealt,
            Interrupted = saved.Interrupted,
            AnyBlowCompleted = saved.AnyBlowCompleted,
            SharedUseValues = saved.SharedUseValues is not null ? new Dictionary<string, decimal>(saved.SharedUseValues, StringComparer.Ordinal) : null,
        };
        if (saved.ResolvedTargets is not null)
        {
            restored.ResolvedTargets.AddRange(saved.ResolvedTargets);
        }

        if (saved.DefeatedTargets is not null)
        {
            restored.DefeatedTargets.AddRange(saved.DefeatedTargets);
        }

        return restored;
    }

    private MovementProgress? RestoreMovement(CombatMovementState? saved)
    {
        if (saved is null)
        {
            return null;
        }

        Combatant actor = Saved(saved.ActorId);
        Combatant target = Saved(saved.TargetId);
        HashSet<Cell> blocked = BlockedCells(actor);
        return new MovementProgress
        {
            Actor = actor,
            Target = target,
            Start = saved.Start,
            Here = saved.Here,
            Allowed = saved.Allowed,
            Within = saved.Within,
            Beyond = saved.Beyond,
            Away = saved.Away,
            Escape = saved.Escape,
            Blocked = blocked,
            ToGoal = saved.Away || saved.Path is not null || target.Creature.Position is not Cell goal
                ? null
                : CostsToReach(actor, saved.Here, goal, saved.Within, blocked),
            Path = saved.Path,
            Spent = saved.Spent,
            Steps = saved.Steps,
            PendingStep = saved.PendingStep,
            Enemies = saved.Provokes ? Everyone.Where(member => member.Side != actor.Side).ToList() : [],
            EnemiesAsked = saved.EnemiesAsked,
            Entering = saved.Entering?.ToList(),
            FrameStart = saved.FrameStart,
        };
    }

    private void RestorePostRoll(CombatCheckState saved, CombatContinuationState state)
    {
        Definition check = SavedDefinition(DefinitionTypes.Check, saved.CheckId)!;
        CheckOperationContext? context = null;
        if (state.PendingCheckOperation is CombatOperationState operation)
        {
            // The check is an operation of the list that was running last.
            OperationFrame list = _operationFrames[^1];
            context = new CheckOperationContext(
                list.Owner,
                operation.Path,
                list.Scope,
                Saved(operation.ActorId),
                operation.TargetId is string targetId ? Saved(targetId) : null,
                operation.SourceId is string sourceId ? Saved(sourceId) : null);
        }

        _pendingPostRoll = new PendingPostRollFrame
        {
            Check = check,
            By = Saved(saved.ById!),
            Against = Saved(saved.AgainstId!),
            Initial = new CheckResult(saved.Roll, saved.Bonus, saved.Modifier, saved.Total, saved.Target, saved.Margin, saved.Success, saved.Tier),

            // Candidate values were evaluated once when the choice was offered.
            // Rebuilding them from the definition would re-run dice expressions
            // in cost, score or bonus and could change the offered menu.
            Candidates = RestorePostRollCandidates(check, state.PendingDecision?.Options),
            Operation = context,
            Action = RestoreAction(state.PendingCheckAction),
            Movement = RestoreMovement(state.PendingCheckMovement),
        };
    }

    private void RestoreInitiative(CombatInterruptState interrupt, CombatDecision decision)
    {
        IReadOnlyList<CombatDecisionOption> options = decision.Options ?? [];
        _pendingInitiative = new PendingInitiativeFrame
        {
            Last = interrupt.SourceId == interrupt.ReactorId ? null : Saved(interrupt.SourceId),
            Chooser = Saved(interrupt.ReactorId),
            Candidates = options.Select(option => Saved(option.TargetId!)).ToList(),
            Scores = options.ToDictionary(option => option.TargetId!, option => option.Score!.Value, StringComparer.Ordinal),
        };
    }

    private static JsonElement JsonAtPath(JsonElement root, string path)
    {
        if (path == "$")
        {
            return root;
        }

        JsonElement current = root;
        int position = path.StartsWith("$.", StringComparison.Ordinal) ? 2 : 1;
        while (position < path.Length)
        {
            if (path[position] == '.')
            {
                position++;
            }

            int propertyStart = position;
            while (position < path.Length && path[position] is not ('.' or '['))
            {
                position++;
            }

            if (position > propertyStart)
            {
                current = current.GetProperty(path[propertyStart..position]);
            }

            while (position < path.Length && path[position] == '[')
            {
                int close = path.IndexOf(']', position + 1);
                if (close < 0 || !int.TryParse(path[(position + 1)..close], out int index))
                {
                    throw new ArgumentException($"Invalid operation JSON path '{path}'.", nameof(path));
                }

                current = current.EnumerateArray().ElementAt(index);
                position = close + 1;
            }
        }

        return current;
    }

    private List<ReactionCandidate> RestoreReactionCandidates(
        Combatant reactor,
        IReadOnlyList<CombatDecisionOption>? options)
    {
        List<ReactionCandidate> candidates = [];
        foreach (CombatDecisionOption option in options?.Where(option => option.Kind == "reaction") ?? [])
        {
            int index = option.Index is int offeredIndex
                && offeredIndex >= 0
                && offeredIndex < reactor.Reactions.Count
                ? offeredIndex
                : reactor.Reactions.FindIndex(entry =>
                    entry.Reaction.QualifiedId == option.QualifiedId
                    && (string.IsNullOrEmpty(option.Name) || entry.Reaction.Name == option.Name));
            if (index < 0)
            {
                continue;
            }

            (Definition reaction, UseOption use) = reactor.Reactions[index];
            if (option.QualifiedId is string qualifiedId
                && !string.Equals(qualifiedId, reaction.QualifiedId, StringComparison.Ordinal))
            {
                continue;
            }

            // Cost and eligibility were committed when this option was
            // offered. Do not call ReactionCost or evaluate its policy again
            // while restoring a save.
            candidates.Add(new ReactionCandidate(reaction, use, option.Id, option.Cost, index));
        }

        return candidates;
    }

    private List<PostRollCandidate> RestorePostRollCandidates(
        Definition check,
        IReadOnlyList<CombatDecisionOption>? options)
    {
        List<PostRollCandidate> candidates = [];
        foreach (CombatDecisionOption option in options?.Where(option => option.Kind == "post_roll") ?? [])
        {
            if (option.TrackId is not string trackId)
            {
                continue;
            }

            Definition track = _rules.Find(DefinitionTypes.Track, trackId, out string? problem)
                ?? throw new ArgumentException(problem ?? $"Unknown post-roll track '{trackId}'.", nameof(options));
            int index = option.Index ?? ParsePostRollIndex(option.Id);
            candidates.Add(new PostRollCandidate(
                index,
                track,
                option.Cost,
                option.Score ?? 0,
                option.Bonus,
                option.Reroll,
                option.Name,
                option.Id));
        }

        return candidates;
    }

    private static int ParsePostRollIndex(string optionId)
    {
        int index = optionId.LastIndexOf(':');
        return index >= 0 && int.TryParse(optionId[(index + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;
    }

    private List<PostRollCandidate> BuildPostRollCandidates(Definition check, Combatant by, Combatant against, CheckResult result)
    {
        if (!check.Json.TryGetProperty("post_roll", out JsonElement options))
        {
            return [];
        }

        List<PostRollCandidate> candidates = [];
        for (int index = 0; index < options.GetArrayLength(); index++)
        {
            JsonElement option = options[index];
            Definition track = _rules.Reference(check, $"$.post_roll[{index}].track");
            Scope optionScope = new(by.Creature, against.Creature, Check: result);
            decimal cost = Number(check, $"$.post_roll[{index}].cost", optionScope);
            decimal score = Number(check, $"$.post_roll[{index}].score", optionScope);
            if (cost <= 0 || _evaluator.TrackCurrent(by.Creature, track) < cost)
            {
                continue;
            }

            decimal? bonus = option.TryGetProperty("bonus", out _)
                ? Number(check, $"$.post_roll[{index}].bonus", optionScope)
                : null;
            bool reroll = option.TryGetProperty("reroll", out JsonElement rerollElement) && rerollElement.GetBoolean();
            string name = option.TryGetProperty("name", out JsonElement nameElement)
                ? nameElement.GetString()!
                : reroll ? "Reroll" : $"+{bonus?.ToString("0.############", CultureInfo.InvariantCulture) ?? "0"}";
            candidates.Add(new PostRollCandidate(
                index,
                track,
                cost,
                score,
                bonus,
                reroll,
                name,
                $"post-roll:{by.Id}:{check.QualifiedId}:{index}"));
        }

        return candidates;
    }

    [DoesNotReturn]
    private void SuspendPostRoll(
        Definition check,
        Combatant by,
        Combatant against,
        CheckResult result,
        IReadOnlyList<PostRollCandidate> candidates,
        CheckOperationContext? operation)
    {
        CombatCheckState committed = new(
            check.QualifiedId,
            result.Roll,
            result.Bonus,
            result.Modifier,
            result.Total,
            result.Target,
            result.Margin,
            result.Success,
            result.Tier,
            null,
            _facts.FindLastIndex(fact => fact is CheckFact { Who: var who, Check: var name }
                && who == by.DisplayName
                && name == check.Name),
            by.Id,
            against.Id);
        _pendingPostRoll = new PendingPostRollFrame
        {
            Check = check,
            By = by,
            Against = against,
            Initial = result,
            Candidates = candidates,
            Operation = operation,
            Action = _action,
            Movement = _movement,
        };
        string ownPath = _action?.Stage == CombatActionStage.LocationOutcomes ? "$.hit_location.check" : "$.check";
        Suspend(new CombatDecision(
            $"post-roll:{by.Id}:{check.QualifiedId}:{_facts.Count}",
            CombatDecisionKind.PostRoll,
            by.Id,
            _round,
            [],
            [],
            false,
            operation?.Owner.QualifiedId ?? _action?.Use.Action.QualifiedId ?? check.QualifiedId,
            operation?.Path ?? ownPath,
            candidates.Select(candidate => new CombatDecisionOption(
                candidate.OptionId,
                candidate.Name,
                "post_roll",
                check.QualifiedId,
                null,
                candidate.Track.QualifiedId,
                candidate.Cost,
                candidate.Bonus,
                candidate.Reroll,
                candidate.Score,
                candidate.Index)).ToList(),
            null,
            committed,
            _action?.Use.Action.QualifiedId));
    }

    /// <summary>Waits for a player to say who goes next, when the choice is a player's to make.</summary>
    private void OfferInitiative(Combatant? last, IReadOnlyList<Combatant> candidates)
    {
        if (_pendingInitiative is not null || !_combat.Json.TryGetProperty("initiative_score", out _))
        {
            return;
        }

        Combatant? chooser = last ?? candidates.FirstOrDefault(member => member.Controller == CombatControlMode.Manual);
        if (chooser is null || chooser.Controller != CombatControlMode.Manual)
        {
            return;
        }

        Dictionary<string, decimal> scores = candidates.ToDictionary(
            candidate => candidate.Id,
            candidate => Number(_combat, "$.initiative_score", new Scope(chooser.Creature, candidate.Creature)));
        _pendingInitiative = new PendingInitiativeFrame
        {
            Last = last,
            Chooser = chooser,
            Candidates = candidates,
            Scores = scores,
        };
        CombatInterruptState interrupt = new(
            "initiative",
            chooser.Id,
            last?.Id ?? chooser.Id,
            OperationOwner: _combat.QualifiedId,
            OperationPath: "$.initiative_score");
        Suspend(new CombatDecision(
            $"initiative:{chooser.Id}:{_round}:{_facts.Count}",
            CombatDecisionKind.Initiative,
            chooser.Id,
            _round,
            [],
            [],
            false,
            _combat.QualifiedId,
            "$.initiative_score",
            candidates.Select(candidate => new CombatDecisionOption(
                $"initiative:{candidate.Id}",
                candidate.DisplayName,
                "initiative",
                candidate.Id,
                candidate.Id,
                null,
                0,
                null,
                false,
                scores[candidate.Id])).ToList(),
            interrupt));
    }

    private CombatCommandResult SubmitDecision(CombatCommand.Decide command)
    {
        if (_pendingDecision is null || command.DecisionId != _pendingDecision.Id)
        {
            return CombatCommandResult.Refused("That decision is stale or belongs to another combat.", Observe());
        }

        return _pendingDecision.Kind switch
        {
            CombatDecisionKind.Interrupt => SubmitInterruptDecision(command),
            CombatDecisionKind.PostRoll => SubmitPostRollDecision(command),
            CombatDecisionKind.Initiative => SubmitInitiativeDecision(command),
            _ => CombatCommandResult.Refused("That decision cannot be answered here.", Observe()),
        };
    }

    private CombatCommandResult SubmitInterruptDecision(CombatCommand.Decide command)
    {
        InterruptFrame frame = _pendingInterrupt
            ?? throw new InvalidOperationException("A reaction choice has nothing to carry on with.");
        ReactionCandidate? selected = command.OptionId is null
            ? null
            : frame.Candidates.FirstOrDefault(candidate => candidate.OptionId == command.OptionId);
        if (command.OptionId is not null && selected is null)
        {
            return CombatCommandResult.Refused("That reaction is not an offered option.", Observe());
        }

        ClearChoice();

        // The reaction's `when` was evaluated while the option was offered.
        // Evaluating it again would roll its dice again and could refuse a
        // choice the caller just accepted.
        if (selected is not null && !frame.Reactor.Defeated && Affordable(frame.Reactor, selected.Reaction))
        {
            TakeReaction(frame, selected.Reaction, selected.Use);
        }

        ResumeInterrupted(frame);
        return FinishChoice(frame.Action);
    }

    private CombatCommandResult SubmitPostRollDecision(CombatCommand.Decide command)
    {
        PendingPostRollFrame frame = _pendingPostRoll
            ?? throw new InvalidOperationException("A post-roll choice has nothing to carry on with.");
        PostRollCandidate? selected = command.OptionId is null
            ? null
            : frame.Candidates.FirstOrDefault(candidate => candidate.OptionId == command.OptionId);
        if (command.OptionId is not null && selected is null)
        {
            return CombatCommandResult.Refused("That post-roll option is not offered.", Observe());
        }

        ClearChoice();
        _action = frame.Action;
        _movement = frame.Movement;
        CheckResult result = selected is null ? frame.Initial : ApplyPostRollOption(frame.Check, frame.By, frame.Against, frame.Initial, selected);
        PracticeCheckedSkill(frame.Check, frame.By, result);
        if (frame.Operation is CheckOperationContext operation)
        {
            using SpellInUse spell = UseSpell(frame.Action?.Spell, frame.Action?.SpellPower ?? 1, frame.Action?.SpellMaxPower ?? 1);
            RunOutcomes(
                operation.Owner,
                JsonAtPath(operation.Owner.Json, operation.Path),
                operation.Path,
                result.Tier,
                operation.Scope with { Check = result, Outer = operation.Scope.Check },
                operation.Actor,
                operation.Target,
                operation.Source);
        }
        else if (frame.Action is { Stage: CombatActionStage.Outcomes } action)
        {
            action.Check = result;
        }
        else if (frame.Action is not null)
        {
            frame.Action.LocationCheck = result;
        }

        ResumeOperations();
        return FinishChoice(frame.Action);
    }

    /// <summary>After an answered choice's own part is done: carries on with each thing its reactions interrupted, innermost first, then with the turn.</summary>
    private CombatCommandResult FinishChoice(ActionProgress? resumed)
    {
        while (_interrupted.Count > 0)
        {
            InterruptFrame frame = _interrupted[^1];
            _interrupted.RemoveAt(_interrupted.Count - 1);
            resumed = frame.Action;
            ResumeInterrupted(frame);
        }

        return CompleteSuspendedAction(acted: resumed is not null && resumed.Actor == _activeActor);
    }

    private void ClearChoice()
    {
        _pendingDecision = null;
        _pendingInterrupt = null;
        _pendingPostRoll = null;
        _pendingInitiative = null;
        _suspending = false;
        _phase = CombatPhase.Advancing;
    }

    private void PracticeCheckedSkill(Definition check, Combatant by, CheckResult result)
    {
        if (check.Json.TryGetProperty("skill", out JsonElement checkSkill))
        {
            RecordSkillPractice(by, checkSkill.GetString()!, result.Success);
        }
    }

    private CombatCommandResult SubmitInitiativeDecision(CombatCommand.Decide command)
    {
        PendingInitiativeFrame frame = _pendingInitiative
            ?? throw new InvalidOperationException("An initiative decision has no continuation frame.");
        Combatant? selected = command.OptionId is null
            ? frame.Candidates.FirstOrDefault()
            : frame.Candidates.FirstOrDefault(candidate => $"initiative:{candidate.Id}" == command.OptionId);
        if (selected is null || (command.OptionId is not null && !frame.Candidates.Contains(selected)))
        {
            return CombatCommandResult.Refused("That initiative option is not offered.", Observe());
        }

        ClearChoice();
        decimal score = frame.Scores[selected.Id];
        string who = frame.Last?.DisplayName ?? frame.Chooser.DisplayName;
        Record(new InitiativeChoiceFact(who, selected.DisplayName, score), subject: frame.Last ?? frame.Chooser, targets: [selected]);
        _lastActor = selected;
        _lastActorId = selected.Id;
        _resumedInitiative = selected;
        return CombatCommandResult.AcceptedResult(Advance());
    }

    private CombatCommandResult CompleteSuspendedAction(bool acted)
    {
        if (_pendingEffectPulse is not null)
        {
            try
            {
                ResumePendingEffectPulse();
            }
            catch (CombatSuspendedException)
            {
                return CombatCommandResult.AcceptedResult(Observe());
            }

            if (_phase == CombatPhase.AwaitingInterrupt)
            {
                return CombatCommandResult.AcceptedResult(Observe());
            }

            _phase = CombatPhase.Advancing;
            return CombatCommandResult.AcceptedResult(Advance());
        }

        if (_queuedCombatScriptOps.Count > 0)
        {
            try
            {
                DrainQueuedCombatScriptOps();
            }
            catch (CombatSuspendedException)
            {
                return CombatCommandResult.AcceptedResult(Observe());
            }

            if (_phase == CombatPhase.AwaitingInterrupt)
            {
                return CombatCommandResult.AcceptedResult(Observe());
            }
        }

        if (_boundary is BoundaryProgress boundary)
        {
            ResumeBoundary(boundary);
            return CombatCommandResult.AcceptedResult(_phase == CombatPhase.Advancing ? Advance() : Observe());
        }

        if (_pendingRoundStartSchedule && !_roundOpen)
        {
            try
            {
                FinishRoundStartScheduling();
                FinishBeginRoundSetup();
            }
            catch (CombatSuspendedException)
            {
                return CombatCommandResult.AcceptedResult(Observe());
            }

            if (_phase == CombatPhase.AwaitingInterrupt)
            {
                return CombatCommandResult.AcceptedResult(Observe());
            }

            _phase = CombatPhase.Advancing;
            return CombatCommandResult.AcceptedResult(Advance());
        }

        if (_activeActor is null || _plan is not null)
        {
            // An order lands once: whoever carried it out takes no further action with it.
            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return CombatCommandResult.AcceptedResult(Advance());
        }

        // Preserve explicit scheduled action slot completion policy across interrupts (R12004-13):
        // an explicit slot ends immediately after its single committed action instead of spending leftover budget.
        if (IsActionSlotsSchedule && (_activeSlotHandledByOrder || (ActiveSlot is not null && !string.IsNullOrWhiteSpace(ActiveSlot.ActionId))))
        {
            _activeSlotHandledByOrder = false;
            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return CombatCommandResult.AcceptedResult(Advance());
        }

        if (_activeActor.Controller == CombatControlMode.Automatic)
        {
            CommitPendingBehavior();
            if (!_activeActor.Defeated)
            {
                ResolveAutomaticTurn(_activeActor, acted);
            }

            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return CombatCommandResult.AcceptedResult(Advance());
        }

        return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
    }

    private CheckResult ApplyPostRollOption(Definition check, Combatant by, Combatant against, CheckResult result, PostRollCandidate selected)
    {
        TrackValue resource = by.Creature.Track(selected.Track.Id);
        resource.Current = _evaluator.TrackCurrent(by.Creature, selected.Track) - selected.Cost;
        Record(new SpentFact(by.DisplayName, selected.Track, selected.Cost, resource.Current.Value), subject: by);
        decimal before = result.Total;
        int rollsBefore = _dice.Rolls.Count;
        CheckResult changed;
        string effect;
        if (selected.Reroll)
        {
            changed = Located(check, $"$.post_roll[{selected.Index}]", () =>
            {
                decimal roll = _evaluator.Roll(check, by.Creature, against.Creature);
                return _evaluator.ResolveCheck(check, by.Creature, against.Creature, roll, result.Bonus, result.Modifier, result.Target);
            });
            effect = "reroll";
        }
        else
        {
            decimal bonus = selected.Bonus ?? 0;
            changed = Located(check, $"$.post_roll[{selected.Index}].bonus", () => _evaluator.ResolveCheck(
                check,
                by.Creature,
                against.Creature,
                result.Roll,
                result.Bonus,
                result.Modifier + bonus,
                result.Target));
            effect = $"+{bonus.ToString("0.############", CultureInfo.InvariantCulture)}";
        }

        Record(new PostRollFact(by.DisplayName, check.Name, selected.Name, selected.Track, selected.Cost, effect, before, changed.Total), rollsBefore, by, [against]);
        int fact = _facts.FindLastIndex(entry => entry is CheckFact { Who: var who, Check: var name } && who == by.DisplayName && name == check.Name);
        if (fact >= 0 && _facts[fact] is CheckFact original)
        {
            IReadOnlyList<DiceRoll> rolls = [.. original.Rolls, .. _dice.Rolls.Skip(rollsBefore)];
            _facts[fact] = original with { Result = changed, Rolls = rolls };
        }

        return changed;
    }

    private bool TakeResumedInitiative(out Combatant? actor)
    {
        actor = _resumedInitiative;
        _resumedInitiative = null;
        return actor is not null;
    }

}
