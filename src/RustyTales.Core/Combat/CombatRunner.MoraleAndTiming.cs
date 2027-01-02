using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>
/// Spatial AoE target resolution, numeric casting-time/action-delay scheduling and disruption,
/// side/creature morale checks, surrender/rout outcomes, and the <c>combat.choose_action</c> AI hook.
/// </summary>
public sealed partial class CombatRunner
{
    private const string PendingCastSlotPrefix = "__pending_cast:";
    private int? _surrenderedSide;
    private readonly List<PendingCastState> _pendingCasts = [];
    private readonly Dictionary<int, int> _lastMoraleRound = [];
    private readonly Dictionary<string, decimal> _roundInitiatives = new(StringComparer.Ordinal);
    private int _nextPendingCastSequence;
    private bool _runningAiChooseHook;

    internal sealed record ResolvedAreaSpec(
        string Shape,
        int Size,
        int Width,
        string Origin,
        string Hits,
        bool BlockedByWalls);

    /// <summary>Side index that surrendered (0 = party, 1 = enemies), or null.</summary>
    public int? SurrenderedSide => _surrenderedSide;

    /// <summary>Computes side-aggregate metrics exposed via <c>combat.side_*</c> and <c>combat.foe_*</c>.</summary>
    private decimal SideMetricFor(Creature? self, string metric)
    {
        int side = self is not null && Everyone.FirstOrDefault(m => m.Creature == self) is Combatant who
            ? who.Side
            : _activeActor?.Side ?? 0;
        return ComputeSideMetric(side, metric);
    }

    private decimal ComputeSideMetric(int side, string metric)
    {
        if (side < 0 || side >= _sides.Count)
        {
            return 0m;
        }

        IReadOnlyList<Combatant> own = _sides[side].Members;
        List<Combatant> foes = _sides.Where((_, idx) => idx != side).SelectMany(s => s.Members).ToList();
        int ownInitial = own.Count;
        int ownStanding = own.Count(m => !m.Defeated && !m.Escaped);
        int ownDefeated = ownInitial - ownStanding;
        int foeInitial = foes.Count;
        int foeStanding = foes.Count(m => !m.Defeated && !m.Escaped);
        int foeDefeated = foeInitial - foeStanding;

        switch (metric)
        {
            case "side_count":
                return ownStanding;
            case "side_initial":
                return ownInitial;
            case "side_defeated":
                return ownDefeated;
            case "side_casualty_fraction":
                return ownInitial > 0 ? decimal.Round((decimal)ownDefeated / ownInitial, 4) : 0m;
            case "side_hp":
                return ComputeTrackTotals(own).Current;
            case "side_max_hp":
                return ComputeTrackTotals(own).Max;
            case "side_hp_fraction":
                return ComputeTrackTotals(own).Fraction;
            case "foe_count":
                return foeStanding;
            case "foe_initial":
                return foeInitial;
            case "foe_defeated":
                return foeDefeated;
            case "foe_hp":
                return ComputeTrackTotals(foes).Current;
            case "foe_max_hp":
                return ComputeTrackTotals(foes).Max;
            case "foe_hp_fraction":
                return ComputeTrackTotals(foes).Fraction;
            default:
                return 0m;
        }
    }

    private (decimal Current, decimal Max, decimal Fraction) ComputeTrackTotals(IEnumerable<Combatant> members)
    {
        decimal cur = 0m;
        decimal max = 0m;
        foreach (Combatant m in members)
        {
            decimal mMax = Math.Max(0m, Located(_track, "$", () => _previewEvaluator.TrackMax(m.Creature, _track)));
            max += mMax;
            if (!m.Defeated && !m.Escaped)
            {
                cur += Math.Max(0m, m.Creature.Track(_track.Id).Current ?? 0m);
            }
        }

        decimal fraction = max > 0m ? decimal.Round(cur / max, 4) : 0m;
        return (cur, max, fraction);
    }

    private bool IsLeaderDown(Creature? self)
    {
        int side = self is not null && Everyone.FirstOrDefault(m => m.Creature == self) is Combatant who
            ? who.Side
            : _activeActor?.Side ?? 0;
        if (side < 0 || side >= _sides.Count || _sides[side].Members.Count == 0)
        {
            return false;
        }

        Combatant leader = _sides[side].Members[0];
        return leader.Defeated || leader.Escaped;
    }

    /// <summary>True when either the spell (<c>area_shape</c>) or action (<c>area</c>) declares spatial AoE geometry.</summary>
    private static bool HasAreaShape(UseOption use) => TryGetAreaElement(use, out _, out _, out _);

    private static bool TryGetAreaElement(UseOption use, out Definition owner, out string path, out JsonElement areaEl)
    {
        Definition? spell = use.Spell ?? use.DeviceSpell;
        if (spell is not null
            && spell.Json.TryGetProperty("area_shape", out JsonElement spellArea)
            && spellArea.ValueKind == JsonValueKind.Object)
        {
            owner = spell;
            path = "$.area_shape";
            areaEl = spellArea;
            return true;
        }

        if (use.Action.Json.TryGetProperty("area", out JsonElement actArea)
            && actArea.ValueKind == JsonValueKind.Object)
        {
            owner = use.Action;
            path = "$.area";
            areaEl = actArea;
            return true;
        }

        owner = use.Action;
        path = "";
        areaEl = default;
        return false;
    }

    private ResolvedAreaSpec? ResolveAreaSpec(Combatant actor, UseOption use, bool preview)
    {
        if (!TryGetAreaElement(use, out Definition owner, out string path, out JsonElement areaEl))
        {
            return null;
        }

        string shape = areaEl.GetProperty("shape").GetString()!;
        Scope scope = new(
            actor.Creature,
            null,
            use.Parameters,
            Item: use.ItemCopy,
            Spell: use.Spell ?? use.DeviceSpell,
            SpellPower: _activeSpellPower,
            SpellMaxPower: _activeSpellMaxPower);
        decimal? rawSize = preview
            ? PreviewNumber(owner, $"{path}.size", scope)
            : Number(owner, $"{path}.size", scope);
        int size = (int)Math.Max(0, decimal.Floor(rawSize ?? 0m));

        int width = shape == "cone" ? 45 : 1;
        if (areaEl.TryGetProperty("width", out _))
        {
            decimal? rawWidth = preview
                ? PreviewNumber(owner, $"{path}.width", scope)
                : Number(owner, $"{path}.width", scope);
            if (rawWidth is decimal w)
            {
                width = (int)Math.Max(1, decimal.Floor(w));
            }
        }

        string origin = areaEl.TryGetProperty("origin", out JsonElement originEl) && originEl.ValueKind == JsonValueKind.String
            ? originEl.GetString()!
            : (shape is "cone" or "line" ? "self" : "target");
        string hits = areaEl.TryGetProperty("hits", out JsonElement hitsEl) && hitsEl.ValueKind == JsonValueKind.String
            ? hitsEl.GetString()!
            : "all";
        bool blockedByWalls = !areaEl.TryGetProperty("blocked_by_walls", out JsonElement bwEl) || bwEl.ValueKind != JsonValueKind.False;

        return new ResolvedAreaSpec(shape, size, width, origin, hits, blockedByWalls);
    }

    /// <summary>
    /// Resolves every living combatant inside a spatial AoE footprint in deterministic order
    /// (<c>Distance from origin, Cell.Y, Cell.X, Id</c>), honoring <c>hits</c> and wall blocking.
    /// </summary>
    private List<Combatant> ResolveAreaTargets(
        Combatant actor,
        UseOption use,
        Cell? explicitCell,
        Combatant? anchorTarget,
        out IReadOnlyList<Cell> affectedCells)
    {
        affectedCells = [];
        if (_field is null || actor.Creature.Position is not Cell casterCell)
        {
            return anchorTarget is not null ? [anchorTarget] : [];
        }

        ResolvedAreaSpec? spec = ResolveAreaSpec(actor, use, preview: false);
        if (spec is null)
        {
            return anchorTarget is not null ? [anchorTarget] : [];
        }

        Cell aimCell = spec.Origin == "self" && spec.Shape is "radius" or "circle" or "square"
            ? casterCell
            : explicitCell
                ?? anchorTarget?.Creature.Position
                ?? Everyone
                    .Where(m => !m.Defeated && !m.Escaped && m.Side != actor.Side && m.Creature.Position is not null)
                    .OrderBy(m => _field.Distance(casterCell, m.Creature.Position!.Value))
                    .ThenBy(m => m.Id, StringComparer.Ordinal)
                    .FirstOrDefault()?.Creature.Position
                ?? casterCell;

        IReadOnlyList<Cell> cells = CombatGeometry.AreaCells(
            _field,
            casterCell,
            aimCell,
            spec.Shape,
            spec.Size,
            spec.Width,
            spec.BlockedByWalls);
        affectedCells = cells;
        HashSet<Cell> cellSet = cells.ToHashSet();
        Cell origin = spec.Shape is "cone" or "line" ? casterCell : aimCell;

        List<Combatant> affected = [];
        foreach (Combatant member in Everyone)
        {
            if (member.Defeated || member.Escaped || member.Creature.Position is null || !member.OccupiedCells().Any(cellSet.Contains))
            {
                continue;
            }

            bool include = spec.Hits switch
            {
                "enemies" => member.Side != actor.Side && !Spares(actor, member),
                "allies" => member.Side == actor.Side,
                "others" => member != actor,
                _ => true,
            };
            if (!include)
            {
                continue;
            }

            if (use.Action.Json.TryGetProperty("valid_target", out _)
                && PreviewBoolean(use.Action, "$.valid_target", new Scope(actor.Creature, member.Creature, use.Parameters, Item: use.ItemCopy)) is not true)
            {
                continue;
            }

            affected.Add(member);
        }

        return affected
            .OrderBy(m => _field.Distance(origin, m.Creature.Position!.Value))
            .ThenBy(m => m.Creature.Position!.Value.Y)
            .ThenBy(m => m.Creature.Position!.Value.X)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();
    }

    private decimal ComputeActionDelay(Combatant actor, UseOption use)
    {
        decimal total = 0m;
        Definition? spell = use.Spell ?? use.DeviceSpell;
        Scope scope = new(
            actor.Creature,
            null,
            use.Parameters,
            Item: use.ItemCopy,
            Spell: spell,
            SpellPower: _activeSpellPower,
            SpellMaxPower: _activeSpellMaxPower);
        if (spell is not null && spell.Json.TryGetProperty("casting_delay", out _))
        {
            total += Math.Max(0m, Number(spell, "$.casting_delay", scope));
        }

        if (use.Action.Json.TryGetProperty("delay", out _))
        {
            total += Math.Max(0m, Number(use.Action, "$.delay", scope));
        }

        return total;
    }

    private bool ShouldInterruptCastingOnDamage(UseOption use)
    {
        if (use.Action.Json.TryGetProperty("interrupt_on_damage", out JsonElement actEl)
            && actEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return actEl.GetBoolean();
        }

        return _combat.Json.TryGetProperty("interrupt_casting_on_damage", out JsonElement cEl)
            && cEl.ValueKind == JsonValueKind.True;
    }

    private bool CanSideZeroVoluntarilySurrender()
    {
        if (_setup?.AllowSurrender == true)
        {
            return true;
        }

        if (_combat.Json.TryGetProperty("allow_surrender", out JsonElement allowEl) && allowEl.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (_combat.Json.TryGetProperty("morale", out JsonElement moraleEl)
            && moraleEl.ValueKind == JsonValueKind.Array
            && moraleEl.GetArrayLength() > 0)
        {
            return true;
        }

        return _rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatMorale, _rules.Scripts);
    }

    private bool CanSideZeroDisengage()
    {
        if (_combat.Json.TryGetProperty("allow_disengage", out JsonElement allowEl)
            && allowEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return allowEl.GetBoolean();
        }

        return _setup?.AllowDisengage == true;
    }

    private bool QueueDelayedCast(
        Combatant actor,
        UseOption use,
        List<Combatant> targets,
        Cell? targetCell,
        decimal delay,
        int? committedMaxTargets = null,
        decimal? committedTargetBudget = null,
        CombatUseState? capturedUse = null,
        bool explicitTargets = false)
    {
        if (delay <= 0m || _plan is not null)
        {
            return false;
        }

        string id = $"cast-{_round}-{++_nextPendingCastSequence}";
        bool interruptOnDamage = ShouldInterruptCastingOnDamage(use);
        CombatUseState savedUse = capturedUse ?? CaptureUse(actor, use);
        List<string> targetIds = targets.Select(t => t.Id).ToList();
        int? power = (use.Spell ?? use.DeviceSpell) is not null ? _activeSpellPower : null;

        if (IsActionSlotsSchedule)
        {
            int delta = Math.Max(1, (int)decimal.Ceiling(delay));
            int landingTick = ScheduleDescending
                ? Math.Max(1, _currentTick - delta)
                : Math.Min(TicksPerRound, _currentTick + delta);
            _pendingCasts.Add(new PendingCastState(
                id,
                actor.Id,
                landingTick,
                savedUse,
                targetIds,
                targetCell,
                power,
                SlotTick: landingTick,
                InterruptOnDamage: interruptOnDamage,
                CommittedMaxTargets: committedMaxTargets,
                CommittedTargetBudget: committedTargetBudget,
                ExplicitTargets: explicitTargets));
            ScheduleSlot(
                actor.Id,
                landingTick,
                order: "cast_resolve",
                actionId: use.Action.QualifiedId,
                targetIds: targetIds,
                tag: PendingCastSlotPrefix + id,
                priority: 10);
        }
        else
        {
            bool highestFirst = _combat.Json.TryGetProperty("initiative_order", out JsonElement orderEl)
                && orderEl.GetString() == "highest-first";
            decimal actorInit = _roundInitiatives.TryGetValue(actor.Id, out decimal rolled) ? rolled : 0m;
            decimal landingInit = highestFirst ? actorInit - delay : actorInit + delay;
            _pendingCasts.Add(new PendingCastState(
                id,
                actor.Id,
                landingInit,
                savedUse,
                targetIds,
                targetCell,
                power,
                InterruptOnDamage: interruptOnDamage,
                CommittedMaxTargets: committedMaxTargets,
                CommittedTargetBudget: committedTargetBudget,
                ExplicitTargets: explicitTargets));
        }

        Record(new CastStartedFact(actor.DisplayName, use.Name, delay), subject: actor, targets: targets);
        return true;
    }

    /// <summary>Disrupts any pending delayed casts belonging to <paramref name="target"/> when it takes damage.</summary>
    private void InterruptPendingCastsFor(Combatant target)
    {
        for (int i = 0; i < _pendingCasts.Count; i++)
        {
            PendingCastState pending = _pendingCasts[i];
            if (pending.Disrupted || !pending.InterruptOnDamage || !string.Equals(pending.ActorId, target.Id, StringComparison.Ordinal))
            {
                continue;
            }

            _pendingCasts[i] = pending with { Disrupted = true };
            if (IsActionSlotsSchedule)
            {
                AdjustScheduledSlot(tag: PendingCastSlotPrefix + pending.Id, cancel: true);
            }

            Record(new CastInterruptedFact(target.DisplayName, pending.Use.Name, "damaged while casting"), subject: target);
        }
    }

    /// <summary>
    /// In <c>one_by_one</c> initiative fights, resolves any pending delayed casts whose landing initiative
    /// falls before the next scheduled actor (or all remaining casts at the end of the round).
    /// Returns <see langword="true"/> when at least one pending cast ran.
    /// </summary>
    private bool TryResolveDuePendingCast(Combatant? nextScheduledActor)
    {
        if (IsActionSlotsSchedule || _pendingCasts.Count == 0)
        {
            return false;
        }

        bool highestFirst = _combat.Json.TryGetProperty("initiative_order", out JsonElement orderEl)
            && orderEl.GetString() == "highest-first";
        decimal? nextInit = nextScheduledActor is not null && _roundInitiatives.TryGetValue(nextScheduledActor.Id, out decimal ni)
            ? ni
            : null;

        PendingCastState? due = null;
        int dueIndex = -1;
        for (int i = 0; i < _pendingCasts.Count; i++)
        {
            PendingCastState candidate = _pendingCasts[i];
            if (candidate.Disrupted)
            {
                _pendingCasts.RemoveAt(i);
                i--;
                continue;
            }

            bool isDue = nextInit is null
                || (highestFirst ? candidate.LandingValue >= nextInit.Value : candidate.LandingValue <= nextInit.Value);
            if (!isDue)
            {
                continue;
            }

            if (due is null
                || (highestFirst ? candidate.LandingValue > due.LandingValue : candidate.LandingValue < due.LandingValue))
            {
                due = candidate;
                dueIndex = i;
            }
        }

        if (due is null)
        {
            return false;
        }

        _pendingCasts.RemoveAt(dueIndex);
        ResolvePendingCast(due);
        return true;
    }

    /// <summary>In <c>action_slots</c> mode, checks whether the active slot is a pending cast resolution slot.</summary>
    private bool TryResolvePendingCastSlot(Combatant actor)
    {
        if (ActiveSlot?.Tag is not string tag || !tag.StartsWith(PendingCastSlotPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string castId = tag[PendingCastSlotPrefix.Length..];
        int idx = _pendingCasts.FindIndex(c =>
            string.Equals(c.Id, castId, StringComparison.Ordinal)
            && string.Equals(c.ActorId, actor.Id, StringComparison.Ordinal));
        if (idx < 0)
        {
            return true;
        }

        PendingCastState pending = _pendingCasts[idx];
        _pendingCasts.RemoveAt(idx);
        if (!pending.Disrupted)
        {
            ResolvePendingCast(pending);
        }

        return true;
    }

    private void ResolvePendingCast(PendingCastState pending)
    {
        Combatant? actor = Find(pending.ActorId);
        if (actor is null || actor.Defeated || actor.Escaped || pending.Disrupted)
        {
            return;
        }

        if (PreventingCondition(actor) is Definition preventing)
        {
            Record(new CastInterruptedFact(actor.DisplayName, pending.Use.Name, preventing.Name.ToLowerInvariant()), subject: actor);
            return;
        }

        UseOption? use = RestoreCommittedUse(actor, pending.Use);
        if (use is null)
        {
            return;
        }

        Combatant? previousActive = _activeActor;
        Combatant? previousTurn = _turn;
        _activeActor = actor;
        _turn = actor;
        try
        {
            List<Combatant> targets = pending.TargetIds
                .Select(Find)
                .OfType<Combatant>()
                .Where(m => !m.Defeated && !m.Escaped)
                .ToList();
            if (targets.Count == 0 && pending.TargetCell is null && !HasAreaShape(use))
            {
                targets = Targets(actor, use);
            }

            TryChooseUsePower(actor, use, pending.Power, out int power, out int maxPower, out _);
            using SpellInUse spellInUse = UseSpell(use.Spell ?? use.DeviceSpell, power, maxPower);
            bool explicitTargets = pending.CommittedTargetBudget is not null
                ? pending.ExplicitTargets
                : pending.TargetIds.Count > 0;
            ResolveChosenAction(
                actor,
                use,
                targets,
                path: null,
                alreadyPaid: true,
                committedMaxTargets: pending.CommittedMaxTargets,
                committedTargetBudget: pending.CommittedTargetBudget,
                explicitTargets: explicitTargets,
                targetCell: pending.TargetCell,
                resolvingPendingCast: true);
        }
        finally
        {
            _activeActor = previousActive;
            _turn = previousTurn;
        }
    }

    /// <summary>Forces a single named combatant to flee cleanly.</summary>
    internal bool FleeCreature(string actorId)
    {
        if (Find(actorId) is not Combatant who || who.Defeated || who.Escaped)
        {
            return false;
        }

        Escape(who);
        if (StandingSides() <= 1)
        {
            EndCombat(Winner());
        }

        return true;
    }

    /// <summary>Forces every standing combatant on <paramref name="side"/> to flee (rout).</summary>
    internal bool RoutSide(int side)
    {
        if (side < 0 || side >= _sides.Count)
        {
            return false;
        }

        List<Combatant> standing = _sides[side].Members.Where(m => !m.Defeated && !m.Escaped).ToList();
        if (standing.Count == 0)
        {
            return false;
        }

        foreach (Combatant member in standing)
        {
            if (!member.Defeated && !member.Escaped)
            {
                Escape(member);
            }
        }

        _fledSide = side;
        if (StandingSides() <= 1)
        {
            EndCombat(Winner());
        }

        return true;
    }

    /// <summary>Ends combat immediately by surrender of <paramref name="side"/>.</summary>
    internal bool SurrenderSide(int side)
    {
        if (side < 0 || side >= _sides.Count || _phase == CombatPhase.Ended)
        {
            return false;
        }

        _surrenderedSide = side;
        Record(new SurrenderedFact(_sides[side].Name, side));
        int? winner = _sides.Count == 2 ? 1 - side : null;
        EndCombat(winner);
        return true;
    }

    /// <summary>Cleanly disengages <paramref name="side"/> from the fight, ending it as a flee while preserving positions.</summary>
    internal bool DisengageSide(int side)
    {
        if (side < 0 || side >= _sides.Count || _phase == CombatPhase.Ended)
        {
            return false;
        }

        return RoutSide(side);
    }

    /// <summary>Evaluates side-scoped <c>combat.morale</c> rules and the <c>combat.morale</c> script hook at round start.</summary>
    private void EvaluateSideMorale()
    {
        if (_phase == CombatPhase.Ended || StandingSides() <= 1)
        {
            return;
        }

        bool hasRules = _combat.Json.TryGetProperty("morale", out JsonElement rulesEl) && rulesEl.ValueKind == JsonValueKind.Array;
        for (int side = 0; side < _sides.Count; side++)
        {
            if (_phase == CombatPhase.Ended || StandingSides() <= 1)
            {
                return;
            }

            List<Combatant> standing = _sides[side].Members.Where(m => !m.Defeated && !m.Escaped).ToList();
            if (standing.Count == 0)
            {
                continue;
            }

            string sideName = side == 0 ? "party" : "enemies";
            string defaultOutcome = "hold";
            bool ruleMatched = false;

            if (hasRules)
            {
                int idx = 0;
                foreach (JsonElement rule in rulesEl.EnumerateArray())
                {
                    int ruleIdx = idx++;
                    string scope = rule.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String
                        ? scEl.GetString()!
                        : "side";
                    if (!string.Equals(scope, "side", StringComparison.Ordinal)
                        || !string.Equals(rule.GetProperty("side").GetString(), sideName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    bool oncePerRound = !rule.TryGetProperty("once_per_round", out JsonElement oprEl) || oprEl.ValueKind != JsonValueKind.False;
                    if (oncePerRound && _lastMoraleRound.TryGetValue(side, out int lastR) && lastR == _round)
                    {
                        continue;
                    }

                    Combatant representative = standing[0];
                    if (!Evaluate(_combat, $"$.morale[{ruleIdx}].when", new Scope(representative.Creature, null)).Boolean)
                    {
                        continue;
                    }

                    ruleMatched = true;
                    _lastMoraleRound[side] = _round;
                    bool failed = true;
                    if (rule.TryGetProperty("check", out _))
                    {
                        Definition checkDef = _rules.Reference(_combat, $"$.morale[{ruleIdx}].check");
                        CheckResult check = MakeCheck(checkDef, representative, representative);
                        failed = !check.Success;
                    }

                    if (failed)
                    {
                        defaultOutcome = rule.TryGetProperty("on_fail", out JsonElement ofEl) && ofEl.ValueKind == JsonValueKind.String
                            ? ofEl.GetString()!
                            : "rout";
                        break;
                    }
                }
            }

            string finalOutcome = AskMoraleHook(side, "", standing.Count, _sides[side].Members.Count, defaultOutcome, onlyIfHookRegistered: !ruleMatched);
            ApplyMoraleOutcome(side, null, finalOutcome);
        }
    }

    /// <summary>Evaluates creature-scoped <c>combat.morale</c> rules at the start of <paramref name="actor"/>'s turn.</summary>
    private bool EvaluateCreatureMorale(Combatant actor)
    {
        if (!_combat.Json.TryGetProperty("morale", out JsonElement rulesEl) || rulesEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        string sideName = actor.Side == 0 ? "party" : "enemies";
        int idx = 0;
        foreach (JsonElement rule in rulesEl.EnumerateArray())
        {
            int ruleIdx = idx++;
            string scope = rule.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String
                ? scEl.GetString()!
                : "side";
            if (!string.Equals(scope, "creature", StringComparison.Ordinal)
                || !string.Equals(rule.GetProperty("side").GetString(), sideName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!Evaluate(_combat, $"$.morale[{ruleIdx}].when", new Scope(actor.Creature, null)).Boolean)
            {
                continue;
            }

            bool failed = true;
            if (rule.TryGetProperty("check", out _))
            {
                Definition checkDef = _rules.Reference(_combat, $"$.morale[{ruleIdx}].check");
                CheckResult check = MakeCheck(checkDef, actor, actor);
                failed = !check.Success;
            }

            string defaultOutcome = failed
                ? (rule.TryGetProperty("on_fail", out JsonElement ofEl) && ofEl.ValueKind == JsonValueKind.String ? ofEl.GetString()! : "flee")
                : "hold";
            string finalOutcome = AskMoraleHook(
                actor.Side,
                actor.Id,
                _sides[actor.Side].Members.Count(m => !m.Defeated && !m.Escaped),
                _sides[actor.Side].Members.Count,
                defaultOutcome,
                onlyIfHookRegistered: false);
            if (!string.Equals(finalOutcome, "hold", StringComparison.OrdinalIgnoreCase))
            {
                ApplyMoraleOutcome(actor.Side, actor, finalOutcome);
                return true;
            }
        }

        return false;
    }

    private string AskMoraleHook(int side, string actorId, int standing, int initial, string defaultOutcome, bool onlyIfHookRegistered)
    {
        if (_hookContext is null || (onlyIfHookRegistered && !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatMorale, _rules.Scripts)))
        {
            return defaultOutcome;
        }

        int defeated = initial - standing;
        decimal frac = initial > 0 ? decimal.Round((decimal)defeated / initial, 4) : 0m;
        bool leaderDown = _sides[side].Members.Count > 0 && (_sides[side].Members[0].Defeated || _sides[side].Members[0].Escaped);
        (decimal sideHp, decimal sideMaxHp, decimal sideHpFraction) = ComputeTrackTotals(_sides[side].Members);
        List<Combatant> foes = _sides.Where((_, idx) => idx != side).SelectMany(s => s.Members).ToList();
        int foeInitial = foes.Count;
        int foeStanding = foes.Count(m => !m.Defeated && !m.Escaped);
        int foeDefeated = foeInitial - foeStanding;
        (decimal foeHp, decimal foeMaxHp, decimal foeHpFraction) = ComputeTrackTotals(foes);
        List<PlayFact> hookFacts = [];
        _rules.Domains.TryAsk(
            Sdk.RpgHooks.CombatMorale,
            _hookContext(hookFacts),
            new Sdk.CombatMoraleQuery(
                _round,
                _combat.QualifiedId,
                side,
                actorId,
                standing,
                initial,
                defeated,
                frac,
                leaderDown,
                defaultOutcome,
                sideHp,
                sideMaxHp,
                sideHpFraction,
                foeStanding,
                foeInitial,
                foeDefeated,
                foeHp,
                foeMaxHp,
                foeHpFraction),
            out Sdk.CombatMoraleAnswer? answer);
        PublishHookFacts(hookFacts);
        if (!string.IsNullOrWhiteSpace(answer?.Outcome))
        {
            string normalized = answer.Outcome.Trim().ToLowerInvariant();
            if (normalized is "hold" or "flee" or "rout" or "surrender")
            {
                return normalized;
            }
        }

        return defaultOutcome;
    }

    private void ApplyMoraleOutcome(int side, Combatant? actor, string outcome)
    {
        switch (outcome)
        {
            case "flee":
                if (actor is not null)
                {
                    Record(new MoraleBrokenFact(actor.DisplayName, "flee"), subject: actor);
                    Flee(actor);
                }
                else
                {
                    Record(new MoraleBrokenFact(_sides[side].Name, "rout"));
                    RoutSide(side);
                }

                break;
            case "rout":
                Record(new MoraleBrokenFact(_sides[side].Name, "rout"));
                RoutSide(side);
                break;
            case "surrender":
                Record(new MoraleBrokenFact(_sides[side].Name, "surrender"));
                SurrenderSide(side);
                break;
        }
    }

    /// <summary>
    /// Asks <see cref="Sdk.RpgHooks.CombatChooseAction"/> for an autonomous combatant before default AI.
    /// Returns <see langword="true"/> when the script supplied a decision that was executed.
    /// </summary>
    private bool TryRunAiChooseActionHook(Combatant actor)
    {
        if (_runningAiChooseHook || _hookContext is null || !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatChooseAction, _rules.Scripts))
        {
            return false;
        }

        _runningAiChooseHook = true;
        bool acted = false;
        List<UseOption> excludedOnce = [];
        try
        {
            while (!actor.Defeated && !actor.Escaped && StandingSides() > 1 && _phase != CombatPhase.Ended)
            {
                CombatDecision decision = BuildDecision(actor, excludedOnce.Count > 0 ? excludedOnce : null);
                if (decision.Actions.Count == 0 && acted)
                {
                    return true;
                }

                JsonElement actionsJson = BuildAiActionsJson(actor, decision.Actions);
                JsonElement combatantsJson = BuildAiCombatantsJson();
                int sideStanding = _sides[actor.Side].Members.Count(m => !m.Defeated && !m.Escaped);
                int sideInitial = _sides[actor.Side].Members.Count;
                int foeStanding = Everyone.Count(m => m.Side != actor.Side && !m.Defeated && !m.Escaped);

                List<PlayFact> hookFacts = [];
                List<CombatQueuedScriptOp> hookOps = [];
                bool answered = _rules.Domains.TryAsk(
                    Sdk.RpgHooks.CombatChooseAction,
                    HookContextWithDeferredOps(hookFacts, hookOps),
                    new Sdk.CombatChooseActionQuery(
                        _round,
                        _combat.QualifiedId,
                        actor.Id,
                        actor.DisplayName,
                        actor.Side,
                        actor.Creature.Template?.QualifiedId ?? "",
                        sideStanding,
                        sideInitial,
                        foeStanding,
                        actionsJson,
                        combatantsJson),
                    out Sdk.CombatChooseActionAnswer? answer);
                PublishHookFacts(hookFacts);
                DrainHookQueuedCombatScriptOps(hookOps);

                if (!answered || answer?.Decision is not JsonElement choice || choice.ValueKind != JsonValueKind.Object)
                {
                    return acted;
                }

                if (choice.TryGetProperty("flee", out JsonElement fleeEl) && fleeEl.ValueKind == JsonValueKind.True)
                {
                    Flee(actor);
                    return true;
                }

                if (choice.TryGetProperty("surrender", out JsonElement surEl) && surEl.ValueKind == JsonValueKind.True)
                {
                    SurrenderSide(actor.Side);
                    return true;
                }

                if (choice.TryGetProperty("end_turn", out JsonElement endEl) && endEl.ValueKind == JsonValueKind.True)
                {
                    return true;
                }

                if (!choice.TryGetProperty("action", out JsonElement actEl) || actEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actEl.GetString()))
                {
                    return acted;
                }

                string actionId = actEl.GetString()!.Trim();
                List<string> targetIds = [];
                if (choice.TryGetProperty("targets", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in tEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            targetIds.Add(item.GetString()!.Trim());
                        }
                    }
                }

                Cell? targetCell = null;
                if (choice.TryGetProperty("cell", out JsonElement cellEl)
                    && cellEl.ValueKind == JsonValueKind.Array
                    && cellEl.GetArrayLength() == 2)
                {
                    targetCell = new Cell(cellEl[0].GetInt32(), cellEl[1].GetInt32());
                }

                int? power = choice.TryGetProperty("power", out JsonElement powEl) && powEl.ValueKind == JsonValueKind.Number
                    ? powEl.GetInt32()
                    : null;

                List<Cell>? path = null;
                if (choice.TryGetProperty("path", out JsonElement pathEl) && pathEl.ValueKind == JsonValueKind.Array)
                {
                    path = [];
                    foreach (JsonElement pt in pathEl.EnumerateArray())
                    {
                        if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() == 2)
                        {
                            path.Add(new Cell(pt[0].GetInt32(), pt[1].GetInt32()));
                        }
                    }
                }

                CombatCommand.UseAction cmd = new(actor.Id, actionId, targetIds, path, power, TargetCell: targetCell);
                if (CheckUse(actor, decision, cmd, out CheckedUse? checkedUse) is not null || checkedUse is null)
                {
                    return false;
                }

                (UseOption use, CombatActionChoice actionChoice, List<Combatant> targets, _, _, _) = checkedUse;
                if (_plan is RoundPlan activePlan)
                {
                    if (OrderRefusal(actor, checkedUse, cmd) is not null)
                    {
                        return false;
                    }

                    AddOrder(
                        activePlan,
                        actor,
                        OrderOf(actor, use, targets, path, power, chosen: targetIds.Count > 0, targetCell: targetCell));
                    if (IsOrderedOnce(actor, use))
                    {
                        excludedOnce.Add(use);
                    }

                    acted = true;
                    continue;
                }

                if (!TryChooseUsePower(actor, use, power, out int chosenPower, out int maxPower, out _))
                {
                    return false;
                }

                using SpellInUse spellInUse = UseSpell(use.Spell ?? use.DeviceSpell, chosenPower, maxPower);
                if (!TryResolveSpellCosts(
                    actor,
                    use,
                    chosenPower,
                    maxPower,
                    actionChoice.SpellCosts,
                    actionChoice.SpellPoolCosts,
                    out IReadOnlyDictionary<string, decimal>? committedSpellCosts,
                    out IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts,
                    out _))
                {
                    return false;
                }

                ResolveChosenAction(
                    actor,
                    use,
                    targets,
                    path,
                    committedPortions: actionChoice.PortionCount,
                    committedSpellCosts: committedSpellCosts,
                    committedSpellPoolCosts: committedSpellPoolCosts,
                    explicitTargets: targetIds.Count > 0,
                    targetCell: targetCell);
                acted = true;
            }

            return acted;
        }
        finally
        {
            _runningAiChooseHook = false;
        }
    }

    private JsonElement BuildAiActionsJson(Combatant actor, IReadOnlyList<CombatActionChoice> actions)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartArray();
            foreach (CombatActionChoice a in actions)
            {
                w.WriteStartObject();
                w.WriteString("id", a.Id);
                w.WriteString("action_id", a.ActionId);
                w.WriteString("name", a.Name);
                if (a.Range is decimal r)
                {
                    w.WriteNumber("range", r);
                }
                else
                {
                    w.WriteNull("range");
                }

                if (a.ItemId is not null) w.WriteString("item_id", a.ItemId); else w.WriteNull("item_id");
                if (a.ItemCharges is int ch) w.WriteNumber("item_charges", ch); else w.WriteNull("item_charges");
                if (a.SpellId is not null) w.WriteString("spell_id", a.SpellId); else w.WriteNull("spell_id");
                w.WriteBoolean("is_move", a.IsMoveAction);
                w.WriteStartArray("targets");
                foreach (CombatTargetChoice t in a.Targets)
                {
                    Combatant? targetObj = Find(t.Id);
                    decimal dist = targetObj is not null ? Distance(actor.Creature, targetObj.Creature) : 1m;
                    w.WriteStartObject();
                    w.WriteString("id", t.Id);
                    w.WriteNumber("distance", dist);
                    w.WriteNumber("row", t.Row);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private JsonElement BuildAiCombatantsJson()
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartArray();
            foreach (Combatant m in Everyone)
            {
                decimal cur = m.Creature.Track(_track.Id).Current ?? 0m;
                decimal max = Located(_track, "$", () => _previewEvaluator.TrackMax(m.Creature, _track));
                w.WriteStartObject();
                w.WriteString("id", m.Id);
                w.WriteString("name", m.DisplayName);
                w.WriteNumber("side", m.Side);
                w.WriteString("template", m.Creature.Template?.QualifiedId ?? "");
                w.WriteNumber("x", m.Creature.Position?.X ?? -1);
                w.WriteNumber("y", m.Creature.Position?.Y ?? -1);
                w.WriteNumber("hp", cur);
                w.WriteNumber("max_hp", max);
                w.WriteBoolean("defeated", m.Defeated);
                w.WriteBoolean("escaped", m.Escaped);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private void CaptureMoraleAndTiming(CombatContinuationState state)
    {
        state.SurrenderedSide = _surrenderedSide;
        state.PendingCasts = _pendingCasts.ToList();
        state.NextPendingCastSequence = _nextPendingCastSequence;
        state.LastMoraleRound = new Dictionary<int, int>(_lastMoraleRound);
        state.RoundInitiatives = new Dictionary<string, decimal>(_roundInitiatives, StringComparer.Ordinal);
    }

    private void RestoreMoraleAndTiming(CombatContinuationState state)
    {
        _surrenderedSide = state.SurrenderedSide;
        _pendingCasts.Clear();
        _pendingCasts.AddRange(state.PendingCasts);
        _nextPendingCastSequence = state.NextPendingCastSequence;
        if (_nextPendingCastSequence <= 0 && _pendingCasts.Count > 0)
        {
            int highest = _pendingCasts.Count;
            foreach (PendingCastState cast in _pendingCasts)
            {
                int dash = cast.Id.LastIndexOf('-');
                if (dash >= 0 && int.TryParse(cast.Id[(dash + 1)..], CultureInfo.InvariantCulture, out int seq) && seq > highest)
                {
                    highest = seq;
                }
            }

            _nextPendingCastSequence = highest;
        }

        _lastMoraleRound.Clear();
        foreach ((int side, int r) in state.LastMoraleRound)
        {
            _lastMoraleRound[side] = r;
        }

        _roundInitiatives.Clear();
        foreach ((string id, decimal init) in state.RoundInitiatives)
        {
            _roundInitiatives[id] = init;
        }
    }
}
