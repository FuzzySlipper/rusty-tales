using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>What an action still has to do to the target it is on, in order.</summary>
public enum CombatActionStage
{
    /// <summary>The target may react to being targeted.</summary>
    Targeted,

    /// <summary>The action's check.</summary>
    Check,

    /// <summary>Where it hit, then the check's outcomes.</summary>
    Outcomes,

    /// <summary>The hit location's own check.</summary>
    LocationCheck,

    /// <summary>The outcomes of the hit location's check.</summary>
    LocationOutcomes,

    /// <summary>The operations for the location it hit.</summary>
    LocationBranch,

    /// <summary>The operations that always run.</summary>
    Always,

    /// <summary>Nothing: the next target, portion or swing.</summary>
    Done,
}

/// <summary>What one use of an action repeats over.</summary>
public enum CombatActionRepeat
{
    /// <summary>Each of its targets once.</summary>
    Targets,

    /// <summary>Its portions, each on a target chosen or picked when it is dealt.</summary>
    Portions,

    /// <summary>Its swings, all at one target.</summary>
    Swings,
}

/// <summary>
/// Resolving an action, start to finish. How far it has got is kept in one
/// <see cref="ActionProgress"/>, moved on before anything that can wait for a
/// player, so an action a reaction or a post-roll choice interrupted carries on
/// through the same code as one nothing interrupted.
/// </summary>
public sealed partial class CombatRunner
{
    /// <summary>The action being resolved now. While a reaction resolves, the action it interrupted is in its frame.</summary>
    private ActionProgress? _action;

    /// <summary>What the reactions resolving now interrupted, outermost first: none on a turn, one in a reaction, two in a counter-reaction.</summary>
    private readonly List<InterruptFrame> _interrupted = [];

    private sealed class ActionProgress
    {
        public required Combatant Actor { get; init; }

        public required UseOption Use { get; init; }

        public required CombatActionRepeat Repeat { get; init; }

        /// <summary>The targets of a <see cref="CombatActionRepeat.Targets"/> action, the target of its swings, or the targets chosen for its first portions.</summary>
        public required IReadOnlyList<Combatant> Targets { get; init; }

        /// <summary>How many targets, portions or swings there are.</summary>
        public required int Count { get; init; }

        /// <summary>How many of them have been started.</summary>
        public int Started { get; set; }

        /// <summary>The target of the one being resolved.</summary>
        public required Combatant Target { get; set; }

        public CombatActionStage Stage { get; set; } = CombatActionStage.Done;

        public CheckResult? Check { get; set; }

        public HitLocationResult? Hit { get; set; }

        public CheckResult? LocationCheck { get; set; }

        /// <summary>The path a player chose for its move operation, until that operation takes it.</summary>
        public IReadOnlyList<Cell>? Path { get; set; }

        /// <summary>How many operation lists were already running when it began.</summary>
        public required int FrameStart { get; init; }

        public Definition? Spell { get; init; }

        public int SpellPower { get; init; } = 1;

        public int SpellMaxPower { get; init; } = 1;

        public Definition? ItemDefinition { get; init; }

        public Definition? ResolvedSpell { get; init; }

        public bool IsItemUse { get; init; }

        public bool IsReaction { get; init; }

        public int Hits { get; set; }

        public int Misses { get; set; }

        public string? LastOutcome { get; set; }

        public decimal TotalDamageDealt { get; set; }

        public bool Interrupted { get; set; }

        public bool AnyBlowCompleted { get; set; }

        /// <summary>Per-use snapshotted values from <c>shared_parameters</c> and <c>shared</c>, read as <c>use.&lt;name&gt;</c> across every target.</summary>
        public IReadOnlyDictionary<string, decimal>? SharedUseValues { get; init; }

        public List<string> ResolvedTargets { get; } = [];

        public List<string> DefeatedTargets { get; } = [];

        /// <summary>Whether its target is an enemy, which may react and whose reaction may fell it.</summary>
        public bool AgainstEnemy => Target != Actor && Target.Side != Actor.Side;
    }

    /// <summary>Damage on its way to a creature: what a hit reaction answers and may reduce.</summary>
    private sealed class PendingDamage
    {
        public required Definition Owner { get; init; }

        public required string Path { get; init; }

        public required Combatant Target { get; init; }

        public required Combatant Source { get; init; }

        public required Definition Track { get; init; }

        public string? DamageType { get; init; }

        public required decimal Amount { get; set; }

        /// <summary>How many dice had been rolled before the damage was.</summary>
        public required int RollsBefore { get; init; }

        /// <summary>The dice rolled for it before a save, which the restored roller doesn't have.</summary>
        public IReadOnlyList<DiceRoll> SavedRolls { get; init; } = [];

        public IReadOnlyList<DiceRoll> Rolls(DiceRoller dice) => [.. SavedRolls, .. dice.Rolls.Skip(RollsBefore)];
    }

    /// <summary>What a reaction interrupts, and all that is needed to carry on with it afterwards.</summary>
    private sealed class InterruptFrame
    {
        public required string Trigger { get; init; }

        public required Combatant Reactor { get; init; }

        public required Combatant Source { get; init; }

        /// <summary>The damage a hit reaction answers.</summary>
        public PendingDamage? Damage { get; init; }

        public ActionProgress? Action { get; init; }

        public MovementProgress? Movement { get; init; }

        /// <summary>How many operation lists were running.</summary>
        public required int FrameStart { get; init; }

        /// <summary>The reactions offered, while the reactor's player chooses.</summary>
        public IReadOnlyList<ReactionCandidate> Candidates { get; init; } = [];
    }

    /// <summary>Puts back the spell power in use before it when disposed.</summary>
    private readonly struct SpellInUse(CombatRunner runner, Definition? spell, int power, int maxPower) : IDisposable
    {
        public void Dispose()
        {
            runner._activeSpell = spell;
            runner._activeSpellPower = power;
            runner._activeSpellMaxPower = maxPower;
        }
    }

    /// <summary>Makes a spell and its power what expressions read, until the result is disposed.</summary>
    private SpellInUse UseSpell(Definition? spell, int power, int maxPower)
    {
        SpellInUse previous = new(this, _activeSpell, _activeSpellPower, _activeSpellMaxPower);
        _activeSpell = spell;
        _activeSpellPower = power;
        _activeSpellMaxPower = maxPower;
        return previous;
    }

    /// <summary>
    /// Starts an action's targets, portions (missiles, shared damage) or
    /// swings, once it is paid for, and resolves them.
    /// </summary>
    private void ResolveAction(
        Combatant actor,
        UseOption use,
        IReadOnlyList<Combatant> targets,
        IReadOnlyList<Combatant>? selectedTargets,
        int? committedPortions,
        IReadOnlyList<Cell>? path,
        Definition? itemDefinition = null,
        Definition? resolvedSpell = null,
        bool isItemUse = false,
        bool isReaction = false)
    {
        CombatActionRepeat repeat = CombatActionRepeat.Targets;
        int count = targets.Count;
        int rollsBefore = _dice.Rolls.Count;
        Combatant? first = targets.Count > 0 ? targets[0] : null;
        ItemProperties.AmmoSpec? ammoSpec = ItemProperties.ResolveAmmoSpec(_rules, use.Item ?? use.FromItemDef ?? use.ItemCopy?.Item, use.Action);
        int? ammoMaxShots = ammoSpec is not null
            ? (actor.AmmoRemaining(_rules, use, out _) ?? 0) / Math.Max(1, ammoSpec.PerShot)
            : null;
        if (use.Action.Json.TryGetProperty("portions", out _))
        {
            repeat = CombatActionRepeat.Portions;
            count = committedPortions ?? PreviewPortionCount(actor, use) ?? 0;
            if (ammoMaxShots is int cap)
            {
                count = Math.Min(count, cap);
            }

            targets = selectedTargets ?? (first is { Defeated: false } ? [first] : []);
        }
        else if (use.Action.Json.TryGetProperty("swings", out _) || ammoSpec?.ShotsPath is not null)
        {
            if (first is null)
            {
                RaiseCombatActionResolved(
                    actor,
                    use,
                    itemDefinition,
                    resolvedSpell,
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
                return;
            }

            repeat = CombatActionRepeat.Swings;
            targets = [first];
            Scope swingScope = new(actor.Creature, first.Creature, use.Parameters, Item: use.ItemCopy);
            decimal rawCount = use.Action.Json.TryGetProperty("swings", out _)
                ? Number(use.Action, "$.swings", swingScope)
                : Number(ammoSpec!.ShotsOwner!, ammoSpec.ShotsPath!, swingScope);
            count = (int)Math.Clamp(decimal.Floor(rawCount), 0, int.MaxValue);
            if (ammoMaxShots is int cap)
            {
                count = Math.Min(count, cap);
            }
        }

        IReadOnlyDictionary<string, decimal>? sharedUseValues = count > 0
            ? SnapshotSharedUseValues(actor, use, resolvedSpell)
            : null;

        ResolveBlows(
            new ActionProgress
            {
                Actor = actor,
                Use = use,
                Repeat = repeat,
                Targets = targets,
                Count = count,
                Target = first ?? actor,
                Path = path,
                FrameStart = _operationFrames.Count,
                Spell = _activeSpell,
                SpellPower = _activeSpellPower,
                SpellMaxPower = _activeSpellMaxPower,
                ItemDefinition = itemDefinition,
                ResolvedSpell = resolvedSpell,
                IsItemUse = isItemUse,
                IsReaction = isReaction,
                SharedUseValues = sharedUseValues,
            },
            rollsBefore);
    }

    /// <summary>
    /// Evaluates an action's <c>shared_parameters</c> and <c>shared</c> expressions once per committed use
    /// before per-target resolution so every target reads the same rolled base values via <c>use.&lt;name&gt;</c>.
    /// </summary>
    private IReadOnlyDictionary<string, decimal>? SnapshotSharedUseValues(Combatant actor, UseOption use, Definition? resolvedSpell)
    {
        bool hasSharedParams = use.Action.Json.TryGetProperty("shared_parameters", out JsonElement sharedParamsEl)
            && sharedParamsEl.ValueKind == JsonValueKind.Array
            && sharedParamsEl.GetArrayLength() > 0;
        bool hasSharedExprs = use.Action.Json.TryGetProperty("shared", out JsonElement sharedEl)
            && sharedEl.ValueKind == JsonValueKind.Object
            && sharedEl.EnumerateObject().Any();
        if (!hasSharedParams && !hasSharedExprs)
        {
            return null;
        }

        Definition? spell = _activeSpell ?? resolvedSpell ?? use.Spell ?? use.DeviceSpell;
        Dictionary<string, decimal> values = new(StringComparer.Ordinal);
        if (hasSharedParams)
        {
            Scope paramScope = new(
                actor.Creature,
                null,
                Use: null,
                Item: use.ItemCopy,
                Spell: spell,
                SpellPower: _activeSpellPower,
                SpellMaxPower: _activeSpellMaxPower);
            foreach (JsonElement entry in sharedParamsEl.EnumerateArray())
            {
                string name = entry.GetString()!;
                if (use.Parameters.TryGetValue(name, out CompiledExpression? expr))
                {
                    values[name] = Located(use.Action, "$.shared_parameters", () => _evaluator.Evaluate(expr, paramScope)).Number;
                }
            }
        }

        if (hasSharedExprs)
        {
            foreach (JsonProperty prop in sharedEl.EnumerateObject())
            {
                Scope sharedScope = new(
                    actor.Creature,
                    null,
                    Use: use.Parameters,
                    Item: use.ItemCopy,
                    Spell: spell,
                    SpellPower: _activeSpellPower,
                    SpellMaxPower: _activeSpellMaxPower,
                    UseValues: values);
                values[prop.Name] = Number(use.Action, $"$.shared.{prop.Name}", sharedScope);
            }
        }

        return values;
    }

    /// <summary>Carries on with an interrupted action: the operations it was in, the rest of its stages, then the rest of its targets, portions or swings.</summary>
    private void ResumeAction(ActionProgress action)
    {
        using SpellInUse spell = UseSpell(action.Spell, action.SpellPower, action.SpellMaxPower);
        _action = action;
        ResumeOperationFrames(action.FrameStart);
        if (ResolveBlow(action))
        {
            ResolveBlows(action);
        }
        else
        {
            _action = null;
            RaiseCombatActionResolved(action);
        }
    }

    private void ResolveBlows(ActionProgress action, int? portionRollsBefore = null)
    {
        _action = action;
        try
        {
            while (StartNextBlow(action, portionRollsBefore) && ResolveBlow(action))
            {
                portionRollsBefore = null;
            }
        }
        finally
        {
            if (!_suspending)
            {
                _action = null;
                RaiseCombatActionResolved(action);
            }
        }
    }

    private void RaiseCombatActionResolved(ActionProgress action)
    {
        bool hadChecks = action.Hits + action.Misses > 0;
        bool hit = action.Hits > 0 || action.TotalDamageDealt > 0m;
        bool abortedBeforeAnyBlow = action.Interrupted && !action.AnyBlowCompleted && !hadChecks && action.TotalDamageDealt == 0m;
        bool succeeded = abortedBeforeAnyBlow ? false : (hadChecks ? action.Hits > 0 : true);
        string outcome = abortedBeforeAnyBlow
            ? "interrupted"
            : (action.LastOutcome ?? (hadChecks ? (action.Hits > 0 ? "success" : "failure") : "resolved"));
        IReadOnlyList<string> targetIds = action.ResolvedTargets.Count > 0
            ? action.ResolvedTargets
            : action.Targets.Select(t => t.Id).Distinct(StringComparer.Ordinal).ToList();
        Definition? itemDef = action.ItemDefinition
            ?? action.Use.Item
            ?? action.Use.ItemCopy?.Item;
        Definition? spellDef = action.ResolvedSpell ?? action.Use.Spell ?? action.Use.DeviceSpell;
        RaiseCombatActionResolved(
            action.Actor,
            action.Use,
            itemDef,
            spellDef,
            action.IsItemUse,
            action.IsReaction,
            targetIds,
            succeeded,
            hit,
            outcome,
            action.TotalDamageDealt,
            action.Hits,
            action.Misses,
            action.DefeatedTargets);
    }

    private void RaiseCombatActionResolved(
        Combatant actor,
        UseOption use,
        Definition? itemDef,
        Definition? spellDef,
        bool isItemUse,
        bool isReaction,
        IReadOnlyList<string> targets,
        bool succeeded,
        bool hit,
        string outcome,
        decimal damageDealt,
        int hits,
        int misses,
        IReadOnlyList<string> defeatedTargets)
    {
        if (_hookContext is null || !_rules.Domains.HasEventListeners(Sdk.RpgHooks.CombatActionResolved, _rules.Scripts))
        {
            return;
        }

        _combatantOrders.TryGetValue(actor.Id, out CombatOrderState? orderState);
        string currentOrder = !string.IsNullOrEmpty(ActiveSlot?.Order) ? ActiveSlot.Order : (orderState?.Order ?? string.Empty);
        string currentStance = orderState?.Stance ?? string.Empty;

        List<Kernel.Facts.PlayFact> eventFacts = [];
        List<CombatQueuedScriptOp> eventOps = [];
        _rules.Domains.Raise(
            Sdk.RpgHooks.CombatActionResolved,
            HookContextWithDeferredOps(eventFacts, eventOps),
            new Sdk.CombatActionResolvedRaised(
                _round,
                _currentTick,
                ActiveSlot?.Id ?? string.Empty,
                ActiveSlot?.SlotIndex ?? -1,
                actor.Id,
                actor.DisplayName,
                actor.Side,
                use.Action.QualifiedId,
                use.Name,
                itemDef?.QualifiedId ?? string.Empty,
                spellDef?.QualifiedId ?? string.Empty,
                isItemUse,
                isReaction,
                targets,
                succeeded,
                hit,
                outcome,
                damageDealt,
                hits,
                misses,
                defeatedTargets,
                currentOrder,
                currentStance));
        PublishHookFacts(eventFacts);
        DrainHookQueuedCombatScriptOps(eventOps);
    }

    /// <summary>
    /// Moves an action on to its next target, portion or swing, or returns
    /// false when there is none. A portion goes to the target chosen for it,
    /// or to the one the action would choose now, so what a felled target
    /// would have taken passes to the next. Swings stop when their target
    /// falls. Every blow starts here, so one cast through the boards is cast
    /// against the board as it stands now: it lands on whoever is in the way.
    /// </summary>
    private bool StartNextBlow(ActionProgress action, int? portionRollsBefore)
    {
        Combatant? target = action.Repeat switch
        {
            CombatActionRepeat.Portions => NextPortion(action, portionRollsBefore),
            CombatActionRepeat.Swings => NextSwing(action),
            _ => NextTarget(action),
        };
        if (target is null)
        {
            return false;
        }

        if (ItemProperties.ResolveAmmoSpec(_rules, action.Use.Item ?? action.Use.FromItemDef ?? action.Use.ItemCopy?.Item, action.Use.Action) is ItemProperties.AmmoSpec blowAmmo)
        {
            if (!action.Actor.CanUseAmmo(_rules, action.Use))
            {
                return false;
            }

            ConsumeAmmo(action.Actor, action.Use, blowAmmo, target);
        }

        if (Casts(action.Use.Action) && target.Side != action.Actor.Side && LandsOn(action.Actor, target) is Combatant struck && struck != target)
        {
            Record(new BlowLandsFact(action.Actor.DisplayName, action.Use.Name, target.DisplayName, struck.DisplayName), subject: action.Actor, targets: [struck]);
            target = struck;
        }

        action.Target = target;
        if (!action.ResolvedTargets.Contains(target.Id))
        {
            action.ResolvedTargets.Add(target.Id);
        }

        action.Stage = CombatActionStage.Targeted;
        action.Check = null;
        action.Hit = null;
        action.LocationCheck = null;
        return true;
    }

    private static bool CanStillTarget(ActionProgress action, Combatant target) =>
        !target.Defeated || target == action.Actor || TargetKind(action.Use.Action) == "fallen_ally";

    private static Combatant? NextTarget(ActionProgress action)
    {
        while (action.Started < action.Count)
        {
            Combatant target = action.Targets[action.Started++];
            if (CanStillTarget(action, target))
            {
                return target;
            }
        }

        return null;
    }

    private Combatant? NextPortion(ActionProgress action, int? rollsBefore)
    {
        if (action.Started >= action.Count)
        {
            return null;
        }

        int portion = ++action.Started;
        Combatant? target = portion <= action.Targets.Count
            ? action.Targets[portion - 1]
            : Targets(action.Actor, action.Use).FirstOrDefault();

        // A single portion is just the action; only several say where each goes.
        if (target is not null && action.Count > 1)
        {
            Record(new PortionFact(action.Use.Name, portion, action.Count, target.DisplayName), rollsBefore, action.Actor, [target]);
        }

        return target;
    }

    private Combatant? NextSwing(ActionProgress action)
    {
        if (action.Started >= action.Count)
        {
            return null;
        }

        int swing = ++action.Started;
        Combatant target = action.Targets[0];
        if (!CanStillTarget(action, target))
        {
            Record(
                new SwingStoppedFact(action.Actor.DisplayName, action.Use.Name, swing, action.Count, target.DisplayName, "target defeated"),
                subject: action.Actor,
                targets: [target]);
            return null;
        }

        if (action.Count > 1)
        {
            Record(new SwingFact(action.Actor.DisplayName, action.Use.Name, swing, action.Count, target.DisplayName), subject: action.Actor, targets: [target]);
        }

        return target;
    }

    /// <summary>
    /// Resolves an action against its current target from the stage it is at.
    /// Each stage names the next one before it does anything that can wait for
    /// a player. Returns false if the actor fell to a reaction before acting.
    /// </summary>
    private bool ResolveBlow(ActionProgress blow)
    {
        Definition action = blow.Use.Action;
        Combatant actor = blow.Actor;
        Combatant target = blow.Target;
        if (blow.Stage == CombatActionStage.Targeted)
        {
            blow.Stage = CombatActionStage.Check;
            if (blow.AgainstEnemy)
            {
                React("targeted", target, actor);
            }
        }

        Scope scope = new(actor.Creature, target.Creature, blow.Use.Parameters, Item: blow.Use.ItemCopy, Hit: blow.Hit, UseValues: blow.SharedUseValues);
        if (blow.Stage == CombatActionStage.Check)
        {
            if (blow.AgainstEnemy && actor.Defeated)
            {
                blow.Interrupted = true;
                return false;
            }

            blow.Stage = CombatActionStage.Outcomes;
            if (action.Json.TryGetProperty("check", out _))
            {
                blow.Check = MakeCheck(
                    _rules.Reference(action, "$.check"),
                    actor,
                    target,
                    OptionalNumber(action, action.Json, "check_bonus", "$", scope),
                    targetExtra: OptionalNumber(action, action.Json, "check_target_bonus", "$", scope));
            }
        }

        if (blow.Stage == CombatActionStage.Outcomes)
        {
            blow.Stage = CombatActionStage.LocationCheck;
            if (blow.Check is CheckResult primaryCheck)
            {
                if (primaryCheck.Success)
                {
                    blow.Hits++;
                }
                else
                {
                    blow.Misses++;
                }

                blow.LastOutcome = primaryCheck.Tier;
            }

            blow.Hit = TryRollHitLocation(action, actor, target, blow.Check);
            scope = scope with { Hit = blow.Hit };
            if (blow.Check is CheckResult check)
            {
                RunOutcomes(action, action.Json, "$", check.Tier, scope with { Check = check }, actor, target);
            }
        }

        if (blow.Stage == CombatActionStage.LocationCheck)
        {
            blow.Stage = CombatActionStage.LocationOutcomes;
            if (blow.Hit is not null
                && action.Json.TryGetProperty("hit_location", out JsonElement location)
                && location.TryGetProperty("check", out _))
            {
                blow.LocationCheck = MakeCheck(
                    _rules.Reference(action, "$.hit_location.check"),
                    actor,
                    target,
                    OptionalNumber(action, location, "check_bonus", "$.hit_location", scope),
                    targetExtra: OptionalNumber(action, location, "check_target_bonus", "$.hit_location", scope),
                    hit: blow.Hit);
            }
        }

        if (blow.Stage == CombatActionStage.LocationOutcomes)
        {
            blow.Stage = CombatActionStage.LocationBranch;
            if (blow.LocationCheck is CheckResult check)
            {
                RunOutcomes(action, action.Json.GetProperty("hit_location"), "$.hit_location", check.Tier, scope with { Check = check, Outer = blow.Check }, actor, target);
            }
        }

        if (blow.Stage == CombatActionStage.LocationBranch)
        {
            blow.Stage = CombatActionStage.Always;
            RunLocationBranch(blow, scope);
        }

        if (blow.Stage == CombatActionStage.Always)
        {
            blow.Stage = CombatActionStage.Done;
            if (action.Json.TryGetProperty("always", out JsonElement always))
            {
                RunOperations(action, always, "$.always", scope, actor, target);
            }
        }

        blow.AnyBlowCompleted = true;
        return true;
    }

    private decimal OptionalNumber(Definition owner, JsonElement at, string property, string path, Scope scope) =>
        at.TryGetProperty(property, out _) ? Number(owner, $"{path}.{property}", scope) : 0;

    private void RunOutcomes(Definition owner, JsonElement at, string path, string tier, Scope scope, Combatant actor, Combatant? target, Combatant? source = null)
    {
        if (at.TryGetProperty("outcomes", out JsonElement outcomes) && outcomes.TryGetProperty(tier, out JsonElement operations))
        {
            RunOperations(owner, operations, $"{path}.outcomes.{tier}", scope, actor, target, source);
        }
    }

    /// <summary>Runs the operations for the location hit, if the blow got through: by the location's own check, or without one by the action's.</summary>
    private void RunLocationBranch(ActionProgress blow, Scope scope)
    {
        Definition action = blow.Use.Action;
        bool through = blow.LocationCheck?.Success
            ?? (blow.Hit is not null || !action.Json.TryGetProperty("check", out _) || blow.Check?.Success == true);
        if (!through || !action.Json.TryGetProperty("location_outcomes", out JsonElement branches))
        {
            return;
        }

        string branch = blow.Hit is HitLocationResult hit && branches.TryGetProperty(hit.Id, out _) ? hit.Id : "default";
        if (branches.TryGetProperty(branch, out JsonElement operations))
        {
            Scope branchScope = blow.LocationCheck is CheckResult check
                ? scope with { Check = check, Outer = blow.Check }
                : scope with { Check = blow.Check };
            RunOperations(action, operations, $"$.location_outcomes.{branch}", branchScope, blow.Actor, blow.Target);
        }
    }

    private HitLocationResult? TryRollHitLocation(Definition action, Combatant actor, Combatant target, CheckResult? primaryResult)
    {
        if (!_combat.Json.TryGetProperty("hit_locations", out JsonElement combatHl))
        {
            return null;
        }

        bool hasHlBlock = action.Json.TryGetProperty("hit_location", out JsonElement hlEl);
        bool hasLocOutcomes = action.Json.TryGetProperty("location_outcomes", out _);
        if (!hasHlBlock && !hasLocOutcomes)
        {
            return null;
        }

        if (hasHlBlock && hlEl.TryGetProperty("enabled", out JsonElement enabledEl) && !enabledEl.GetBoolean())
        {
            return null;
        }

        if (primaryResult is not null)
        {
            if (hasHlBlock && hlEl.TryGetProperty("when", out JsonElement whenEl))
            {
                bool matched = false;
                foreach (JsonElement t in whenEl.EnumerateArray())
                {
                    if (string.Equals(t.GetString(), primaryResult.Tier, StringComparison.Ordinal))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    return null;
                }
            }
            else if (!primaryResult.Success)
            {
                return null;
            }
        }

        JsonElement locs = combatHl.GetProperty("locations");
        Scope weightScope = new(actor.Creature, target.Creature);
        List<(string Id, string Name, int Weight)> weighted = [];
        int totalWeight = 0;
        for (int i = 0; i < locs.GetArrayLength(); i++)
        {
            JsonElement loc = locs[i];
            int weight = (int)Math.Max(0, decimal.Floor(Number(_combat, $"$.hit_locations.locations[{i}].weight", weightScope)));
            if (weight <= 0)
            {
                continue;
            }

            weighted.Add((loc.GetProperty("id").GetString()!, loc.GetProperty("name").GetString()!, weight));
            totalWeight += weight;
        }

        if (totalWeight <= 0)
        {
            return null;
        }

        int before = _dice.Rolls.Count;
        int roll = (int)_dice.Roll(1, totalWeight);
        int cursor = 0;
        (string Id, string Name, int Weight) chosen = weighted[^1];
        foreach ((string Id, string Name, int Weight) entry in weighted)
        {
            cursor += entry.Weight;
            if (roll <= cursor)
            {
                chosen = entry;
                break;
            }
        }

        decimal defense = _evaluator.LocationDefense(target.Creature, _combat, chosen.Id);
        HitLocationResult result = new(chosen.Id, chosen.Name, defense);
        Record(new HitLocationFact(actor.DisplayName, target.DisplayName, chosen.Id, chosen.Name, defense), before, actor, [target]);
        return result;
    }

    /// <summary>
    /// Lets <paramref name="reactor"/> react to <paramref name="source"/>: the
    /// first of its reactions to the trigger that it can afford, that
    /// <paramref name="fits"/> and whose "when" holds, or the one its player
    /// chooses. A creature out of the fight, or one a condition stops acting,
    /// doesn't react. During a reaction only counter-reactions can be taken,
    /// and nothing reacts to a counter-reaction. A hit reaction may lower
    /// <paramref name="damage"/>.
    /// </summary>
    private void React(
        string trigger,
        Combatant reactor,
        Combatant source,
        Func<Definition, bool>? fits = null,
        PendingDamage? damage = null)
    {
        if (_interrupted.Count > 1 || IsFalling(reactor) || reactor == source || HasPreventingCondition(reactor))
        {
            return;
        }

        List<(Definition Reaction, UseOption Use)> legal = reactor.Reactions
            .Where(entry => ReactionFits(trigger, reactor, source, entry.Reaction, fits))
            .ToList();
        if (legal.Count == 0)
        {
            return;
        }

        InterruptFrame frame = new()
        {
            Trigger = trigger,
            Reactor = reactor,
            Source = source,
            Damage = damage,
            Action = _action,
            Movement = _movement,
            FrameStart = _operationFrames.Count,
            Candidates = legal.Select(entry => ReactionChoice(reactor, entry.Reaction, entry.Use)).ToList(),
        };
        if (reactor.Controller == CombatControlMode.Manual)
        {
            SuspendReaction(frame);
        }

        TakeReaction(frame, legal[0].Reaction, legal[0].Use);
    }

    private bool ReactionFits(string trigger, Combatant reactor, Combatant source, Definition reaction, Func<Definition, bool>? fits)
    {
        return reaction.Json.GetProperty("trigger").GetString() == trigger
            && (_interrupted.Count == 0 || DefinitionFlag(reaction, "counter"))
            && Affordable(reactor, reaction)
            && (fits is null || fits(reaction))
            && (!reaction.Json.TryGetProperty("when", out _) || Evaluate(reaction, "$.when", new Scope(reactor.Creature, source.Creature)).Boolean);
    }

    private static bool DefinitionFlag(Definition definition, string property) =>
        definition.Json.TryGetProperty(property, out JsonElement flag) && flag.GetBoolean();

    /// <summary>Resolves one reaction, with what it interrupts set aside until it is done.</summary>
    private void TakeReaction(InterruptFrame frame, Definition reaction, UseOption use)
    {
        using SpellInUse spell = UseSpell(null, 1, 1);
        _interrupted.Add(frame);
        _action = null;
        _movement = null;
        try
        {
            Record(new ReactionFact(frame.Reactor.DisplayName, reaction.Name, frame.Source.DisplayName), subject: frame.Reactor, targets: [frame.Source]);
            List<Combatant> targets = [TargetKind(use.Action) == "self" ? frame.Reactor : frame.Source];
            if (!HasTargetCap(use.Action))
            {
                Spend(frame.Reactor, reaction);
                Act(frame.Reactor, use, targets);
                return;
            }

            int rollsBefore = _dice.Rolls.Count;
            if (PayAndCommitTargets(frame.Reactor, use, reaction, null, null, targets.Count, out int? cap, out decimal? targetBudget, isReaction: true))
            {
                Act(frame.Reactor, use, targets, committedMaxTargets: cap, committedTargetBudget: targetBudget, rollsBefore: rollsBefore, alreadyPaid: true);
            }
        }
        finally
        {
            if (!_suspending)
            {
                _interrupted.RemoveAt(_interrupted.Count - 1);
                _action = frame.Action;
                _movement = frame.Movement;
            }
        }
    }

    /// <summary>
    /// Deals damage to a creature: its damage type's adjustment, an enemy's
    /// hit reaction, shields, then the reactions to what got through. Every
    /// source of combat damage comes through here.
    /// </summary>
    private void DealDamage(
        Definition owner,
        string path,
        Scope scope,
        Combatant target,
        Combatant source,
        Definition track,
        string? damageType,
        decimal amount,
        int rollsBefore)
    {
        if (amount > 0m)
        {
            Evaluator.OutgoingDamageAdjustment outgoing = Located(
                owner,
                path,
                () => _evaluator.AdjustOutgoingDamage(source.Creature, target.Creature, damageType, amount, scope.Item));
            if (outgoing.Contributions.Count > 0)
            {
                amount = outgoing.AdjustedAmount;
                foreach (Evaluator.OutgoingDamageContribution contribution in outgoing.Contributions)
                {
                    string sourceLabel = contribution.ItemCopy?.DisplayName ?? contribution.Source.Name;
                    Record(
                        new DamageModifierFact(
                            source.DisplayName,
                            target.DisplayName,
                            sourceLabel,
                            damageType,
                            outgoing.BaseAmount,
                            outgoing.AdjustedAmount,
                            contribution.FlatDelta,
                            contribution.Multiplier,
                            contribution.Source),
                        subject: source,
                        targets: [target]);
                }
            }
        }

        if (damageType is not null && amount > 0m)
        {
            amount = Located(owner, path, () => _evaluator.AdjustDamage(target.Creature, source.Creature, damageType, amount));
        }

        PendingDamage damage = new()
        {
            Owner = owner,
            Path = path,
            Target = target,
            Source = source,
            Track = track,
            DamageType = damageType,
            Amount = amount,
            RollsBefore = rollsBefore,
        };
        if (amount > 0m && target.Side != source.Side)
        {
            bool physical = ConditionMark(scope, "physical");
            bool attack = ConditionMark(scope, "attack");
            React(
                "hit",
                target,
                source,
                reaction => (physical || !DefinitionFlag(reaction, "physical")) && (attack || !DefinitionFlag(reaction, "attack")),
                damage);
        }

        LandDamage(damage);
    }

    private static bool ConditionMark(Scope scope, string name) =>
        scope.ConditionValues?.TryGetValue(name, out decimal marked) == true && marked > 0;

    private void LandDamage(PendingDamage damage)
    {
        Combatant target = damage.Target;
        TrackOperations.TrackDamageResult result = Located(
            damage.Owner,
            damage.Path,
            () => TrackOperations.DamageWithAbsorption(_rules, _evaluator, target.Creature, damage.Track, damage.Amount, damage.DamageType));
        IReadOnlyList<DiceRoll> rolls = damage.Rolls(_dice);
        decimal dealt = result.PrimaryApplied;
        foreach ((Definition shield, decimal absorbed, decimal remaining) in result.Absorbed)
        {
            dealt += absorbed;
            Record(new DamageFact(target.DisplayName, shield, absorbed, remaining, damage.DamageType), subject: damage.Source, targets: [target], committedRolls: rolls);
        }

        Record(new DamageFact(target.DisplayName, damage.Track, result.PrimaryApplied, result.PrimaryRemaining, damage.DamageType), subject: damage.Source, targets: [target], committedRolls: rolls);
        if (_action is ActionProgress activeAction && activeAction.Actor == damage.Source && dealt > 0m)
        {
            activeAction.TotalDamageDealt += dealt;
        }

        if (dealt > 0m)
        {
            InterruptPendingCastsFor(target);
        }

        ReactToHarm(target, damage.Source, dealt);
    }

    /// <summary>After an operation touched a creature: whether it fell, its reaction to being damaged by an enemy, and its allies' to its fall.</summary>
    private void ReactToHarm(Combatant target, Combatant source, decimal damage)
    {
        bool fell = CheckDefeated(target);
        if (fell && _action is ActionProgress active && !active.DefeatedTargets.Contains(target.Id))
        {
            active.DefeatedTargets.Add(target.Id);
        }

        if (target.Side == source.Side)
        {
            return;
        }

        if (_plan is { Held: true } plan)
        {
            plan.HarmedBy[target.Id] = source.Id;
        }

        if (damage > 0m)
        {
            React("damaged", target, source);
        }

        if (fell)
        {
            ReactToFall(target.Side, source, after: null);
        }
    }

    /// <summary>Lets each creature of a side react to an enemy felling one of them, from the one after <paramref name="after"/> on.</summary>
    private void ReactToFall(int side, Combatant source, Combatant? after)
    {
        List<Combatant> allies = Everyone.Where(member => member.Side == side).ToList();
        foreach (Combatant ally in allies.Skip(after is null ? 0 : allies.IndexOf(after) + 1))
        {
            React("ally_defeated", ally, source);
        }
    }

    /// <summary>Carries on with what a reaction interrupted.</summary>
    private void ResumeInterrupted(InterruptFrame frame)
    {
        _action = frame.Action;
        _movement = frame.Movement;
        using (UseSpell(frame.Action?.Spell, frame.Action?.SpellPower ?? 1, frame.Action?.SpellMaxPower ?? 1))
        {
            if (frame.Damage is PendingDamage damage)
            {
                LandDamage(damage);
            }
            else if (frame.Trigger == "ally_defeated")
            {
                ReactToFall(frame.Reactor.Side, frame.Source, after: frame.Reactor);
            }
        }

        ResumeOperations();
    }

    /// <summary>Carries on with the operations, movement and action that were under way.</summary>
    private void ResumeOperations()
    {
        if (_movement is MovementProgress movement)
        {
            using SpellInUse spell = UseSpell(_action?.Spell, _action?.SpellPower ?? 1, _action?.SpellMaxPower ?? 1);
            ResumeOperationFrames(movement.FrameStart);
            ContinueMovement(movement);
        }

        if (_action is ActionProgress action)
        {
            ResumeAction(action);
        }
        else
        {
            ResumeOperationFrames(_interrupted.Count == 0 ? 0 : _interrupted[^1].FrameStart);
        }
    }

    private void RunOperations(Definition owner, JsonElement operations, string path, Scope scope, Combatant actor, Combatant? target, Combatant? source = null)
    {
        OperationFrame? parent = _operationFrames.LastOrDefault();
        OperationFrame frame = new()
        {
            Owner = owner,
            Operations = operations,
            Path = path,
            Scope = scope,
            Actor = actor,
            Target = target ?? actor,
            Source = source,
            User = _action is null ? parent?.User : _action.Actor,
            Use = _action is null ? parent?.Use : _action.Use,
        };
        _operationFrames.Add(frame);
        RunOperationFrame(frame);
    }

    /// <summary>Runs an operation list from where it is to its end, then drops it, unless one of its operations waits for a player.</summary>
    private void RunOperationFrame(OperationFrame frame)
    {
        try
        {
            while (frame.Index < frame.Operations.GetArrayLength())
            {
                int index = frame.Index++;
                Run(frame.Owner, frame.Operations[index], $"{frame.Path}[{index}]", frame.Scope, frame.Actor, frame.Target, frame.Source);
            }
        }
        finally
        {
            if (!_suspending)
            {
                _operationFrames.Remove(frame);
            }
        }
    }

    private void ResumeOperationFrames(int start)
    {
        while (_operationFrames.Count > start)
        {
            RunOperationFrame(_operationFrames[^1]);
        }
    }
}
