using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>
/// Rule-driven action-slot combat timeline, battle-order/legal-action hooks,
/// generic resistance saves (<c>resist_save</c>), and first-class timed combat
/// effects (wards, clouds, barriers, auras, countdowns).
/// </summary>
public sealed partial class CombatRunner
{
    private sealed class ScheduledSlot
    {
        public required string Id { get; init; }

        public required string ActorId { get; set; }

        public int Tick { get; set; }

        public int SlotIndex { get; set; }

        public string Order { get; set; } = string.Empty;

        public string? ActionId { get; set; }

        public List<string>? TargetIds { get; set; }

        public string? Tag { get; set; }

        public int Priority { get; set; }

        public bool Executed { get; set; }
    }

    private sealed class MutableCombatOrder
    {
        public required string ActorId { get; init; }

        public string Order { get; set; } = string.Empty;

        public string Stance { get; set; } = string.Empty;

        public string? ActionId { get; set; }

        public List<string>? TargetIds { get; set; }
    }

    private sealed class ActiveTimedEffect
    {
        public required string Id { get; init; }

        public required string Kind { get; init; }

        public required string Tag { get; init; }

        public required string Name { get; set; }

        public required string Scope { get; init; }

        public int? TargetSide { get; init; }

        public int? TargetGroup { get; init; }

        public string? TargetActorId { get; init; }

        public required string OwnerId { get; init; }

        public decimal Power { get; set; }

        public int RemainingRounds { get; set; }

        public int? TickAt { get; set; }

        public required string TickPhase { get; init; }

        public decimal DecayPerRound { get; set; }

        public string? SourceDefinitionId { get; init; }

        public string? TickOperationPath { get; init; }

        public int PlacedRound { get; init; }

        public int LastTickedRound { get; set; }
    }

    private int _currentTick;
    private int _nextSlotSequence;
    private readonly List<ScheduledSlot> _scheduledSlots = [];
    private ScheduledSlot? _activeSlot;
    private bool _activeSlotHandledByOrder;
    private readonly Dictionary<string, MutableCombatOrder> _combatantOrders = new(StringComparer.Ordinal);
    private int _nextTimedEffectSequence;
    private readonly List<ActiveTimedEffect> _timedEffects = [];
    private CombatPendingEffectPulseState? _pendingEffectPulse;
    private readonly List<CombatQueuedScriptOp> _queuedCombatScriptOps = [];
    private bool _pendingRoundStartSchedule;
    private int _lastTickEventRound;
    private int _lastTickEventTick = int.MinValue;

    private Sdk.DomainContext HookContextWithDeferredOps(List<PlayFact> factSink, List<CombatQueuedScriptOp> opSink)
    {
        Sdk.DomainContext ctx = _hookContext!(factSink);
        ctx.TryDeferScriptOperation = (moduleId, opName, fields) =>
        {
            opSink.Add(new CombatQueuedScriptOp(moduleId, opName, fields.GetRawText()));
            return true;
        };
        return ctx;
    }

    /// <summary>
    /// Prepends ops enqueued by a single hook invocation ahead of any outer waiting ops and drains
    /// only those <paramref name="hookOps"/> (never touching outer ops waiting behind an in-progress
    /// reaction or suspended hit; R12004-19).
    /// </summary>
    private void DrainHookQueuedCombatScriptOps(List<CombatQueuedScriptOp> hookOps)
    {
        if (hookOps.Count == 0)
        {
            return;
        }

        _queuedCombatScriptOps.InsertRange(0, hookOps);
        DrainQueuedCombatScriptOps(hookOps.Count);
    }

    private void DrainQueuedCombatScriptOps(int? maxCount = null)
    {
        if (_hookContext is null)
        {
            _queuedCombatScriptOps.Clear();
            return;
        }

        int drained = 0;
        while (_queuedCombatScriptOps.Count > 0 && (maxCount is null || drained < maxCount.Value))
        {
            CombatQueuedScriptOp next = _queuedCombatScriptOps[0];
            _queuedCombatScriptOps.RemoveAt(0);
            drained++;
            List<PlayFact> opFacts = [];
            Sdk.DomainContext ctx = _hookContext(opFacts);
            using JsonDocument doc = JsonDocument.Parse(next.RawJson);
            try
            {
                ctx.RunDeferredScriptOperation(next.ModuleId, next.OpName, doc.RootElement.Clone());
            }
            finally
            {
                PublishHookFacts(opFacts);
            }
        }
    }

    /// <summary>Combat schedule mode: <c>"initiative"</c> (default) or <c>"action_slots"</c>.</summary>
    internal string ScheduleMode => _combat.Json.TryGetProperty("schedule", out JsonElement sched)
        && sched.ValueKind == JsonValueKind.Object
        && sched.TryGetProperty("mode", out JsonElement modeEl)
        && modeEl.GetString() == "action_slots"
            ? "action_slots"
            : "initiative";

    internal bool IsActionSlotsSchedule => ScheduleMode == "action_slots";

    internal int TicksPerRound => IsActionSlotsSchedule
        ? (_combat.Json.TryGetProperty("schedule", out JsonElement sched)
            && sched.TryGetProperty("ticks_per_round", out JsonElement ticksEl)
            ? Math.Max(1, ticksEl.GetInt32())
            : 100)
        : 0;

    internal string ScheduleDirection => _combat.Json.TryGetProperty("schedule", out JsonElement sched)
        && sched.ValueKind == JsonValueKind.Object
        && sched.TryGetProperty("direction", out JsonElement dirEl)
        && dirEl.GetString() == "ascending"
            ? "ascending"
            : "descending";

    private bool ScheduleDescending => ScheduleDirection != "ascending";

    internal int MaxSlotsPerRound => _combat.Json.TryGetProperty("schedule", out JsonElement sched)
        && sched.ValueKind == JsonValueKind.Object
        && sched.TryGetProperty("max_slots", out JsonElement maxEl)
            ? Math.Max(1, maxEl.GetInt32())
            : 4;

    internal int CurrentTick => _currentTick;

    internal string? ActiveSlotId => _activeSlot?.Id;

    internal int ActiveSlotIndex => _activeSlot?.SlotIndex ?? -1;

    internal CombatClockObservation ObserveClock() => new(
        ScheduleMode,
        _round,
        _currentTick,
        TicksPerRound,
        ScheduleDirection,
        _activeSlot?.Id,
        _activeSlot?.SlotIndex ?? -1);

    internal IReadOnlyList<CombatScheduleSlotState> ObserveScheduledSlots() => _scheduledSlots
        .Select(slot => new CombatScheduleSlotState(
            slot.Id,
            slot.ActorId,
            slot.Tick,
            slot.SlotIndex,
            slot.Order,
            slot.ActionId,
            slot.TargetIds is null ? null : [.. slot.TargetIds],
            slot.Tag,
            slot.Priority,
            slot.Executed))
        .ToList();

    internal IReadOnlyList<CombatOrderState> ObserveCombatantOrders() => _combatantOrders.Values
        .OrderBy(o => o.ActorId, StringComparer.Ordinal)
        .Select(o => new CombatOrderState(
            o.ActorId,
            o.Order,
            o.Stance,
            o.ActionId,
            o.TargetIds is null ? null : [.. o.TargetIds]))
        .ToList();

    internal IReadOnlyList<CombatTimedEffectState> ObserveTimedEffects() => _timedEffects
        .Select(effect => new CombatTimedEffectState(
            effect.Id,
            effect.Kind,
            effect.Tag,
            effect.Name,
            effect.Scope,
            effect.TargetSide,
            effect.TargetGroup,
            effect.TargetActorId,
            effect.OwnerId,
            effect.Power,
            effect.RemainingRounds,
            effect.TickAt,
            effect.TickPhase,
            effect.DecayPerRound,
            effect.SourceDefinitionId,
            effect.TickOperationPath,
            effect.PlacedRound,
            effect.LastTickedRound))
        .ToList();

    /// <summary>Highest active timed combat effect power with <paramref name="tag"/> affecting <paramref name="creature"/> (or battlefield when null).</summary>
    internal decimal TimedEffectPowerFor(Creature? creature, string tag)
    {
        if (_timedEffects.Count == 0 || string.IsNullOrWhiteSpace(tag))
        {
            return 0m;
        }

        Combatant? member = creature is null ? null : OwnerOf(creature);
        decimal best = 0m;
        foreach (ActiveTimedEffect effect in _timedEffects)
        {
            if (!string.Equals(effect.Tag, tag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (member is not null ? TimedEffectAffects(effect, member) : effect.Scope == "battlefield")
            {
                if (effect.Power > best)
                {
                    best = effect.Power;
                }
            }
        }

        return best;
    }

    /// <summary>Enqueues a scheduled action or event slot on the current round's combat timeline.</summary>
    private int NormalizeScheduledSlotTick(int requestedTick)
    {
        int clamped = Math.Clamp(requestedTick, 1, TicksPerRound);
        if (IsActionSlotsSchedule && _roundOpen && _currentTick >= 1 && _currentTick <= TicksPerRound)
        {
            // Keep timeline strictly monotonic: hastening or inserting a slot past _currentTick
            // clamps it to _currentTick so processed ticks and combat.tick events never replay (R12004-14).
            if (ScheduleDescending && clamped > _currentTick)
            {
                return _currentTick;
            }

            if (!ScheduleDescending && clamped < _currentTick)
            {
                return _currentTick;
            }
        }

        return clamped;
    }

    internal string ScheduleSlot(
        string actorId,
        int tick,
        int? slotIndex = null,
        string? order = null,
        string? actionId = null,
        IReadOnlyList<string>? targetIds = null,
        string? tag = null,
        int priority = 0)
    {
        string normalizedActor = actorId?.Trim() ?? string.Empty;
        int resolvedSlotIndex = slotIndex ?? (string.IsNullOrEmpty(normalizedActor)
            ? 0
            : _scheduledSlots.Count(s => string.Equals(s.ActorId, normalizedActor, StringComparison.Ordinal)));
        string id = $"slot-{++_nextSlotSequence}";
        _scheduledSlots.Add(new ScheduledSlot
        {
            Id = id,
            ActorId = normalizedActor,
            Tick = NormalizeScheduledSlotTick(tick),
            SlotIndex = Math.Max(0, resolvedSlotIndex),
            Order = order?.Trim() ?? string.Empty,
            ActionId = string.IsNullOrWhiteSpace(actionId) ? null : actionId.Trim(),
            TargetIds = targetIds is { Count: > 0 } ? targetIds.Where(t => !string.IsNullOrWhiteSpace(t)).ToList() : null,
            Tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim(),
            Priority = priority,
            Executed = false,
        });
        return id;
    }

    /// <summary>Modifies or cancels one or more pending scheduled slots matching <paramref name="id"/>, <paramref name="actorId"/>, or <paramref name="tag"/>.</summary>
    internal int AdjustScheduledSlot(
        string? id = null,
        string? actorId = null,
        string? tag = null,
        int? newTick = null,
        string? newOrder = null,
        string? newActionId = null,
        int? newPriority = null,
        bool cancel = false)
    {
        int matched = 0;
        foreach (ScheduledSlot slot in _scheduledSlots)
        {
            if (slot.Executed)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(id) && !string.Equals(slot.Id, id.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(actorId) && !string.Equals(slot.ActorId, actorId.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(tag) && !string.Equals(slot.Tag, tag.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            matched++;
            if (cancel)
            {
                slot.Executed = true;
                continue;
            }

            if (newTick is int t)
            {
                slot.Tick = NormalizeScheduledSlotTick(t);
            }

            if (newOrder is not null)
            {
                slot.Order = newOrder.Trim();
            }

            if (newActionId is not null)
            {
                slot.ActionId = string.IsNullOrWhiteSpace(newActionId) ? null : newActionId.Trim();
            }

            if (newPriority is int p)
            {
                slot.Priority = p;
            }
        }

        return matched;
    }

    /// <summary>Sets or clears a combatant's rule-defined battle order and stance for the current round.</summary>
    internal bool SetCombatantOrder(
        string actorId,
        string? order = null,
        string? stance = null,
        string? actionId = null,
        IReadOnlyList<string>? targetIds = null,
        bool clear = false)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return false;
        }

        string key = actorId.Trim();
        if (clear)
        {
            return _combatantOrders.Remove(key);
        }

        if (!_combatantOrders.TryGetValue(key, out MutableCombatOrder? record))
        {
            record = new MutableCombatOrder { ActorId = key };
            _combatantOrders[key] = record;
        }

        if (order is not null)
        {
            record.Order = order.Trim();
        }

        if (stance is not null)
        {
            record.Stance = stance.Trim();
        }

        if (actionId is not null)
        {
            record.ActionId = string.IsNullOrWhiteSpace(actionId) ? null : actionId.Trim();
        }

        if (targetIds is not null)
        {
            record.TargetIds = targetIds.Count == 0 ? null : targetIds.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        }

        return true;
    }

    /// <summary>Applies a timed combat effect from a TS script or external domain call.</summary>
    internal string ApplyTimedEffectFromScript(
        string kind,
        string tag,
        string? name,
        string scope,
        int? targetSide,
        int? targetGroup,
        string? targetActorId,
        string? ownerId,
        decimal power,
        int rounds,
        int? tickAt = null,
        string? tickPhase = null,
        decimal decayPerRound = 0m,
        string stackMode = "replace")
    {
        return AddOrUpdateTimedEffect(
            kind: string.IsNullOrWhiteSpace(kind) ? "effect" : kind.Trim(),
            tag: tag.Trim(),
            name: string.IsNullOrWhiteSpace(name) ? tag.Trim() : name.Trim(),
            scope: NormalizeEffectScope(scope),
            targetSide: targetSide,
            targetGroup: targetGroup,
            targetActorId: string.IsNullOrWhiteSpace(targetActorId) ? null : targetActorId.Trim(),
            ownerId: string.IsNullOrWhiteSpace(ownerId) ? (_activeActor?.Id ?? string.Empty) : ownerId.Trim(),
            power: power,
            rounds: Math.Max(1, rounds),
            tickAt: tickAt,
            tickPhase: NormalizeTickPhase(tickPhase, tickAt),
            decayPerRound: Math.Max(0m, decayPerRound),
            stackMode: stackMode,
            sourceDefinitionId: null,
            tickOperationPath: null);
    }

    /// <summary>Removes matching timed combat effects (by ID, or by optional tag/kind/scope/target filters).</summary>
    internal int RemoveTimedEffects(
        string? id = null,
        string? tag = null,
        string? kind = null,
        string? scope = null,
        int? targetSide = null,
        int? targetGroup = null,
        string? targetActorId = null)
    {
        int removed = 0;
        for (int i = _timedEffects.Count - 1; i >= 0; i--)
        {
            ActiveTimedEffect effect = _timedEffects[i];
            if (!string.IsNullOrWhiteSpace(id) && !string.Equals(effect.Id, id.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(tag) && !string.Equals(effect.Tag, tag.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(kind) && !string.Equals(effect.Kind, kind.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(scope)
                && !string.Equals(scope.Trim(), "any", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(effect.Scope, scope.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (targetSide is int side && effect.TargetSide != side)
            {
                continue;
            }

            if (targetGroup is int group && effect.TargetGroup != group)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(targetActorId)
                && !string.Equals(effect.TargetActorId, targetActorId.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            _timedEffects.RemoveAt(i);
            removed++;
            Record(new CombatEffectFact("removed", effect.Name, $"{effect.Kind}:{effect.Tag}", DescribeEffectScope(effect), effect.Power, 0));
        }

        return removed;
    }

    private void RaiseRoundStartAndSchedule()
    {
        _scheduledSlots.Clear();
        _activeSlot = null;
        _activeSlotHandledByOrder = false;
        _currentTick = IsActionSlotsSchedule
            ? (ScheduleDescending ? TicksPerRound + 1 : 0)
            : 0;
        _lastTickEventRound = 0;
        _lastTickEventTick = int.MinValue;
        SetCombatMoment(_round);

        // Tick timed effects configured for round_start (may suspend on manual reaction).
        TickTimedEffects("round_start", null);

        ContinueRoundStartAfterEffects();
    }

    private void ContinueRoundStartAfterEffects()
    {
        List<string> livingActors = Everyone
            .Where(member => !member.Defeated && !member.Escaped)
            .Select(member => member.Id)
            .ToList();

        if (_hookContext is not null)
        {
            List<PlayFact> roundFacts = [];
            List<CombatQueuedScriptOp> roundOps = [];
            _rules.Domains.Raise(
                Sdk.RpgHooks.CombatRoundStart,
                HookContextWithDeferredOps(roundFacts, roundOps),
                new Sdk.CombatRoundStartRaised(
                    _round,
                    _combat.QualifiedId,
                    ScheduleMode,
                    TicksPerRound,
                    livingActors,
                    _timedEffects.Count));
            PublishHookFacts(roundFacts);
            // Persist round-start continuation BEFORE draining queued ops so a manual hit reaction
            // during combat.round_start resumes scheduling the same round without skipping it (R12004-17).
            _pendingRoundStartSchedule = true;
            DrainHookQueuedCombatScriptOps(roundOps);
        }

        FinishRoundStartScheduling();
    }

    private void FinishRoundStartScheduling()
    {
        _pendingRoundStartSchedule = false;
        if (!IsActionSlotsSchedule)
        {
            return;
        }

        List<string> livingActors = Everyone
            .Where(member => !member.Defeated && !member.Escaped)
            .Select(member => member.Id)
            .ToList();

        if (_hookContext is not null)
        {
            List<PlayFact> schedFacts = [];
            Sdk.CombatScheduleAnswer? answer = _rules.Domains.Ask(
                Sdk.RpgHooks.CombatSchedule,
                _hookContext(schedFacts),
                new Sdk.CombatScheduleQuery(
                    _round,
                    _combat.QualifiedId,
                    TicksPerRound,
                    ScheduleDirection,
                    MaxSlotsPerRound,
                    livingActors));
            PublishHookFacts(schedFacts);

            if (!string.IsNullOrWhiteSpace(answer?.ScheduleJson))
            {
                TryApplyScheduledSlotsJson(answer.ScheduleJson!);
            }
        }

        if (_scheduledSlots.Count == 0)
        {
            PopulateDefaultActionSlots();
        }
    }

    private bool HasCompleteRolledInitiativeConfig() =>
        _combat.Json.TryGetProperty("initiative", out _)
        && _combat.Json.TryGetProperty("initiative_by", out _)
        && _combat.Json.TryGetProperty("initiative_order", out _)
        && _combat.Json.TryGetProperty("initiative_each", out _);

    private void PopulateDefaultActionSlots()
    {
        // Only invoke TurnOrder() when a complete rolled-initiative configuration exists (R12004-9).
        List<Combatant> ordered = HasCompleteRolledInitiativeConfig()
            ? TurnOrder()
            : Everyone.Where(member => !member.Defeated && !member.Escaped).ToList();
        if (ordered.Count == 0)
        {
            return;
        }

        int total = ordered.Count;
        int ticks = TicksPerRound;
        for (int i = 0; i < total; i++)
        {
            Combatant member = ordered[i];
            int tick = ScheduleDescending
                ? Math.Max(1, ticks - (int)Math.Floor((decimal)i * ticks / Math.Max(1, total)))
                : Math.Min(ticks, 1 + (int)Math.Floor((decimal)i * ticks / Math.Max(1, total)));
            ScheduleSlot(member.Id, tick, slotIndex: 0, priority: total - i);
        }
    }

    private void TryApplyScheduledSlotsJson(string rawJson)
    {
        string trimmed = rawJson.Trim();
        if (!trimmed.StartsWith('[') && !trimmed.StartsWith('{'))
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement arrayEl = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement
                : (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("slots", out JsonElement nested)
                    && nested.ValueKind == JsonValueKind.Array
                        ? nested
                        : default);
            if (arrayEl.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement item in arrayEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string actor = item.TryGetProperty("actor", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
                    ? aEl.GetString()!
                    : (item.TryGetProperty("actor_id", out JsonElement aidEl) && aidEl.ValueKind == JsonValueKind.String
                        ? aidEl.GetString()!
                        : string.Empty);
                if (!item.TryGetProperty("tick", out JsonElement tickEl) || !tickEl.TryGetInt32(out int tick))
                {
                    continue;
                }

                int? slotIdx = item.TryGetProperty("slot", out JsonElement sEl) && sEl.TryGetInt32(out int sVal)
                    ? sVal
                    : (item.TryGetProperty("slot_index", out JsonElement siEl) && siEl.TryGetInt32(out int siVal) ? siVal : null);
                string? order = item.TryGetProperty("order", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String ? oEl.GetString() : null;
                string? action = item.TryGetProperty("action", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String
                    ? actEl.GetString()
                    : (item.TryGetProperty("action_id", out JsonElement actIdEl) && actIdEl.ValueKind == JsonValueKind.String ? actIdEl.GetString() : null);
                string? tag = item.TryGetProperty("tag", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String ? tagEl.GetString() : null;
                int priority = item.TryGetProperty("priority", out JsonElement pEl) && pEl.TryGetInt32(out int pVal) ? pVal : 0;
                List<string>? targets = null;
                if (item.TryGetProperty("targets", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Array)
                {
                    targets = tEl.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                        .Select(e => e.GetString()!)
                        .ToList();
                }

                ScheduleSlot(actor, tick, slotIdx, order, action, targets, tag, priority);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON gracefully so a script cannot crash the combat loop.
        }
    }

    private Combatant? NextScheduledActor()
    {
        int guard = 0;
        const int MaxTimelineStepsPerRound = 10000;
        while (guard++ < MaxTimelineStepsPerRound)
        {
            if (Winner() is not null || StandingSides() <= 1)
            {
                return null;
            }

            // If a tick effect suspended on a manual reaction and just resumed, make sure combat.tick
            // fires once for _currentTick before running any pending slots at _currentTick.
            if (_lastTickEventRound == _round && _lastTickEventTick == _currentTick)
            {
                // Already raised combat.tick for this tick.
            }
            else if (_currentTick >= 1 && _currentTick <= TicksPerRound)
            {
                RaiseCombatTickIfNeeded(_currentTick);
                if (Winner() is not null || StandingSides() <= 1)
                {
                    return null;
                }
            }

            ScheduledSlot? nextSlot = PickNextPendingSlot();
            int? nextEffectTick = PickNextPendingEffectTick();
            if (nextSlot is null && nextEffectTick is null)
            {
                return null;
            }

            int nextTick;
            if (nextSlot is not null && nextEffectTick is int effTick)
            {
                nextTick = ScheduleDescending
                    ? Math.Max(nextSlot.Tick, effTick)
                    : Math.Min(nextSlot.Tick, effTick);
            }
            else if (nextSlot is not null)
            {
                nextTick = nextSlot.Tick;
            }
            else
            {
                nextTick = nextEffectTick!.Value;
            }

            if (nextTick != _currentTick)
            {
                _currentTick = nextTick;
                _activeSlot = null;
        _activeSlotHandledByOrder = false;
                SetCombatMoment(_round);

                // 1. Tick scheduled timed effects at this tick (may suspend on manual reaction).
                TickTimedEffects("tick", nextTick);
                if (Winner() is not null || StandingSides() <= 1)
                {
                    return null;
                }

                // 2. Raise combat.tick so scripts can react to countdowns, blinks, clouds, and ready actors.
                RaiseCombatTickIfNeeded(nextTick);

                // Re-scan after tick effects and combat.tick hooks (they may have added/canceled slots).
                continue;
            }

            // Pick the highest-priority pending slot at _currentTick.
            ScheduledSlot? chosen = _scheduledSlots
                .Where(s => !s.Executed && s.Tick == _currentTick)
                .OrderByDescending(s => s.Priority)
                .ThenBy(s => s.SlotIndex)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (chosen is null)
            {
                continue;
            }

            if (string.IsNullOrEmpty(chosen.ActorId))
            {
                chosen.Executed = true;
                continue;
            }

            Combatant? actor = Find(chosen.ActorId);
            if (actor is null || actor.Defeated || actor.Escaped)
            {
                chosen.Executed = true;
                continue;
            }

            _activeSlot = chosen;
            SetCombatMoment(_round);
            return actor;
        }

        return null;
    }

    private void RaiseCombatTickIfNeeded(int tick)
    {
        if (_lastTickEventRound == _round && _lastTickEventTick == tick)
        {
            return;
        }

        _lastTickEventRound = _round;
        _lastTickEventTick = tick;
        if (_hookContext is null)
        {
            return;
        }

        List<ScheduledSlot> atTick = _scheduledSlots
            .Where(s => !s.Executed && s.Tick == tick)
            .OrderByDescending(s => s.Priority)
            .ThenBy(s => s.SlotIndex)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
        List<string> readyActors = atTick
            .Where(s => !string.IsNullOrEmpty(s.ActorId))
            .Select(s => s.ActorId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<string> slotIds = atTick.Select(s => s.Id).ToList();
        List<string> tags = atTick
            .Where(s => !string.IsNullOrEmpty(s.Tag))
            .Select(s => s.Tag!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        List<PlayFact> tickFacts = [];
        List<CombatQueuedScriptOp> tickOps = [];
        _rules.Domains.Raise(
            Sdk.RpgHooks.CombatTick,
            HookContextWithDeferredOps(tickFacts, tickOps),
            new Sdk.CombatTickRaised(
                _round,
                tick,
                ScheduleDirection,
                _combat.QualifiedId,
                readyActors,
                slotIds,
                tags));
        PublishHookFacts(tickFacts);
        DrainHookQueuedCombatScriptOps(tickOps);
    }

    private ScheduledSlot? PickNextPendingSlot()
    {
        IEnumerable<ScheduledSlot> pending = _scheduledSlots.Where(s => !s.Executed);
        return ScheduleDescending
            ? pending.OrderByDescending(s => s.Tick).ThenByDescending(s => s.Priority).ThenBy(s => s.SlotIndex).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault()
            : pending.OrderBy(s => s.Tick).ThenByDescending(s => s.Priority).ThenBy(s => s.SlotIndex).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();
    }

    private int? PickNextPendingEffectTick()
    {
        // Keep timed-effect tick selection strictly monotonic relative to _currentTick (R12004-5).
        IEnumerable<int> ticks = _timedEffects
            .Where(e => e.TickPhase == "tick"
                && e.TickAt is int ta
                && e.LastTickedRound < _round
                && (ScheduleDescending ? ta < _currentTick : ta > _currentTick))
            .Select(e => e.TickAt!.Value);
        if (!ticks.Any())
        {
            return null;
        }

        return ScheduleDescending ? ticks.Max() : ticks.Min();
    }

    private static (HashSet<string>? Allow, HashSet<string>? Deny) ParseLegalActionsFilter(string? filterJson)
    {
        if (string.IsNullOrWhiteSpace(filterJson))
        {
            return (null, null);
        }

        HashSet<string>? allow = null;
        HashSet<string>? deny = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(filterJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonElement el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                    {
                        allow.Add(el.GetString()!);
                    }
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("allow", out JsonElement allowEl) && allowEl.ValueKind == JsonValueKind.Array)
                {
                    allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonElement el in allowEl.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                        {
                            allow.Add(el.GetString()!);
                        }
                    }
                }

                if (doc.RootElement.TryGetProperty("deny", out JsonElement denyEl) && denyEl.ValueKind == JsonValueKind.Array)
                {
                    deny = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonElement el in denyEl.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                        {
                            deny.Add(el.GetString()!);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            return (null, null);
        }

        return (allow, deny);
    }

    private string BuildCandidatesJson(
        Combatant actor,
        IReadOnlyList<(string Id, string ActionId, string Name, decimal? Range, string? ItemId, int? ItemCharges, string? SpellId, bool IsMove, IReadOnlyList<Combatant> Targets)> entries)
    {
        JsonArray arr = [];
        foreach (var e in entries)
        {
            JsonArray targetsArr = [];
            foreach (Combatant target in e.Targets)
            {
                decimal dist = _field is not null && actor.Creature.Position is not null && target.Creature.Position is not null
                    ? Distance(actor.Creature, target.Creature)
                    : 0m;
                targetsArr.Add((JsonNode?)new JsonObject
                {
                    ["id"] = target.Id,
                    ["distance"] = dist,
                    ["row"] = target.Row,
                });
            }

            arr.Add((JsonNode?)new JsonObject
            {
                ["id"] = e.Id,
                ["action_id"] = e.ActionId,
                ["name"] = e.Name,
                ["range"] = e.Range,
                ["item_id"] = e.ItemId,
                ["item_charges"] = e.ItemCharges,
                ["spell_id"] = e.SpellId,
                ["is_move"] = e.IsMove,
                ["targets"] = targetsArr,
            });
        }

        return arr.ToJsonString();
    }

    private (HashSet<string>? Allow, HashSet<string>? Deny) AskLegalActionsHook(
        Combatant actor,
        List<string> actionIds,
        List<string> actionNames,
        string candidatesJson)
    {
        if (_hookContext is null || !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatLegalActions, _rules.Scripts))
        {
            return (null, null);
        }

        _combatantOrders.TryGetValue(actor.Id, out MutableCombatOrder? orderState);
        string currentOrder = !string.IsNullOrEmpty(_activeSlot?.Order) ? _activeSlot.Order : (orderState?.Order ?? string.Empty);
        string currentStance = orderState?.Stance ?? string.Empty;

        List<PlayFact> hookFacts = [];
        Sdk.CombatLegalActionsAnswer? answer = _rules.Domains.Ask(
            Sdk.RpgHooks.CombatLegalActions,
            _hookContext(hookFacts),
            new Sdk.CombatLegalActionsQuery(
                _round,
                _currentTick,
                _activeSlot?.SlotIndex ?? -1,
                actor.Id,
                actor.DisplayName,
                actor.Side,
                actor.Group,
                actor.Row,
                actor.Depth,
                currentOrder,
                currentStance,
                actor.Creature.Conditions.Select(c => c.QualifiedId).ToList(),
                actor.Creature.Equipment.Select(e => e.QualifiedId).ToList(),
                actionIds,
                actionNames,
                candidatesJson));
        PublishHookFacts(hookFacts);

        return ParseLegalActionsFilter(answer?.FilterJson);
    }

    private List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> FilterLegalActionsWithHook(
        Combatant actor,
        List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> options)
    {
        if (_hookContext is null || options.Count == 0 || !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatLegalActions, _rules.Scripts))
        {
            return options;
        }

        List<string> actionIds = [];
        List<string> actionNames = [];
        List<(string Id, string ActionId, string Name, decimal? Range, string? ItemId, int? ItemCharges, string? SpellId, bool IsMove, IReadOnlyList<Combatant> Targets)> meta = [];
        foreach ((UseOption use, List<Combatant> targets, _, _) in options)
        {
            int idx = actor.Uses.IndexOf(use);
            string choiceId = idx >= 0 ? ActionUseId(actor, idx, use) : use.Action.QualifiedId;
            actionIds.Add(choiceId);
            actionNames.Add(use.Name);
            meta.Add((choiceId, use.Action.QualifiedId, use.Name, PreviewRange(actor, use), use.Item?.QualifiedId, actor.ItemCharges(use), (use.Spell ?? use.DeviceSpell)?.QualifiedId, IsPureMoveAction(use.Action), targets));
        }

        (HashSet<string>? allow, HashSet<string>? deny) = AskLegalActionsHook(actor, actionIds, actionNames, BuildCandidatesJson(actor, meta));
        if (allow is null && deny is null)
        {
            return options;
        }

        List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> filtered = [];
        for (int i = 0; i < options.Count; i++)
        {
            UseOption use = options[i].Use;
            string choiceId = actionIds[i];
            bool MatchesAny(HashSet<string> set) =>
                set.Contains(choiceId)
                || set.Contains(use.Action.QualifiedId)
                || set.Contains(use.Action.Id)
                || set.Contains(use.Name)
                || (use.Spell is not null && (set.Contains(use.Spell.QualifiedId) || set.Contains(use.Spell.Id)))
                || (use.DeviceSpell is not null && (set.Contains(use.DeviceSpell.QualifiedId) || set.Contains(use.DeviceSpell.Id)))
                || (use.Item is not null && (set.Contains(use.Item.QualifiedId) || set.Contains(use.Item.Id)));

            if (allow is not null && !MatchesAny(allow))
            {
                continue;
            }

            if (deny is not null && MatchesAny(deny))
            {
                continue;
            }

            filtered.Add(options[i]);
        }

        return filtered;
    }

    private List<CombatActionChoice> FilterActionChoicesWithHook(
        Combatant actor,
        List<CombatActionChoice> choices,
        List<CombatUnavailableAction> unavailable)
    {
        if (_hookContext is null || choices.Count == 0 || !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatLegalActions, _rules.Scripts))
        {
            return choices;
        }

        List<string> actionIds = [];
        List<string> actionNames = [];
        List<(string Id, string ActionId, string Name, decimal? Range, string? ItemId, int? ItemCharges, string? SpellId, bool IsMove, IReadOnlyList<Combatant> Targets)> meta = [];
        foreach (CombatActionChoice ch in choices)
        {
            actionIds.Add(ch.Id);
            actionNames.Add(ch.Name);
            List<Combatant> resolvedTargets = ch.Targets
                .Select(t => Find(t.Id))
                .Where(c => c is not null)
                .Cast<Combatant>()
                .ToList();
            meta.Add((ch.Id, ch.ActionId, ch.Name, ch.Range, ch.ItemId, ch.ItemCharges, ch.SpellId, ch.IsMoveAction, resolvedTargets));
        }

        (HashSet<string>? allow, HashSet<string>? deny) = AskLegalActionsHook(actor, actionIds, actionNames, BuildCandidatesJson(actor, meta));
        if (allow is null && deny is null)
        {
            return choices;
        }

        static string LocalPart(string qualified)
        {
            int sep = qualified.IndexOf(':');
            return sep >= 0 && sep + 1 < qualified.Length ? qualified[(sep + 1)..] : qualified;
        }

        List<CombatActionChoice> kept = [];
        foreach (CombatActionChoice ch in choices)
        {
            bool MatchesAny(HashSet<string> set) =>
                set.Contains(ch.Id)
                || set.Contains(ch.ActionId)
                || set.Contains(LocalPart(ch.ActionId))
                || set.Contains(ch.Name)
                || (ch.SpellId is not null && (set.Contains(ch.SpellId) || set.Contains(LocalPart(ch.SpellId))))
                || (ch.ItemId is not null && (set.Contains(ch.ItemId) || set.Contains(LocalPart(ch.ItemId))));

            if ((allow is not null && !MatchesAny(allow)) || (deny is not null && MatchesAny(deny)))
            {
                unavailable.Add(new CombatUnavailableAction(
                    ch.Id,
                    ch.ActionId,
                    ch.Name,
                    ch.SpellId,
                    ch.Cost,
                    ch.TargetKind,
                    ch.Range,
                    "Disallowed by combat rules"));
                continue;
            }

            kept.Add(ch);
        }

        return kept;
    }

    private bool AskCombatOrderHook(
        string phase,
        Combatant actor,
        string? actionId,
        string? actionName,
        IReadOnlyList<string>? targets)
    {
        if (_hookContext is null || !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatOrder, _rules.Scripts))
        {
            return false;
        }

        _combatantOrders.TryGetValue(actor.Id, out MutableCombatOrder? orderState);
        string currentOrder = !string.IsNullOrEmpty(_activeSlot?.Order) ? _activeSlot.Order : (orderState?.Order ?? string.Empty);
        string currentStance = orderState?.Stance ?? string.Empty;
        string resolvedAction = !string.IsNullOrWhiteSpace(actionId)
            ? actionId!
            : (_activeSlot?.ActionId ?? orderState?.ActionId ?? string.Empty);
        IReadOnlyList<string> resolvedTargets = targets is { Count: > 0 }
            ? targets
            : (_activeSlot?.TargetIds ?? orderState?.TargetIds ?? (IReadOnlyList<string>)[]);

        List<PlayFact> hookFacts = [];
        List<CombatQueuedScriptOp> orderOps = [];
        Sdk.CombatOrderAnswer? answer = _rules.Domains.Ask(
            Sdk.RpgHooks.CombatOrder,
            HookContextWithDeferredOps(hookFacts, orderOps),
            new Sdk.CombatOrderQuery(
                phase,
                _round,
                _currentTick,
                _activeSlot?.Id ?? string.Empty,
                _activeSlot?.SlotIndex ?? -1,
                actor.Id,
                actor.DisplayName,
                actor.Side,
                actor.Group,
                actor.Row,
                currentOrder,
                currentStance,
                resolvedAction,
                actionName ?? string.Empty,
                resolvedTargets,
                _activeSlot?.Tag ?? string.Empty));
        PublishHookFacts(hookFacts);
        bool handled = answer?.Handled == true;
        if (handled && string.Equals(phase, "execute", StringComparison.OrdinalIgnoreCase))
        {
            _activeSlotHandledByOrder = true;
        }

        DrainHookQueuedCombatScriptOps(orderOps);
        return handled;
    }

    private bool TryExecuteScheduledAction(Combatant actor)
    {
        if (_activeSlot is null || string.IsNullOrWhiteSpace(_activeSlot.ActionId))
        {
            return false;
        }

        string wanted = _activeSlot.ActionId.Trim();
        List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> legal = Options(actor, preview: true, allCandidates: true).ToList();
        (UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)? match = null;
        foreach (var entry in legal)
        {
            int idx = actor.Uses.IndexOf(entry.Use);
            string choiceId = idx >= 0 ? ActionUseId(actor, idx, entry.Use) : entry.Use.Action.QualifiedId;
            if (string.Equals(choiceId, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Use.Action.QualifiedId, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Use.Action.Id, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Use.Name, wanted, StringComparison.OrdinalIgnoreCase)
                || (entry.Use.Spell is not null && (string.Equals(entry.Use.Spell.QualifiedId, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(entry.Use.Spell.Id, wanted, StringComparison.OrdinalIgnoreCase)))
                || (entry.Use.DeviceSpell is not null && (string.Equals(entry.Use.DeviceSpell.QualifiedId, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(entry.Use.DeviceSpell.Id, wanted, StringComparison.OrdinalIgnoreCase)))
                || (entry.Use.Item is not null && (string.Equals(entry.Use.Item.QualifiedId, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(entry.Use.Item.Id, wanted, StringComparison.OrdinalIgnoreCase))))
            {
                match = entry;
                break;
            }
        }

        if (match is not { } chosen)
        {
            Record(new TurnSkippedFact(actor.DisplayName, $"scheduled action '{wanted}' is unavailable"), subject: actor);
            return true;
        }

        string targetKind = chosen.Use.Action.Json.GetProperty("target").GetString()!;
        bool hasMaxTargets = HasMaximumTargets(chosen.Use.Action);
        bool hasPortions = chosen.Use.Action.Json.TryGetProperty("portions", out _);
        List<Combatant> targets;
        if (_activeSlot.TargetIds is { Count: > 0 } wantedTargets)
        {
            targets = [];
            foreach (string wantedId in wantedTargets)
            {
                Combatant? foundTarget = chosen.Targets.FirstOrDefault(c => string.Equals(c.Id, wantedId, StringComparison.Ordinal));
                if (foundTarget is null)
                {
                    // Explicit stale-target outcome instead of silently retargeting (R12004-8).
                    Record(new TurnSkippedFact(actor.DisplayName, $"planned target '{wantedId}' for scheduled action '{chosen.Use.Name}' is no longer legal"), subject: actor);
                    return true;
                }

                targets.Add(foundTarget);
            }

            if (targetKind is "enemy_group" or "ally_group" && !hasMaxTargets && !hasPortions && targets.Count == 1)
            {
                int chosenGroup = targets[0].Group;
                targets = chosen.Targets.Where(c => c.Group == chosenGroup).ToList();
            }

            if (!hasMaxTargets
                && !hasPortions
                && targetKind is not ("all_enemies" or "all_allies" or "enemy_group" or "ally_group")
                && targets.Count != 1)
            {
                Record(new TurnSkippedFact(actor.DisplayName, $"scheduled action '{chosen.Use.Name}' accepts exactly one target"), subject: actor);
                return true;
            }

            if (hasPortions && chosen.PortionCount is int pc && targets.Count > pc)
            {
                Record(new TurnSkippedFact(actor.DisplayName, $"scheduled action '{chosen.Use.Name}' allows at most {pc} target(s)"), subject: actor);
                return true;
            }

            if (!TryValidateExplicitTargets(actor, chosen.Use, targets, chosen.Targets, chosen.PortionCount, out string? cardinalityReason))
            {
                Record(new TurnSkippedFact(actor.DisplayName, cardinalityReason ?? $"invalid targets for '{chosen.Use.Name}'"), subject: actor);
                return true;
            }
        }
        else
        {
            targets = Targets(actor, chosen.Use, preview: false, allCandidates: false);
        }

        if (targets.Count == 0)
        {
            Record(new TurnSkippedFact(actor.DisplayName, $"no legal target for scheduled action '{chosen.Use.Name}'"), subject: actor);
            return true;
        }

        Definition? prevSpell = _activeSpell;
        int prevPower = _activeSpellPower;
        int prevMaxPower = _activeSpellMaxPower;
        int autoPower = 1;
        int autoMaxPower = 1;
        if (chosen.Use.Spell is Definition sp)
        {
            RustyTales.Core.Domains.SpellPowerBounds b = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, sp, _dice);
            autoPower = b.Default;
            autoMaxPower = b.Max;
            _activeSpell = sp;
            _activeSpellPower = autoPower;
            _activeSpellMaxPower = autoMaxPower;
        }
        else if (chosen.Use.DeviceSpell is Definition dsp)
        {
            RustyTales.Core.Domains.SpellPowerBounds b = ResolveUsePowerBounds(actor, chosen.Use, _dice);
            autoPower = b.Default;
            autoMaxPower = b.Max;
            _activeSpell = dsp;
            _activeSpellPower = autoPower;
            _activeSpellMaxPower = autoMaxPower;
        }

        try
        {
            if (!TryResolveSpellCosts(
                actor,
                chosen.Use,
                autoPower,
                autoMaxPower,
                chosen.SpellCosts,
                offeredPoolCosts: null,
                out IReadOnlyDictionary<string, decimal>? committedSpellCosts,
                out IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts,
                out string? spellReason))
            {
                Record(new TurnSkippedFact(actor.DisplayName, spellReason ?? $"cannot pay for '{chosen.Use.Name}'"), subject: actor);
                return true;
            }

            // Use identical Spend + PayUse(payItem: false) -> max_targets -> Act ordering as manual commands (R12010-11 & R12004-8).
            if (hasMaxTargets)
            {
                int rollsBefore = _dice.Rolls.Count;
                Spend(actor, chosen.Use.Action);
                PayUse(actor, chosen.Use, committedSpellCosts, committedSpellPoolCosts, payItem: false);
                decimal maximum = Number(chosen.Use.Action, "$.max_targets", new Scope(actor.Creature, null, chosen.Use.Parameters, Item: chosen.Use.ItemCopy));
                int cap = (int)Math.Clamp(decimal.Floor(maximum), 0, targets.Count);
                if (cap == 0)
                {
                    HandleZeroTargetItemUse(actor, chosen.Use);
                    return true;
                }

                ResolveChosenAction(
                    actor,
                    chosen.Use,
                    targets,
                    null,
                    alreadyPaid: true,
                    committedMaxTargets: cap,
                    rollsBefore: rollsBefore,
                    committedPortions: chosen.PortionCount,
                    committedSpellCosts: committedSpellCosts,
                    committedSpellPoolCosts: committedSpellPoolCosts,
                    explicitTargets: _activeSlot.TargetIds is { Count: > 0 });
                return true;
            }

            ResolveChosenAction(
                actor,
                chosen.Use,
                targets,
                null,
                committedPortions: chosen.PortionCount,
                committedSpellCosts: committedSpellCosts,
                committedSpellPoolCosts: committedSpellPoolCosts,
                explicitTargets: _activeSlot.TargetIds is { Count: > 0 });
            return true;
        }
        finally
        {
            _activeSpell = prevSpell;
            _activeSpellPower = prevPower;
            _activeSpellMaxPower = prevMaxPower;
        }
    }

    /// <summary>Shared combat damage helper used by <c>damage</c> and <c>resist_save</c>, preserving shield absorption and hit reactions (R12004-6).</summary>
    private TrackOperations.TrackDamageResult ApplyStandardCombatDamage(
        Definition owner,
        string path,
        Scope scope,
        Combatant who,
        Combatant actor,
        Combatant? source,
        Definition track,
        string? damageType,
        decimal amount,
        int before)
    {
        Combatant damageSource = source ?? actor;
        if (damageType is not null && amount > 0m)
        {
            amount = Located(owner, path, () => _evaluator.AdjustDamage(who.Creature, damageSource.Creature, damageType, amount));
        }

        if (amount > 0m && who != damageSource && who.Side != damageSource.Side)
        {
            PendingDamage pending = new(who, damageSource, amount);
            PendingDamage? previous = _pendingDamage;
            _pendingDamage = pending;
            try
            {
                bool physical = scope.ConditionValues?.TryGetValue("physical", out decimal marker) == true && marker > 0;
                bool attack = scope.ConditionValues?.TryGetValue("attack", out decimal attackMarker) == true && attackMarker > 0;
                BeginDamageContinuation(owner, path, actor, who, damageSource, track, amount, before, physical, attack, damageType);
                React("hit", who, damageSource, physical: physical, attack: attack);
                amount = pending.Amount;
            }
            finally
            {
                EndDamageContinuation();
                _pendingDamage = previous;
            }
        }

        TrackOperations.TrackDamageResult damageResult = Located(owner, path, () => TrackOperations.DamageWithAbsorption(_rules, _evaluator, who.Creature, track, amount, damageType));
        foreach ((Definition shieldTrack, decimal absorbedAmount, decimal shieldRemaining) in damageResult.Absorbed)
        {
            Record(new DamageFact(who.DisplayName, shieldTrack, absorbedAmount, shieldRemaining, damageType), before, damageSource, [who]);
        }

        Record(new DamageFact(who.DisplayName, track, damageResult.PrimaryApplied, damageResult.PrimaryRemaining, damageType), before, damageSource, [who]);
        return damageResult;
    }

    private void TriggerPostDamageReactions(Combatant who, Combatant damageSource, decimal dealt)
    {
        bool fell = CheckDefeated(who);
        if (who != damageSource && who.Side != damageSource.Side && dealt > 0m)
        {
            React("damaged", who, damageSource);
        }

        if (fell && who.Side != damageSource.Side)
        {
            foreach (Combatant ally in Everyone.Where(member => member.Side == who.Side && member != who).ToList())
            {
                React("ally_defeated", ally, damageSource);
            }
        }
    }

    private (string Outcome, decimal SaveRoll, decimal PartialScale) ResolveResistSaveOutcome(
        decimal threshold,
        decimal? fullThreshold,
        string direction,
        decimal? explicitRoll,
        bool canHavePartial,
        decimal? partialScaleOpt)
    {
        decimal saveRoll = explicitRoll ?? _dice.Roll(1, 100);
        bool Compare(decimal r, decimal t) => direction == "over_or_equal" ? r >= t : r <= t;
        bool passedThreshold = Compare(saveRoll, threshold);
        decimal partialScale = partialScaleOpt is decimal ps ? Math.Max(0m, ps) : 0.5m;

        string outcome;
        if (fullThreshold is decimal ft && Compare(saveRoll, ft))
        {
            outcome = "resist";
        }
        else if (passedThreshold)
        {
            bool canPartial = canHavePartial && partialScale > 0m;
            outcome = canPartial ? "partial" : "resist";
        }
        else
        {
            outcome = "full";
        }

        return (outcome, saveRoll, partialScale);
    }

    private decimal ResolveResistSaveMagnitude(
        string outcome,
        decimal partialScale,
        int? diceCount,
        int? diceSides,
        decimal bonus,
        decimal? directAmount)
    {
        if (outcome == "resist")
        {
            return 0m;
        }

        bool hasDice = diceCount is not null && diceSides is not null;
        bool hasAmount = directAmount is not null;
        if (hasDice)
        {
            int fullDice = Math.Max(0, diceCount!.Value);
            int sides = Math.Max(1, diceSides!.Value);
            int diceToRoll = outcome == "partial"
                ? (fullDice == 0 || partialScale <= 0m ? 0 : Math.Max(1, (int)decimal.Floor(fullDice * partialScale)))
                : fullDice;
            long rolledSum = diceToRoll > 0 ? _dice.Roll(diceToRoll, sides) : 0;
            decimal effectiveBonus = outcome == "partial" ? decimal.Floor(bonus * partialScale) : bonus;
            return Math.Max(0m, rolledSum + effectiveBonus);
        }

        if (hasAmount)
        {
            decimal fullAmount = Math.Max(0m, directAmount!.Value + bonus);
            return outcome == "partial"
                ? (fullAmount <= 0m || partialScale <= 0m ? 0m : Math.Max(1m, decimal.Floor(fullAmount * partialScale)))
                : fullAmount;
        }

        if (bonus > 0m)
        {
            return outcome == "partial"
                ? Math.Max(0m, decimal.Floor(bonus * partialScale))
                : bonus;
        }

        return 0m;
    }

    /// <summary>Executes the shared <c>resist_save</c> resolver from a TypeScript combat hook (R12004-2 &amp; R12004-18).</summary>
    internal void RunScriptResistSave(
        string targetId,
        string? actorId,
        string effect,
        decimal threshold,
        decimal? fullThreshold,
        decimal? explicitRoll,
        string direction,
        int? diceCount,
        int? diceSides,
        decimal bonus,
        decimal? directAmount,
        decimal? partialScale,
        string? damageType,
        Definition? track)
    {
        Combatant? who = CombatantById(targetId);
        if (who is null || who.Defeated)
        {
            return;
        }

        Combatant source = (actorId is not null ? CombatantById(actorId) : null) ?? _activeActor ?? who;
        int before = _dice.Rolls.Count;
        bool canPartial = (diceCount is not null && diceSides is not null) || directAmount is not null;
        (string outcome, decimal saveRoll, decimal resolvedPartialScale) = ResolveResistSaveOutcome(
            threshold, fullThreshold, direction, explicitRoll, canPartial, partialScale);
        decimal magnitude = ResolveResistSaveMagnitude(
            outcome, resolvedPartialScale, diceCount, diceSides, bonus, directAmount);

        Record(
            new CombatResistSaveFact(who.DisplayName, effect, outcome, saveRoll, threshold, magnitude),
            before,
            subject: source,
            targets: [who]);

        if (magnitude > 0m && (diceCount is not null || directAmount is not null || damageType is not null || track is not null))
        {
            Definition targetTrack = track ?? _track;
            int dmgBefore = _dice.Rolls.Count;
            TrackOperations.TrackDamageResult res = ApplyStandardCombatDamage(
                _combat, "$", new Scope(source.Creature, who.Creature), who, source, source, targetTrack, damageType, magnitude, dmgBefore);
            TriggerPostDamageReactions(who, source, res.PrimaryApplied);
        }
    }

    private void RunResistSave(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant? target, Combatant? source)
    {
        Combatant who = operation.TryGetProperty("to", out JsonElement to) && to.GetString() == "self" ? actor : target ?? actor;
        string effect = operation.GetProperty("effect").GetString()!;
        int before = _dice.Rolls.Count;

        // Evaluate threshold and roll the save FIRST so full negation never rolls damage/amount dice (R12004-12).
        decimal threshold = Number(owner, $"{path}.threshold", scope);
        decimal? fullThreshold = operation.TryGetProperty("full_threshold", out _)
            ? Number(owner, $"{path}.full_threshold", scope)
            : null;
        string direction = operation.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
            ? dirEl.GetString()!
            : "under_or_equal";
        decimal? explicitRoll = operation.TryGetProperty("roll", out _)
            ? Number(owner, $"{path}.roll", scope)
            : null;
        bool hasDice = operation.TryGetProperty("dice_count", out _) && operation.TryGetProperty("dice_sides", out _);
        bool hasAmount = operation.TryGetProperty("amount", out _);
        bool hasOnPartial = operation.TryGetProperty("on_partial", out _);
        decimal? partialScaleOpt = operation.TryGetProperty("partial_scale", out _)
            ? Number(owner, $"{path}.partial_scale", scope)
            : null;

        (string outcome, decimal saveRoll, decimal partialScale) = ResolveResistSaveOutcome(
            threshold,
            fullThreshold,
            direction,
            explicitRoll,
            canHavePartial: hasDice || hasAmount || hasOnPartial,
            partialScaleOpt);

        decimal magnitude = 0m;
        if (outcome != "resist")
        {
            int? diceCount = hasDice ? (int)decimal.Floor(Number(owner, $"{path}.dice_count", scope)) : null;
            int? diceSides = hasDice ? (int)decimal.Floor(Number(owner, $"{path}.dice_sides", scope)) : null;
            decimal? directAmount = hasAmount ? Number(owner, $"{path}.amount", scope) : null;
            decimal bonus = operation.TryGetProperty("bonus", out _) ? Number(owner, $"{path}.bonus", scope) : 0m;
            magnitude = ResolveResistSaveMagnitude(outcome, partialScale, diceCount, diceSides, bonus, directAmount);
        }

        Record(
            new CombatResistSaveFact(who.DisplayName, effect, outcome, saveRoll, threshold, magnitude),
            before,
            subject: actor,
            targets: [who]);

        CheckResult saveResult = new(saveRoll, 0m, 0m, saveRoll, threshold, magnitude, outcome != "full", outcome);
        Scope outcomeScope = scope with { Check = saveResult };

        string branchName = outcome switch
        {
            "resist" => "on_resist",
            "partial" => "on_partial",
            _ => "on_full",
        };
        if (operation.TryGetProperty(branchName, out JsonElement branchOps)
            && branchOps.ValueKind == JsonValueKind.Array
            && branchOps.GetArrayLength() > 0)
        {
            RunOperations(owner, branchOps, $"{path}.{branchName}", outcomeScope, actor, who, source);
            return;
        }

        // Route automatic resist_save damage through ApplyStandardCombatDamage so shields & hit reactions work (R12004-6).
        if (magnitude > 0m && (hasDice || hasAmount || operation.TryGetProperty("damage_type", out _) || operation.TryGetProperty("track", out _)))
        {
            Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
            string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString()
                : null;
            int dmgBefore = _dice.Rolls.Count;
            TrackOperations.TrackDamageResult res = ApplyStandardCombatDamage(owner, path, scope, who, actor, source, track, damageType, magnitude, dmgBefore);
            TriggerPostDamageReactions(who, source ?? actor, res.PrimaryApplied);
        }
    }

    private void ApplyCombatEffectOperation(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant who)
    {
        string kind = operation.GetProperty("kind").GetString()!;
        string tag = operation.GetProperty("tag").GetString()!;
        string name = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()!
            : tag;
        string effScope = NormalizeEffectScope(operation.GetProperty("scope").GetString()!);
        decimal power = operation.TryGetProperty("power", out _)
            ? Number(owner, $"{path}.power", scope)
            : (scope.SpellPower > 0 ? scope.SpellPower : 1m);
        int rounds = Math.Max(1, (int)decimal.Truncate(Number(owner, $"{path}.rounds", scope)));
        int? tickAt = operation.TryGetProperty("tick_at", out _)
            ? (int)decimal.Truncate(Number(owner, $"{path}.tick_at", scope))
            : null;
        string? tickPhase = operation.TryGetProperty("tick_phase", out JsonElement phaseEl) && phaseEl.ValueKind == JsonValueKind.String
            ? phaseEl.GetString()
            : null;
        decimal decay = operation.TryGetProperty("decay", out _)
            ? Math.Max(0m, Number(owner, $"{path}.decay", scope))
            : 0m;
        string stackMode = operation.TryGetProperty("stack", out JsonElement stackEl) && stackEl.ValueKind == JsonValueKind.String
            ? stackEl.GetString()!
            : "replace";

        int? targetSide = effScope is "side" or "group" ? who.Side : null;
        int? targetGroup = effScope == "group" ? who.Group : null;
        string? targetActorId = effScope == "actor" ? who.Id : null;
        bool hasOnTick = operation.TryGetProperty("on_tick", out JsonElement onTickEl)
            && onTickEl.ValueKind == JsonValueKind.Array
            && onTickEl.GetArrayLength() > 0;

        AddOrUpdateTimedEffect(
            kind: kind,
            tag: tag,
            name: name,
            scope: effScope,
            targetSide: targetSide,
            targetGroup: targetGroup,
            targetActorId: targetActorId,
            ownerId: actor.Id,
            power: power,
            rounds: rounds,
            tickAt: tickAt,
            tickPhase: NormalizeTickPhase(tickPhase, tickAt),
            decayPerRound: decay,
            stackMode: stackMode,
            sourceDefinitionId: hasOnTick ? owner.QualifiedId : null,
            tickOperationPath: hasOnTick ? $"{path}.on_tick" : null);
    }

    private void RemoveCombatEffectOperation(JsonElement operation, Combatant who)
    {
        string? tag = operation.TryGetProperty("tag", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String ? tagEl.GetString() : null;
        string? kind = operation.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
        string? scope = operation.TryGetProperty("scope", out JsonElement scopeEl) && scopeEl.ValueKind == JsonValueKind.String ? scopeEl.GetString() : "any";
        int? targetSide = scope is "side" or "group" ? who.Side : null;
        int? targetGroup = scope == "group" ? who.Group : null;
        string? targetActor = scope == "actor" ? who.Id : null;
        RemoveTimedEffects(tag: tag, kind: kind, scope: scope, targetSide: targetSide, targetGroup: targetGroup, targetActorId: targetActor);
    }

    private string AddOrUpdateTimedEffect(
        string kind,
        string tag,
        string name,
        string scope,
        int? targetSide,
        int? targetGroup,
        string? targetActorId,
        string ownerId,
        decimal power,
        int rounds,
        int? tickAt,
        string tickPhase,
        decimal decayPerRound,
        string stackMode,
        string? sourceDefinitionId,
        string? tickOperationPath)
    {
        ActiveTimedEffect? existing = string.Equals(stackMode, "separate", StringComparison.OrdinalIgnoreCase)
            ? null
            : _timedEffects.FirstOrDefault(e =>
                string.Equals(e.Tag, tag, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Scope, scope, StringComparison.OrdinalIgnoreCase)
                && e.TargetSide == targetSide
                && e.TargetGroup == targetGroup
                && string.Equals(e.TargetActorId, targetActorId, StringComparison.Ordinal));

        if (existing is not null)
        {
            switch (stackMode.ToLowerInvariant())
            {
                case "max":
                    existing.Power = Math.Max(existing.Power, power);
                    existing.RemainingRounds = Math.Max(existing.RemainingRounds, rounds);
                    existing.Name = name;
                    Record(new CombatEffectFact("applied", existing.Name, $"{existing.Kind}:{existing.Tag}", DescribeEffectScope(existing), existing.Power, existing.RemainingRounds));
                    return existing.Id;
                case "add":
                    existing.Power += power;
                    existing.RemainingRounds = Math.Max(existing.RemainingRounds, rounds);
                    existing.Name = name;
                    Record(new CombatEffectFact("applied", existing.Name, $"{existing.Kind}:{existing.Tag}", DescribeEffectScope(existing), existing.Power, existing.RemainingRounds));
                    return existing.Id;
                default:
                    _timedEffects.Remove(existing);
                    break;
            }
        }

        // If a tick-scheduled effect is created on or after its pulse tick in the current round,
        // defer its first pulse to the next round so the timeline remains strictly monotonic (R12004-5).
        int initialLastTicked = 0;
        if (IsActionSlotsSchedule && _roundOpen && tickPhase == "tick" && tickAt is int ta)
        {
            bool tickAlreadyReached = ScheduleDescending ? ta >= _currentTick : ta <= _currentTick;
            if (tickAlreadyReached)
            {
                initialLastTicked = _round;
            }
        }

        string id = $"eff-{++_nextTimedEffectSequence}";
        ActiveTimedEffect created = new()
        {
            Id = id,
            Kind = kind,
            Tag = tag,
            Name = name,
            Scope = scope,
            TargetSide = targetSide,
            TargetGroup = targetGroup,
            TargetActorId = targetActorId,
            OwnerId = ownerId,
            Power = power,
            RemainingRounds = rounds,
            TickAt = tickAt,
            TickPhase = tickPhase,
            DecayPerRound = decayPerRound,
            SourceDefinitionId = sourceDefinitionId,
            TickOperationPath = tickOperationPath,
            PlacedRound = _round,
            LastTickedRound = initialLastTicked,
        };
        _timedEffects.Add(created);
        Record(new CombatEffectFact("applied", created.Name, $"{created.Kind}:{created.Tag}", DescribeEffectScope(created), created.Power, created.RemainingRounds));
        return id;
    }

    private void TickTimedEffects(string phase, int? tick, bool fallbackRoundEnd = false)
    {
        if (_timedEffects.Count == 0)
        {
            return;
        }

        List<ActiveTimedEffect> due = _timedEffects
            .Where(e =>
            {
                if (e.LastTickedRound >= _round)
                {
                    return false;
                }

                if (fallbackRoundEnd)
                {
                    // In action_slots mode, a tick-scheduled effect placed on this round after its
                    // tick already had LastTickedRound = _round; any remaining unticked effect falls back here.
                    return true;
                }

                if (!string.Equals(e.TickPhase, phase, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (phase == "tick")
                {
                    return e.TickAt == tick;
                }

                return true;
            })
            .ToList();

        foreach (ActiveTimedEffect effect in due)
        {
            if (!_timedEffects.Contains(effect))
            {
                continue;
            }

            List<Combatant> affected = Everyone
                .Where(member => !member.Defeated && !member.Escaped && TimedEffectAffects(effect, member))
                .ToList();
            List<string> allAffectedIds = affected.Select(m => m.Id).ToList();

            Record(
                new CombatEffectFact("ticked", effect.Name, $"{effect.Kind}:{effect.Tag}", DescribeEffectScope(effect), effect.Power, effect.RemainingRounds),
                targets: affected);

            RunTimedEffectPulseTargets(effect, phase, tick, fallbackRoundEnd, allAffectedIds, startIndex: 0);
            FinishTimedEffectPulse(effect, phase, tick, fallbackRoundEnd, allAffectedIds);
        }
    }

    private void RunTimedEffectPulseTargets(
        ActiveTimedEffect effect,
        string phase,
        int? tick,
        bool fallbackRoundEnd,
        List<string> allAffectedIds,
        int startIndex)
    {
        if (effect.SourceDefinitionId is not string defId || effect.TickOperationPath is not string opPath)
        {
            return;
        }

        Definition? ownerDef = _rules.Definitions.FirstOrDefault(d => d.QualifiedId == defId);
        if (ownerDef is null)
        {
            return;
        }

        JsonElement opsEl = JsonAtPath(ownerDef.Json, opPath);
        if (opsEl.ValueKind != JsonValueKind.Array || opsEl.GetArrayLength() == 0)
        {
            return;
        }

        Combatant? caster = Find(effect.OwnerId);
        int prevPower = _activeSpellPower;
        int prevMaxPower = _activeSpellMaxPower;
        int effectPowerInt = (int)Math.Max(1, decimal.Floor(effect.Power));
        _activeSpellPower = effectPowerInt;
        _activeSpellMaxPower = effectPowerInt;
        try
        {
            for (int i = startIndex; i < allAffectedIds.Count; i++)
            {
                Combatant? occupant = Find(allAffectedIds[i]);
                if (occupant is null || occupant.Defeated || occupant.Escaped)
                {
                    continue;
                }

                // Persist pulse continuation BEFORE running operations so a manual hit reaction
                // can suspend and later resume remaining recipients + effect_tick + duration decrement (R12004-4).
                _pendingEffectPulse = new CombatPendingEffectPulseState(
                    effect.Id,
                    phase,
                    tick,
                    fallbackRoundEnd,
                    [.. allAffectedIds],
                    NextTargetIndex: i + 1,
                    NeedsTickEvent: true,
                    NeedsDecrement: true,
                    ContinuationStage: phase);

                Combatant sourceActor = caster ?? occupant;
                RunOperations(
                    ownerDef,
                    opsEl,
                    opPath,
                    new Scope(sourceActor.Creature, occupant.Creature, SpellPower: effectPowerInt, SpellMaxPower: effectPowerInt),
                    sourceActor,
                    occupant,
                    sourceActor);
                CheckDefeated(occupant);
            }

            _pendingEffectPulse = null;
        }
        finally
        {
            _activeSpellPower = prevPower;
            _activeSpellMaxPower = prevMaxPower;
        }
    }

    private void FinishTimedEffectPulse(ActiveTimedEffect effect, string phase, int? tick, bool fallbackRoundEnd, List<string> allAffectedIds)
    {
        if (_hookContext is not null && _timedEffects.Contains(effect))
        {
            // Persist continuation BEFORE dispatching combat.effect_tick so if a script's resist_save
            // suspends on a manual hit reaction, remaining queued saves and duration decay resume cleanly (R12004-11).
            _pendingEffectPulse = new CombatPendingEffectPulseState(
                effect.Id,
                phase,
                tick,
                fallbackRoundEnd,
                [.. allAffectedIds],
                NextTargetIndex: allAffectedIds.Count,
                NeedsTickEvent: false,
                NeedsDecrement: true,
                ContinuationStage: phase);

            List<string> stillStanding = allAffectedIds
                .Select(Find)
                .Where(m => m is not null && !m.Defeated && !m.Escaped)
                .Select(m => m!.Id)
                .ToList();
            List<PlayFact> tickFacts = [];
            List<CombatQueuedScriptOp> effectOps = [];
            _rules.Domains.Raise(
                Sdk.RpgHooks.CombatEffectTick,
                HookContextWithDeferredOps(tickFacts, effectOps),
                new Sdk.CombatEffectTickRaised(
                    effect.Id,
                    effect.Kind,
                    effect.Tag,
                    effect.Name,
                    effect.Scope,
                    effect.TargetSide ?? -1,
                    effect.TargetGroup ?? -1,
                    effect.TargetActorId ?? string.Empty,
                    effect.OwnerId,
                    effect.Power,
                    effect.RemainingRounds,
                    _round,
                    tick ?? _currentTick,
                    stillStanding));

            PublishHookFacts(tickFacts);
            DrainHookQueuedCombatScriptOps(effectOps);
            _pendingEffectPulse = null;
        }

        ApplyTimedEffectDecayAndExpiry(effect);
    }

    private void ApplyTimedEffectDecayAndExpiry(ActiveTimedEffect effect)
    {
        effect.LastTickedRound = _round;
        if (!_timedEffects.Contains(effect))
        {
            return;
        }

        if (effect.DecayPerRound > 0m)
        {
            effect.Power = Math.Max(0m, effect.Power - effect.DecayPerRound);
        }

        effect.RemainingRounds--;
        if (effect.RemainingRounds <= 0 || (effect.DecayPerRound > 0m && effect.Power <= 0m))
        {
            _timedEffects.Remove(effect);
            Record(new CombatEffectFact("expired", effect.Name, $"{effect.Kind}:{effect.Tag}", DescribeEffectScope(effect), effect.Power, 0));
        }
    }

    /// <summary>Resumes a timed combat effect pulse after a manual reaction completes (R12004-4, R12004-11, R12004-18).</summary>
    private void ResumePendingEffectPulse()
    {
        CombatPendingEffectPulseState? pulse = _pendingEffectPulse;
        if (pulse is null)
        {
            return;
        }

        if (_queuedCombatScriptOps.Count > 0)
        {
            // Keep _pendingEffectPulse active while draining remaining queued ops in exact script order so another
            // manual reaction can suspend and resume again cleanly (R12004-11 & R12004-18).
            DrainQueuedCombatScriptOps();
        }

        _pendingEffectPulse = null;
        ActiveTimedEffect? effect = _timedEffects.FirstOrDefault(e => string.Equals(e.Id, pulse.EffectId, StringComparison.Ordinal));
        if (effect is not null)
        {
            if (pulse.NextTargetIndex < pulse.AllAffectedIds.Count)
            {
                RunTimedEffectPulseTargets(effect, pulse.Phase, pulse.Tick, pulse.FallbackRoundEnd, pulse.AllAffectedIds, pulse.NextTargetIndex);
            }

            if (pulse.NeedsTickEvent)
            {
                FinishTimedEffectPulse(effect, pulse.Phase, pulse.Tick, pulse.FallbackRoundEnd, pulse.AllAffectedIds);
            }
            else if (pulse.NeedsDecrement)
            {
                ApplyTimedEffectDecayAndExpiry(effect);
            }
        }

        // Complete any remaining due effects for the same phase/tick.
        TickTimedEffects(pulse.Phase, pulse.Tick, pulse.FallbackRoundEnd);

        if (pulse.ContinuationStage == "round_start" && !_roundOpen)
        {
            ContinueRoundStartAfterEffects();
            FinishBeginRoundSetup();
        }
        else if (pulse.ContinuationStage == "round_end" && _roundOpen)
        {
            if (!pulse.FallbackRoundEnd)
            {
                TickTimedEffects("round_end", null, fallbackRoundEnd: true);
            }

            FinishRoundAfterEffects();
        }
    }

    private static bool TimedEffectAffects(ActiveTimedEffect effect, Combatant member)
    {
        return effect.Scope switch
        {
            "battlefield" => true,
            "side" => effect.TargetSide == member.Side,
            "group" => effect.TargetSide == member.Side && effect.TargetGroup == member.Group,
            "actor" => string.Equals(effect.TargetActorId, member.Id, StringComparison.Ordinal),
            _ => false,
        };
    }

    private static string NormalizeEffectScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "battlefield" => "battlefield",
        "side" => "side",
        "group" => "group",
        "actor" => "actor",
        _ => "battlefield",
    };

    private static string NormalizeTickPhase(string? tickPhase, int? tickAt)
    {
        if (!string.IsNullOrWhiteSpace(tickPhase))
        {
            return tickPhase.Trim().ToLowerInvariant() switch
            {
                "round_start" => "round_start",
                "tick" => "tick",
                _ => "round_end",
            };
        }

        return tickAt is not null ? "tick" : "round_end";
    }

    private static string DescribeEffectScope(ActiveTimedEffect effect) => effect.Scope switch
    {
        "side" => $"side {effect.TargetSide}",
        "group" => $"side {effect.TargetSide} group {effect.TargetGroup}",
        "actor" => effect.TargetActorId ?? "actor",
        _ => "battlefield",
    };

    private void CaptureScheduleAndEffects(CombatContinuationState state)
    {
        state.CurrentTick = _currentTick;
        state.ActiveSlotId = _activeSlot?.Id;
        state.ActiveSlotHandledByOrder = _activeSlotHandledByOrder;
        state.NextSlotSequence = _nextSlotSequence;
        state.ScheduledSlots = ObserveScheduledSlots().ToList();
        state.CombatantOrders = ObserveCombatantOrders().ToList();
        state.NextTimedEffectSequence = _nextTimedEffectSequence;
        state.TimedEffects = ObserveTimedEffects().ToList();
        state.PendingEffectPulse = _pendingEffectPulse;
        state.PendingScriptOps = [.. _queuedCombatScriptOps];
        state.PendingRoundStartSchedule = _pendingRoundStartSchedule;
        state.LastTickEventRound = _lastTickEventRound;
        state.LastTickEventTick = _lastTickEventTick;
    }

    private void RestoreScheduleAndEffects(CombatContinuationState state)
    {
        _currentTick = state.CurrentTick;
        _nextSlotSequence = state.NextSlotSequence;
        _scheduledSlots.Clear();
        foreach (CombatScheduleSlotState slot in state.ScheduledSlots)
        {
            _scheduledSlots.Add(new ScheduledSlot
            {
                Id = slot.Id,
                ActorId = slot.ActorId,
                Tick = slot.Tick,
                SlotIndex = slot.SlotIndex,
                Order = slot.Order,
                ActionId = slot.ActionId,
                TargetIds = slot.TargetIds is null ? null : [.. slot.TargetIds],
                Tag = slot.Tag,
                Priority = slot.Priority,
                Executed = slot.Executed,
            });
        }

        _activeSlot = string.IsNullOrWhiteSpace(state.ActiveSlotId)
            ? null
            : _scheduledSlots.FirstOrDefault(s => string.Equals(s.Id, state.ActiveSlotId, StringComparison.Ordinal));
        _activeSlotHandledByOrder = state.ActiveSlotHandledByOrder;

        _combatantOrders.Clear();
        foreach (CombatOrderState order in state.CombatantOrders)
        {
            _combatantOrders[order.ActorId] = new MutableCombatOrder
            {
                ActorId = order.ActorId,
                Order = order.Order,
                Stance = order.Stance,
                ActionId = order.ActionId,
                TargetIds = order.TargetIds is null ? null : [.. order.TargetIds],
            };
        }

        _nextTimedEffectSequence = state.NextTimedEffectSequence;
        _timedEffects.Clear();
        foreach (CombatTimedEffectState eff in state.TimedEffects)
        {
            _timedEffects.Add(new ActiveTimedEffect
            {
                Id = eff.Id,
                Kind = eff.Kind,
                Tag = eff.Tag,
                Name = eff.Name,
                Scope = eff.Scope,
                TargetSide = eff.TargetSide,
                TargetGroup = eff.TargetGroup,
                TargetActorId = eff.TargetActorId,
                OwnerId = eff.OwnerId,
                Power = eff.Power,
                RemainingRounds = eff.RemainingRounds,
                TickAt = eff.TickAt,
                TickPhase = eff.TickPhase,
                DecayPerRound = eff.DecayPerRound,
                SourceDefinitionId = eff.SourceDefinitionId,
                TickOperationPath = eff.TickOperationPath,
                PlacedRound = eff.PlacedRound,
                LastTickedRound = eff.LastTickedRound,
            });
        }

        _pendingEffectPulse = state.PendingEffectPulse;
        _queuedCombatScriptOps.Clear();
        _queuedCombatScriptOps.AddRange(state.PendingScriptOps);
        _pendingRoundStartSchedule = state.PendingRoundStartSchedule;
        _lastTickEventRound = state.LastTickEventRound;
        _lastTickEventTick = state.LastTickEventTick;
    }
}
