using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>Snapshot of a visible, living hostile on-map actor relative to the party.</summary>
public sealed record VisibleHostile(
    ActiveActor Actor,
    int Distance,
    Facing Direction,
    bool InSight,
    int AliveCount,
    int TotalCount,
    decimal LeadHp,
    decimal LeadMaxHp,
    decimal TotalHp,
    decimal TotalMaxHp,
    string TrackName,
    bool InMelee,
    bool InRange,
    int? BestMemberIndex,
    string? BestVerb);

public sealed partial class CampaignRunner
{
    private const int DefaultHostileAggroRange = 4;

    /// <summary>Initializes live combatant state for every uninitialized hostile actor in <paramref name="area"/>.</summary>
    private void InitializeHostileActors(Definition area, DiceRoller dice)
    {
        foreach (ActiveActor actor in ActorsInArea(area))
        {
            if (actor.Monster is not null)
            {
                EnsureHostileState(area, actor, dice);
            }
        }
    }

    private ActorCombatantState EnsureHostileState(Definition area, ActiveActor actor, DiceRoller? dice)
    {
        if (_state.ActorCombatantOf(area, actor.Id) is ActorCombatantState existing)
        {
            return existing;
        }

        Definition monster = actor.Monster!;
        ActorCombatantState created = new();
        Evaluator evaluator = new(_rules, dice);
        int count = Math.Max(1, actor.Count);
        for (int i = 0; i < count; i++)
        {
            string name = count == 1 ? actor.Name : $"{actor.Name} {i + 1}";
            Combatant built = Combatant.FromMonster(_rules, monster, name, evaluator);
            ActorCombatantMember member = new() { Name = name };
            foreach ((string trackId, TrackValue tv) in built.Creature.Tracks)
            {
                member.Tracks[trackId] = new TrackValue { Current = tv.Current, Max = tv.Max };
            }

            foreach ((Definition spell, int left) in built.CastsLeft)
            {
                member.CastsLeft[spell] = left;
            }

            created.Members.Add(member);
        }

        _state.SetActorCombatant(area, actor.Id, created);
        return created;
    }

    private Definition? CombatDefinitionFor(ActiveActor? actor)
    {
        if (actor?.Combat is Definition explicitCombat)
        {
            return explicitCombat;
        }

        return _rules.Definitions.FirstOrDefault(definition => definition.Type == DefinitionTypes.Combat);
    }

    private Definition PrimaryTrackFor(ActiveActor actor)
    {
        if (CombatDefinitionFor(actor) is Definition combatDef)
        {
            return _rules.Reference(combatDef, "$.track");
        }

        return _rules.Tracks.Values.First();
    }

    private bool HasLineOfSightTo(Definition area, int x, int y, AreaLighting? lighting = null, AreaMapVisibility? mapVisibility = null)
    {
        if (IsDarkAtParty())
        {
            return false;
        }

        AreaLighting resolvedLighting = lighting ?? EvaluateLighting(area);
        if (!IsCellVisible(x, y, resolvedLighting))
        {
            return false;
        }

        AreaMapVisibility resolvedFog = mapVisibility ?? EvaluateMapVisibility(area, resolvedLighting);
        if (!resolvedFog.IsVisible(x, y))
        {
            return false;
        }

        if (x == _state.X && y == _state.Y)
        {
            return true;
        }

        AreaMap map = Map(area);
        _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        ActorGrid grid = new(this, area, map, tilemap);
        return GridSearch.CanSee(grid, new GridCell(_state.X, _state.Y), new GridCell(x, y));
    }

    /// <summary>Returns the primary cardinal facing from the party's current position toward <c>(x, y)</c>.</summary>
    public Facing PrimaryDirectionTo(int x, int y)
    {
        int dx = x - _state.X;
        int dy = y - _state.Y;
        if (Math.Abs(dy) >= Math.Abs(dx))
        {
            return dy <= 0 ? Facing.North : Facing.South;
        }

        return dx >= 0 ? Facing.East : Facing.West;
    }

    /// <summary>Returns all living, visible hostile on-map actors in <paramref name="area"/> (or the current area), ordered by proximity.</summary>
    public IReadOnlyList<VisibleHostile> VisibleHostiles(Definition? area = null, AreaLighting? lighting = null, AreaMapVisibility? mapVisibility = null)
    {
        Definition targetArea = area ?? _state.Area;
        AreaLighting resolvedLighting = lighting ?? EvaluateLighting(targetArea);
        AreaMapVisibility resolvedFog = mapVisibility ?? EvaluateMapVisibility(targetArea, resolvedLighting);
        AreaMap areaMap = Map(targetArea);
        Evaluator previewEvaluator = new(_rules, null);
        List<VisibleHostile> list = [];
        foreach (ActiveActor actor in ActorsInArea(targetArea))
        {
            if (actor.Monster is null)
            {
                continue;
            }

            ActorCombatantState? cState = _state.ActorCombatantOf(targetArea, actor.Id);
            if (cState?.Defeated == true)
            {
                continue;
            }

            bool inSight = HasLineOfSightTo(targetArea, actor.X, actor.Y, resolvedLighting, resolvedFog);
            if (!inSight)
            {
                continue;
            }

            Definition primaryTrack = PrimaryTrackFor(actor);
            (int aliveCount, int totalCount, decimal leadHp, decimal leadMaxHp, decimal totalHp, decimal totalMaxHp) =
                ReadHostileVitals(actor, cState, primaryTrack);
            if (aliveCount <= 0)
            {
                continue;
            }

            int dist = Manhattan(_state.X, _state.Y, actor.X, actor.Y);
            Facing dir = PrimaryDirectionTo(actor.X, actor.Y);
            Definition? combatDef = CombatDefinitionFor(actor);
            (bool inMelee, bool inRange, int? bestMember, string? bestVerb) = EvaluatePartyReachability(
                targetArea,
                areaMap,
                dist,
                dir,
                combatDef,
                previewEvaluator);
            list.Add(new VisibleHostile(
                actor,
                dist,
                dir,
                true,
                aliveCount,
                totalCount,
                leadHp,
                leadMaxHp,
                totalHp,
                totalMaxHp,
                primaryTrack.Name,
                inMelee,
                inRange,
                bestMember,
                bestVerb));
        }

        list.Sort((a, b) =>
        {
            int byDist = a.Distance.CompareTo(b.Distance);
            if (byDist != 0)
            {
                return byDist;
            }

            bool aAhead = a.Direction == _state.Facing;
            bool bAhead = b.Direction == _state.Facing;
            if (aAhead != bAhead)
            {
                return aAhead ? -1 : 1;
            }

            return a.Actor.Index.CompareTo(b.Actor.Index);
        });
        return list;
    }

    private (bool InMelee, bool InRange, int? BestMemberIndex, string? BestVerb) EvaluatePartyReachability(
        Definition area,
        AreaMap map,
        int distance,
        Facing direction,
        Definition? combatDef,
        Evaluator evaluator)
    {
        bool meleeEdgeOpen = distance == 1 && CanActorCrossEdge(area, map, _state.X, _state.Y, direction);
        bool inMelee = false;
        bool inRange = false;
        int? bestMeleeMember = null;
        int? bestRangeMember = null;

        bool isPhased = EvaluateClock(area).IsPhased;
        int? readyMeleeMember = null;
        int? readyRangeMember = null;

        for (int memberIndex = 1; memberIndex <= _state.Party.Count; memberIndex++)
        {
            Character member = _state.Party[memberIndex - 1];
            Combatant combatant = BuildPartyCombatant(member, combatDef, evaluator);
            if (combatant.Defeated || IncapacitatingConditionPersistingPastTurnStart(member) is not null)
            {
                continue;
            }

            bool ready = !isPhased || _state.CooldownOf(member) <= 0;
            bool canMelee = CanMemberMeleeOnMap(memberIndex);
            if (meleeEdgeOpen && canMelee && PickWeaponUseForDistance(combatant, rangedOnly: false, distance: 1, evaluator, out _) is not null)
            {
                inMelee = true;
                inRange = true;
                bestMeleeMember ??= memberIndex;
                if (ready)
                {
                    readyMeleeMember ??= memberIndex;
                }
            }
            else if ((distance > 1 || (distance == 1 && !canMelee)) && PickWeaponUseForDistance(combatant, rangedOnly: true, distance: distance, evaluator, out _) is not null)
            {
                inRange = true;
                bestRangeMember ??= memberIndex;
                if (ready)
                {
                    readyRangeMember ??= memberIndex;
                }
            }
        }

        if (inMelee)
        {
            return (true, true, readyMeleeMember ?? bestMeleeMember, "attack");
        }

        if (inRange)
        {
            return (false, true, readyRangeMember ?? bestRangeMember, "shoot");
        }

        return (false, false, null, null);
    }

    private (int Alive, int Total, decimal LeadHp, decimal LeadMaxHp, decimal TotalHp, decimal TotalMaxHp) ReadHostileVitals(
        ActiveActor actor,
        ActorCombatantState? cState,
        Definition primaryTrack)
    {
        if (cState is not null && cState.Members.Count > 0)
        {
            int alive = 0;
            decimal leadHp = 0;
            decimal leadMax = 0;
            decimal totalHp = 0;
            decimal totalMax = 0;
            foreach (ActorCombatantMember member in cState.Members)
            {
                decimal cur = member.Tracks.TryGetValue(primaryTrack.Id, out TrackValue? tv) ? Math.Max(0, tv.Current ?? 0) : 0;
                decimal max = tv?.Max ?? cur;
                totalMax += max;
                if (!member.Defeated)
                {
                    if (alive == 0)
                    {
                        leadHp = cur;
                        leadMax = max;
                    }

                    alive++;
                    totalHp += cur;
                }
            }

            return (alive, cState.Members.Count, leadHp, leadMax, totalHp, totalMax);
        }

        // Read-only fallback before dice initialization (constant expressions only).
        int count = Math.Max(1, actor.Count);
        decimal estHp = 1;
        if (actor.Monster!.Json.TryGetProperty("tracks", out JsonElement tracksEl)
            && tracksEl.TryGetProperty(primaryTrack.Id, out _))
        {
            CompiledExpression expr = _rules.Expression(actor.Monster, $"$.tracks.{primaryTrack.Id}");
            if (!RuleSetBuilder.ContainsDice(expr.Root))
            {
                estHp = Math.Max(1, new Evaluator(_rules, null).Evaluate(expr, null, null).Number);
            }
        }

        return (count, count, estHp, estHp, estHp * count, estHp * count);
    }

    private Combatant BuildPartyCombatant(Character character, Definition? combatDef, Evaluator evaluator)
    {
        Combatant combatant = Combatant.FromCharacter(_rules, character);
        combatant.ConditionRounds.Clear();
        foreach ((Definition condition, decimal rounds) in character.ConditionRounds)
        {
            combatant.ConditionRounds[condition] = rounds;
        }

        combatant.Creature.ConditionValues.Clear();
        foreach ((Definition condition, Dictionary<string, decimal> values) in character.ConditionValues)
        {
            combatant.Creature.ConditionValues[condition] = new Dictionary<string, decimal>(values, StringComparer.Ordinal);
        }

        combatant.Defeated = IsCreatureDefeated(combatant.Creature, combatDef, evaluator);
        return combatant;
    }

    private void SyncCharacterFromCombatant(Character character, Combatant combatant)
    {
        SyncCharacter(character, combatant.Creature);
        character.ConditionRounds.Clear();
        foreach ((Definition condition, decimal rounds) in combatant.ConditionRounds)
        {
            if (character.Conditions.Contains(condition))
            {
                character.ConditionRounds[condition] = rounds;
            }
        }

        character.ConditionValues.Clear();
        foreach ((Definition condition, Dictionary<string, decimal> values) in combatant.Creature.ConditionValues)
        {
            if (character.Conditions.Contains(condition) && values.Count > 0)
            {
                character.ConditionValues[condition] = new Dictionary<string, decimal>(values, StringComparer.Ordinal);
            }
        }
    }

    private Combatant RebuildMonsterCombatant(Definition monster, ActorCombatantMember member)
    {
        Combatant combatant = Combatant.FromMonsterState(_rules, monster, member.Name);
        foreach ((string trackId, TrackValue tv) in member.Tracks)
        {
            combatant.Creature.Tracks[trackId] = new TrackValue { Current = tv.Current, Max = tv.Max };
        }

        combatant.Creature.Conditions.Clear();
        combatant.Creature.Conditions.AddRange(member.Conditions);
        combatant.ConditionRounds.Clear();
        foreach ((Definition condition, decimal rounds) in member.ConditionRounds)
        {
            combatant.ConditionRounds[condition] = rounds;
        }

        combatant.Creature.ConditionValues.Clear();
        foreach ((Definition condition, Dictionary<string, decimal> values) in member.ConditionValues)
        {
            combatant.Creature.ConditionValues[condition] = new Dictionary<string, decimal>(values, StringComparer.Ordinal);
        }

        combatant.CastsLeft.Clear();
        foreach ((Definition spell, int left) in member.CastsLeft)
        {
            combatant.CastsLeft[spell] = left;
        }

        combatant.Defeated = member.Defeated;
        return combatant;
    }

    private void SyncMemberFromCombatant(ActorCombatantMember member, Combatant combatant, Definition? combatDef, Evaluator evaluator)
    {
        member.Tracks.Clear();
        foreach ((string trackId, TrackValue tv) in combatant.Creature.Tracks)
        {
            member.Tracks[trackId] = new TrackValue { Current = tv.Current, Max = tv.Max };
        }

        member.Conditions.Clear();
        member.Conditions.AddRange(combatant.Creature.Conditions);
        member.ConditionRounds.Clear();
        foreach ((Definition condition, decimal rounds) in combatant.ConditionRounds)
        {
            if (member.Conditions.Contains(condition))
            {
                member.ConditionRounds[condition] = rounds;
            }
        }

        member.ConditionValues.Clear();
        foreach ((Definition condition, Dictionary<string, decimal> values) in combatant.Creature.ConditionValues)
        {
            if (member.Conditions.Contains(condition) && values.Count > 0)
            {
                member.ConditionValues[condition] = new Dictionary<string, decimal>(values, StringComparer.Ordinal);
            }
        }

        member.CastsLeft.Clear();
        foreach ((Definition spell, int left) in combatant.CastsLeft)
        {
            member.CastsLeft[spell] = left;
        }

        member.Defeated = combatant.Defeated || IsCreatureDefeated(combatant.Creature, combatDef, evaluator);
    }

    private bool IsCreatureDefeated(Creature creature, Definition? combatDef, Evaluator evaluator)
    {
        if (combatDef is not null)
        {
            return Located(combatDef, "$.defeated", () => evaluator.Evaluate(_rules.Expression(combatDef, "$.defeated"), creature, null).Boolean);
        }

        Definition track = _rules.Tracks.Values.First();
        return evaluator.TrackCurrent(creature, track) <= 0;
    }

    private bool IsCharacterDefeated(Character character, Definition? combatDef, Evaluator evaluator)
    {
        Creature creature = character.ToCreature(character.Name);
        return IsCreatureDefeated(creature, combatDef, evaluator);
    }

    private static bool IsMoveOnlyAction(Definition action)
    {
        if (action.Json.TryGetProperty("check", out _) || action.Json.TryGetProperty("outcomes", out _))
        {
            return false;
        }

        if (!action.Json.TryGetProperty("always", out JsonElement always) || always.GetArrayLength() == 0)
        {
            return false;
        }

        foreach (JsonElement op in always.EnumerateArray())
        {
            if (op.GetProperty("op").GetString() != "move")
            {
                return false;
            }
        }

        return true;
    }

    private static bool TargetsEnemy(Definition action)
    {
        string target = action.Json.TryGetProperty("target", out JsonElement targetEl)
            ? targetEl.GetString()!
            : "enemy";
        return target is "enemy" or "all_enemies" or "enemy_group";
    }

    private static bool HasCombatTurnCondition(IReadOnlyList<Definition> conditions, IReadOnlyDictionary<Definition, decimal> rounds)
    {
        if (rounds.Count > 0)
        {
            return true;
        }

        foreach (Definition condition in conditions)
        {
            if (condition.Json.TryGetProperty("each_turn", out _) || condition.Json.TryGetProperty("end_of_turn", out _))
            {
                return true;
            }
        }

        return false;
    }

    private static void EmitCombatFacts(IReadOnlyList<CombatFact> combatFacts, List<PlayFact> facts)
    {
        foreach (CombatFact fact in combatFacts)
        {
            facts.Add(new TextFact(fact.Describe()) { Rolls = fact.Rolls });
        }
    }

    private decimal ActionRange(UseOption use, Creature actor, Creature? target, Evaluator evaluator)
    {
        if (!use.Action.Json.TryGetProperty("range", out _))
        {
            return 1;
        }

        Scope scope = new(actor, target, Use: use.Parameters);
        return Math.Max(1, Located(use.Action, "$.range", () => evaluator.Evaluate(_rules.Expression(use.Action, "$.range"), scope).Number));
    }

    private bool TryResolveHostileTarget(
        string? targetToken,
        IReadOnlyList<VisibleHostile> visible,
        out VisibleHostile? chosen,
        out string? refusal)
    {
        chosen = null;
        refusal = null;

        if (visible.Count == 0)
        {
            refusal = "there are no visible hostile targets here.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetToken))
        {
            chosen = visible[0];
            return true;
        }

        string trimmed = targetToken.Trim();
        string lower = trimmed.ToLowerInvariant();
        if (lower is "ahead" or "forward")
        {
            chosen = visible.FirstOrDefault(h => h.Direction == _state.Facing);
            if (chosen is not null)
            {
                return true;
            }

            refusal = $"there is no visible hostile {Facings.Name(_state.Facing)}.";
            return false;
        }

        if (Facings.TryParse(lower, out Facing dir))
        {
            chosen = visible.FirstOrDefault(h => h.Direction == dir);
            if (chosen is not null)
            {
                return true;
            }

            refusal = $"there is no visible hostile {Facings.Name(dir)}.";
            return false;
        }

        chosen = visible.FirstOrDefault(h => string.Equals(h.Actor.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? visible.FirstOrDefault(h => h.Actor.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            ?? visible.FirstOrDefault(h => h.Actor.Id.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));
        if (chosen is not null)
        {
            return true;
        }

        string available = string.Join(", ", visible.Select(h => $"{h.Actor.Name} ({h.Actor.Id})"));
        refusal = $"no visible hostile matches '{trimmed}'. Visible: {available}.";
        return false;
    }

    private UseOption? PickWeaponUseForDistance(
        Combatant combatant,
        bool rangedOnly,
        int distance,
        Evaluator evaluator,
        out decimal maxRangeFound)
    {
        maxRangeFound = 0;
        UseOption? bestReach = null;
        decimal bestReachRange = 0;
        foreach (UseOption use in combatant.Uses)
        {
            if (use.Spell is not null || use.ItemKey is not null)
            {
                continue;
            }

            if (IsMoveOnlyAction(use.Action) || !TargetsEnemy(use.Action))
            {
                continue;
            }

            decimal range = ActionRange(use, combatant.Creature, null, evaluator);
            if (rangedOnly && range <= 1)
            {
                continue;
            }

            if (range > maxRangeFound)
            {
                maxRangeFound = range;
            }

            if (distance <= range)
            {
                if (bestReach is null)
                {
                    bestReach = use;
                    bestReachRange = range;
                }
                else if (distance == 1 && range == 1 && bestReachRange > 1)
                {
                    // Prefer melee weapon at point-blank range when not forced ranged.
                    bestReach = use;
                    bestReachRange = range;
                }
                else if (distance > 1 && range > bestReachRange)
                {
                    bestReach = use;
                    bestReachRange = range;
                }
            }
        }

        return bestReach;
    }

    private static Definition? IncapacitatingConditionPersistingPastTurnStart(Character character)
    {
        foreach (Definition condition in character.Conditions)
        {
            if (!condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) || !prevents.GetBoolean())
            {
                continue;
            }

            bool endsAtStart = condition.Json.TryGetProperty("rounds_end", out JsonElement endEl)
                && endEl.GetString() == "turn_start";
            if (endsAtStart && character.ConditionRounds.TryGetValue(condition, out decimal rounds) && rounds <= 1)
            {
                continue;
            }

            return condition;
        }

        return null;
    }

    private (bool CanAct, bool Defeated, HashSet<Definition> AppliedThisTurn) BeginPartyMemberTurn(
        int memberIndex,
        Definition combatDef,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Evaluator evaluator = new(_rules, dice);
        List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
        Combatant member = partySide[memberIndex - 1];
        if (member.Defeated)
        {
            return (false, true, []);
        }

        (bool canAct, IReadOnlyList<CombatFact> startFacts) = CombatRunner.BeginOnMapTurn(
            _rules,
            combatDef,
            member,
            partySide,
            [],
            dice);
        EmitCombatFacts(startFacts, facts);
        for (int i = 0; i < _state.Party.Count; i++)
        {
            SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
        }

        bool defeated = member.Defeated || IsCharacterDefeated(_state.Party[memberIndex - 1], combatDef, evaluator);
        HashSet<Definition> appliedThisTurn = [.. member.AppliedThisTurn];
        if (!_state.Ended && LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }

        return (canAct && !defeated, defeated, appliedThisTurn);
    }

    private void FinishPartyMemberTurn(
        int memberIndex,
        Definition combatDef,
        IReadOnlySet<Definition>? appliedThisTurn,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (_state.Ended || IsAwaitingInput() || memberIndex < 1 || memberIndex > _state.Party.Count)
        {
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
        Combatant member = partySide[memberIndex - 1];
        if (member.Defeated)
        {
            return;
        }

        if (appliedThisTurn is not null)
        {
            foreach (Definition cond in appliedThisTurn)
            {
                member.AppliedThisTurn.Add(cond);
            }
        }

        IReadOnlyList<CombatFact> endFacts = CombatRunner.FinishOnMapTurn(
            _rules,
            combatDef,
            member,
            partySide,
            [],
            dice);
        EmitCombatFacts(endFacts, facts);
        for (int i = 0; i < _state.Party.Count; i++)
        {
            SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
        }

        if (!_state.Ended && LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }
    }

    private void AttackOnMap(int memberIndex, bool rangedOnly, string? targetToken, DiceRoller dice, List<PlayFact> facts)
    {
        if (!TryPartyMember(memberIndex, rangedOnly ? "shoot" : "attack", out Character attacker, facts))
        {
            return;
        }

        IReadOnlyList<VisibleHostile> visible = VisibleHostiles();
        if (!TryResolveHostileTarget(targetToken, visible, out VisibleHostile? target, out string? refusal))
        {
            facts.Add(new RefusedFact(refusal!));
            return;
        }

        Definition? combatDef = CombatDefinitionFor(target!.Actor);
        if (combatDef is null)
        {
            facts.Add(new RefusedFact("this ruleset has no combat definition to resolve on-map attacks."));
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        Combatant attackerCombatant = BuildPartyCombatant(attacker, combatDef, evaluator);
        if (attackerCombatant.Defeated)
        {
            facts.Add(new RefusedFact($"{attacker.Name} is unable to fight."));
            return;
        }

        if (IncapacitatingConditionPersistingPastTurnStart(attacker) is Definition preventing)
        {
            facts.Add(new RefusedFact($"{attacker.Name} cannot act while {preventing.Name.ToLowerInvariant()}."));
            return;
        }

        AreaClock clock = EvaluateClock(_state.Area);
        if (clock.IsPhased && _state.CooldownOf(attacker) is int cooldown && cooldown > 0)
        {
            facts.Add(new RefusedFact($"{attacker.Name} is recovering ({cooldown} {(cooldown == 1 ? "tick" : "ticks")} left)."));
            return;
        }

        bool backRowRangedOnly = rangedOnly || (target.Distance == 1 && !CanMemberMeleeOnMap(memberIndex));
        UseOption? chosenUse = PickWeaponUseForDistance(attackerCombatant, backRowRangedOnly, target.Distance, evaluator, out decimal maxRange);
        if (chosenUse is null)
        {
            if (!rangedOnly && target.Distance == 1 && !CanMemberMeleeOnMap(memberIndex))
            {
                facts.Add(new RefusedFact($"{attacker.Name} is in the back row (front row: 1–{FrontRowSize()}); use shoot, cast, or reorder to bring them forward."));
            }
            else if (rangedOnly && maxRange <= 1)
            {
                facts.Add(new RefusedFact($"{attacker.Name} has no ranged weapon equipped."));
            }
            else
            {
                facts.Add(new RefusedFact($"{target.Actor.Name} is out of range (distance {target.Distance}, max range {maxRange}). Move closer or use a ranged weapon or spell."));
            }

            return;
        }

        if (target.Distance == 1 && !CanActorCrossEdge(_state.Area, Map(_state.Area), _state.X, _state.Y, target.Direction))
        {
            facts.Add(new RefusedFact($"a barrier blocks melee attacks against {target.Actor.Name}."));
            return;
        }

        (bool canAct, bool defeated, HashSet<Definition> appliedThisTurn) = BeginPartyMemberTurn(memberIndex, combatDef, dice, facts);
        HashSet<string> provoked = [];
        if (canAct && !defeated && !_state.Ended && !IsAwaitingInput())
        {
            provoked.Add(target.Actor.Id);
            if (clock.IsPhased)
            {
                _state.SetCooldown(attacker, clock.PartyCooldownTicks);
                bool launched = target.Distance > 1 && TrySpawnCorridorProjectile(
                    _state.X,
                    _state.Y,
                    target.Actor.X,
                    target.Actor.Y,
                    fromParty: true,
                    attacker.Name,
                    chosenUse,
                    (int)Math.Max(target.Distance, maxRange),
                    shooterCharacter: attacker,
                    shooterActorId: null,
                    shooterMemberSlot: null,
                    shooterMonster: null,
                    dice,
                    facts);
                if (!launched)
                {
                    ExecutePlayerActionAgainstHostile(memberIndex, chosenUse, target.Actor, combatDef, appliedThisTurn, dice, facts);
                }
            }
            else
            {
                ExecutePlayerActionAgainstHostile(memberIndex, chosenUse, target.Actor, combatDef, appliedThisTurn, dice, facts);
            }
        }

        if (!defeated && !_state.Ended && !IsAwaitingInput())
        {
            FinishPartyMemberTurn(memberIndex, combatDef, appliedThisTurn, dice, facts);
        }

        if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
        {
            TickPartyRoundConditions(combatDef, dice, facts, skipMemberIndex: memberIndex);
        }

        if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
        {
            ResolveHostileActorTurns(provoked, dice, facts);
        }
    }

    private void QuickFightOnMap(string? targetToken, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<VisibleHostile> initialVisible = VisibleHostiles();
        if (initialVisible.Count == 0)
        {
            facts.Add(new RefusedFact("there are no visible hostile targets here."));
            return;
        }

        if (!string.IsNullOrWhiteSpace(targetToken)
            && !TryResolveHostileTarget(targetToken, initialVisible, out _, out string? targetRefusal))
        {
            facts.Add(new RefusedFact(targetRefusal!));
            return;
        }

        Definition? defaultCombat = CombatDefinitionFor(initialVisible[0].Actor);
        if (defaultCombat is null)
        {
            facts.Add(new RefusedFact("this ruleset has no combat definition to resolve on-map attacks."));
            return;
        }

        AreaClock clock = EvaluateClock(_state.Area);
        Evaluator previewEvaluator = new(_rules, null);
        bool anyCanReach = false;
        bool anyReadyCanReach = false;
        bool anyIncapacitated = false;
        for (int memberIndex = 1; memberIndex <= _state.Party.Count; memberIndex++)
        {
            Character member = _state.Party[memberIndex - 1];
            Combatant preview = BuildPartyCombatant(member, defaultCombat, previewEvaluator);
            if (preview.Defeated)
            {
                continue;
            }

            if (CombatRunner.PreventingActionCondition(preview.Creature) is not null)
            {
                anyIncapacitated = true;
            }

            if (PickQuickTarget(memberIndex, preview, targetToken, initialVisible, previewEvaluator) is not null)
            {
                anyCanReach = true;
                if (!clock.IsPhased || _state.CooldownOf(member) <= 0)
                {
                    anyReadyCanReach = true;
                }
            }
        }

        if (!anyCanReach && !anyIncapacitated)
        {
            facts.Add(new RefusedFact("no party member can reach a visible hostile target. Move closer or cast a ranged spell."));
            return;
        }

        if (clock.IsPhased && anyCanReach && !anyReadyCanReach)
        {
            facts.Add(new RefusedFact("all party members are recovering; wait a tick."));
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        HashSet<string> provoked = [];

        for (int memberIndex = 1; memberIndex <= _state.Party.Count; memberIndex++)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            Character attacker = _state.Party[memberIndex - 1];
            if (IsCharacterDefeated(attacker, defaultCombat, evaluator))
            {
                continue;
            }

            if (clock.IsPhased && _state.CooldownOf(attacker) > 0)
            {
                continue;
            }

            IReadOnlyList<VisibleHostile> currentVisible = VisibleHostiles();
            Definition memberCombat = currentVisible.Count > 0
                ? (CombatDefinitionFor(currentVisible[0].Actor) ?? defaultCombat)
                : defaultCombat;

            (bool canAct, bool defeated, HashSet<Definition> appliedThisTurn) = BeginPartyMemberTurn(memberIndex, memberCombat, dice, facts);
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            if (canAct && !defeated && currentVisible.Count > 0)
            {
                Combatant attackerCombatant = BuildPartyCombatant(_state.Party[memberIndex - 1], memberCombat, evaluator);
                if (PickQuickTarget(memberIndex, attackerCombatant, targetToken, currentVisible, evaluator) is (VisibleHostile target, UseOption chosenUse))
                {
                    provoked.Add(target.Actor.Id);
                    Definition targetCombat = CombatDefinitionFor(target.Actor) ?? memberCombat;
                    if (clock.IsPhased)
                    {
                        _state.SetCooldown(attacker, clock.PartyCooldownTicks);
                        int maxRange = (int)Math.Max(target.Distance, ActionRange(chosenUse, attackerCombatant.Creature, null, evaluator));
                        bool launched = target.Distance > 1 && TrySpawnCorridorProjectile(
                            _state.X,
                            _state.Y,
                            target.Actor.X,
                            target.Actor.Y,
                            fromParty: true,
                            attacker.Name,
                            chosenUse,
                            maxRange,
                            shooterCharacter: attacker,
                            shooterActorId: null,
                            shooterMemberSlot: null,
                            shooterMonster: null,
                            dice,
                            facts);
                        if (!launched)
                        {
                            ExecutePlayerActionAgainstHostile(memberIndex, chosenUse, target.Actor, targetCombat, appliedThisTurn, dice, facts);
                        }
                    }
                    else
                    {
                        ExecutePlayerActionAgainstHostile(memberIndex, chosenUse, target.Actor, targetCombat, appliedThisTurn, dice, facts);
                    }
                }
            }

            if (!defeated && !_state.Ended && !IsAwaitingInput())
            {
                FinishPartyMemberTurn(memberIndex, memberCombat, appliedThisTurn, dice, facts);
            }
        }

        if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
        {
            ResolveHostileActorTurns(provoked, dice, facts);
        }
    }

    private (VisibleHostile Target, UseOption Use)? PickQuickTarget(
        int memberIndex,
        Combatant attackerCombatant,
        string? targetToken,
        IReadOnlyList<VisibleHostile> visible,
        Evaluator evaluator)
    {
        bool canMelee = CanMemberMeleeOnMap(memberIndex);
        if (!string.IsNullOrWhiteSpace(targetToken))
        {
            if (TryResolveHostileTarget(targetToken, visible, out VisibleHostile? explicitTarget, out _))
            {
                bool edgeOk = explicitTarget!.Distance > 1
                    || CanActorCrossEdge(_state.Area, Map(_state.Area), _state.X, _state.Y, explicitTarget.Direction);
                if (edgeOk)
                {
                    UseOption? chosenUse = PickWeaponUseForDistance(attackerCombatant, rangedOnly: explicitTarget.Distance > 1 || !canMelee, explicitTarget.Distance, evaluator, out _);
                    if (chosenUse is not null)
                    {
                        return (explicitTarget, chosenUse);
                    }
                }
            }

            return null;
        }

        foreach (VisibleHostile candidate in visible)
        {
            if (candidate.Distance == 1 && !CanActorCrossEdge(_state.Area, Map(_state.Area), _state.X, _state.Y, candidate.Direction))
            {
                continue;
            }

            UseOption? use = PickWeaponUseForDistance(attackerCombatant, rangedOnly: candidate.Distance > 1 || !canMelee, candidate.Distance, evaluator, out _);
            if (use is not null)
            {
                return (candidate, use);
            }
        }

        return null;
    }

    private bool TryCastOnMapSpell(
        int memberIndex,
        Character caster,
        Definition spell,
        string? targetToken,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (!spell.Json.TryGetProperty("effect", out _))
        {
            return false;
        }

        IReadOnlyList<VisibleHostile> visible = VisibleHostiles();
        if (visible.Count == 0)
        {
            return false;
        }

        Combatant previewCombatant = Combatant.FromCharacter(_rules, caster);
        UseOption? spellUse = previewCombatant.Uses.FirstOrDefault(u => u.Spell == spell);
        if (spellUse is null || !TargetsEnemy(spellUse.Action))
        {
            return false;
        }

        if (FieldSpellProblem(caster, spell) is string problem)
        {
            facts.Add(new RefusedFact(problem));
            return true;
        }

        if (!TryResolveHostileTarget(targetToken, visible, out VisibleHostile? target, out string? refusal))
        {
            facts.Add(new RefusedFact(refusal!));
            return true;
        }

        Definition? combatDef = CombatDefinitionFor(target!.Actor);
        if (combatDef is null)
        {
            facts.Add(new RefusedFact("this ruleset has no combat definition to resolve offensive spells."));
            return true;
        }

        Evaluator evaluator = new(_rules, dice);
        Combatant casterCombatant = BuildPartyCombatant(caster, combatDef, evaluator);
        if (casterCombatant.Defeated)
        {
            facts.Add(new RefusedFact($"{caster.Name} is unable to cast."));
            return true;
        }

        if (IncapacitatingConditionPersistingPastTurnStart(caster) is Definition preventing)
        {
            facts.Add(new RefusedFact($"{caster.Name} cannot act while {preventing.Name.ToLowerInvariant()}."));
            return true;
        }

        AreaClock clock = EvaluateClock(_state.Area);
        if (clock.IsPhased && _state.CooldownOf(caster) is int spellCd && spellCd > 0)
        {
            facts.Add(new RefusedFact($"{caster.Name} is recovering ({spellCd} {(spellCd == 1 ? "tick" : "ticks")} left)."));
            return true;
        }

        decimal range = ActionRange(spellUse, casterCombatant.Creature, null, evaluator);
        if (target.Distance > range)
        {
            facts.Add(new RefusedFact($"{target.Actor.Name} is out of range for {spell.Name} (distance {target.Distance}, max range {range})."));
            return true;
        }

        (bool canAct, bool defeated, HashSet<Definition> appliedThisTurn) = BeginPartyMemberTurn(memberIndex, combatDef, dice, facts);
        HashSet<string> provoked = [];
        if (canAct && !defeated && !_state.Ended && !IsAwaitingInput())
        {
            // Spend spell costs (track costs + prepared/slot tracking) just like field spells,
            // using post-start-of-turn character state.
            Combatant liveCasterCombatant = BuildPartyCombatant(caster, combatDef, evaluator);
            Creature casterCreature = liveCasterCombatant.Creature;
            if (spell.Json.TryGetProperty("cost", out JsonElement cost))
            {
                foreach (JsonProperty entry in cost.EnumerateObject())
                {
                    Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
                    decimal price = Math.Max(0, Located(spell, $"$.cost.{entry.Name}", () =>
                        evaluator.Evaluate(_rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
                    if (price > 0)
                    {
                        TrackOperations.Damage(evaluator, casterCreature, track, price);
                    }
                }
            }

            if (CharacterRules.NeedsPreparing(_rules, caster, spell))
            {
                List<Definition> preparedLeft = CharacterRules.PreparedLeft(_rules, caster);
                preparedLeft.Remove(spell);
                caster.Prepared = preparedLeft;
            }

            SyncCharacterFromCombatant(caster, liveCasterCombatant);
            RecordSpellSkillPractice(caster, spell, dice, facts);

            provoked.Add(target.Actor.Id);
            if (clock.IsPhased)
            {
                _state.SetCooldown(caster, clock.PartyCooldownTicks);
                string targetMode = spellUse.Action.Json.TryGetProperty("target", out JsonElement tm) ? tm.GetString()! : "enemy";
                bool launched = target.Distance > 1
                    && targetMode == "enemy"
                    && TrySpawnCorridorProjectile(
                        _state.X,
                        _state.Y,
                        target.Actor.X,
                        target.Actor.Y,
                        fromParty: true,
                        caster.Name,
                        spellUse,
                        (int)Math.Max(target.Distance, range),
                        shooterCharacter: caster,
                        shooterActorId: null,
                        shooterMemberSlot: null,
                        shooterMonster: null,
                        dice,
                        facts);
                if (!launched)
                {
                    ExecutePlayerActionAgainstHostile(memberIndex, spellUse, target.Actor, combatDef, appliedThisTurn, dice, facts);
                }
            }
            else
            {
                ExecutePlayerActionAgainstHostile(memberIndex, spellUse, target.Actor, combatDef, appliedThisTurn, dice, facts);
            }
        }

        if (!defeated && !_state.Ended && !IsAwaitingInput())
        {
            FinishPartyMemberTurn(memberIndex, combatDef, appliedThisTurn, dice, facts);
        }

        if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
        {
            TickPartyRoundConditions(combatDef, dice, facts, skipMemberIndex: memberIndex);
        }

        if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
        {
            ResolveHostileActorTurns(provoked, dice, facts);
        }

        return true;
    }

    private void ExecutePlayerActionAgainstHostile(
        int memberIndex,
        UseOption use,
        ActiveActor hostileActor,
        Definition combatDef,
        HashSet<Definition> appliedThisTurn,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        ActorCombatantState cState = EnsureHostileState(_state.Area, hostileActor, dice);
        if (cState.Members.All(m => m.Defeated))
        {
            cState.Defeated = true;
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
        List<Combatant> enemySide = cState.Members.Select(m => RebuildMonsterCombatant(hostileActor.Monster!, m)).ToList();
        Combatant attackerCombatant = partySide[memberIndex - 1];
        foreach (Definition cond in appliedThisTurn)
        {
            attackerCombatant.AppliedThisTurn.Add(cond);
        }

        IReadOnlyList<CombatFact> combatFacts = CombatRunner.ExecuteOnMapAction(
            _rules,
            combatDef,
            attackerCombatant,
            use,
            explicitTargets: null,
            partySide,
            enemySide,
            dice);

        foreach (Definition cond in attackerCombatant.AppliedThisTurn)
        {
            appliedThisTurn.Add(cond);
        }

        for (int i = 0; i < _state.Party.Count; i++)
        {
            SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
        }

        for (int i = 0; i < cState.Members.Count; i++)
        {
            SyncMemberFromCombatant(cState.Members[i], enemySide[i], combatDef, evaluator);
        }

        if (combatFacts.Count == 0)
        {
            facts.Add(new TextFact($"{use.Name} has no valid target among {hostileActor.Name}."));
        }
        else
        {
            EmitCombatFacts(combatFacts, facts);
        }

        if (cState.Members.All(m => m.Defeated))
        {
            cState.Defeated = true;
            HandleHostilePackDefeated(hostileActor, cState, combatDef, dice, facts);
        }

        if (!_state.Ended && LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }
    }

    private void TickPartyRoundConditions(Definition combatDef, DiceRoller dice, List<PlayFact> facts, int? skipMemberIndex = null)
    {
        if (_state.Party.Count == 0)
        {
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        bool anyToTick = false;
        for (int i = 0; i < _state.Party.Count; i++)
        {
            if (skipMemberIndex == i + 1)
            {
                continue;
            }

            Character member = _state.Party[i];
            if (!IsCharacterDefeated(member, combatDef, evaluator) && HasCombatTurnCondition(member.Conditions, member.ConditionRounds))
            {
                anyToTick = true;
                break;
            }
        }

        if (!anyToTick)
        {
            return;
        }

        List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
        List<Combatant> emptyEnemies = [];
        for (int i = 0; i < partySide.Count; i++)
        {
            if (skipMemberIndex == i + 1)
            {
                continue;
            }

            Combatant member = partySide[i];
            if (member.Defeated || !HasCombatTurnCondition(member.Creature.Conditions, member.ConditionRounds))
            {
                continue;
            }

            (_, IReadOnlyList<CombatFact> startFacts) = CombatRunner.BeginOnMapTurn(_rules, combatDef, member, partySide, emptyEnemies, dice);
            EmitCombatFacts(startFacts, facts);
            if (!member.Defeated)
            {
                IReadOnlyList<CombatFact> endFacts = CombatRunner.FinishOnMapTurn(_rules, combatDef, member, partySide, emptyEnemies, dice);
                EmitCombatFacts(endFacts, facts);
            }
        }

        for (int i = 0; i < _state.Party.Count; i++)
        {
            SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
        }

        if (LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }
    }

    private void HandleHostilePackDefeated(
        ActiveActor hostileActor,
        ActorCombatantState cState,
        Definition? combatDef,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Definition monster = hostileActor.Monster!;
        Evaluator evaluator = new(_rules, dice);

        if (monster.Json.TryGetProperty("xp", out JsonElement xpEl))
        {
            decimal totalXp = xpEl.GetDecimal() * cState.Members.Count;
            if (totalXp > 0)
            {
                List<bool> survivors = _state.Party.Select(c => !IsCharacterDefeated(c, combatDef, evaluator)).ToList();
                Award(monster, "$.xp", totalXp, false, survivors, dice, facts);
            }
        }

        if (monster.Json.TryGetProperty("loot_table", out _))
        {
            Definition table = _rules.Reference(monster, "$.loot_table");
            List<Definition> tables = Enumerable.Repeat(table, cState.Members.Count).ToList();
            RollLootTables(tables, dice, facts);
        }

        if (hostileActor.OnDefeat is Definition onDefeat)
        {
            RunChain(onDefeat, dice, facts);
            EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
        }

        SyncWeightedTriggers(_state.Area, dice, facts);
    }

    private void ResolveHostileActorTurns(HashSet<string> provokedActorIds, DiceRoller dice, List<PlayFact> facts)
    {
        AreaMap map = Map(_state.Area);
        _rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap);
        ActorGrid grid = new(this, _state.Area, map, tilemap);
        IReadOnlyList<ActiveActor> allActors = ActorsInArea();
        CellOccupancy occupied = new((_state.X, _state.Y), MaxActorsPerCell(_state.Area));
        foreach (ActiveActor actor in allActors)
        {
            occupied.Add(actor.X, actor.Y);
        }

        AdvanceHostileActors(grid, map, tilemap, occupied, provokedActorIds, allowNonAggroMovement: false, dice, facts);
        SyncWeightedTriggers(_state.Area, dice, facts);
    }

    private void AdvanceHostileActors(
        ActorGrid grid,
        AreaMap map,
        ResolvedTilemap? tilemap,
        CellOccupancy occupied,
        HashSet<string> provokedActorIds,
        bool allowNonAggroMovement,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        AreaLighting lighting = EvaluateLighting();
        AreaMapVisibility mapVisibility = EvaluateMapVisibility(_state.Area, lighting);
        Evaluator evaluator = new(_rules, dice);

        if (allowNonAggroMovement && CombatDefinitionFor(null) is Definition defaultCombat)
        {
            TickPartyRoundConditions(defaultCombat, dice, facts);
            if (_state.Ended || IsAwaitingInput())
            {
                return;
            }
        }

        foreach (ActiveActor actor in ActorsInArea())
        {
            if (actor.Monster is null || _state.Ended || IsAwaitingInput())
            {
                continue;
            }

            ActorCombatantState cState = EnsureHostileState(_state.Area, actor, dice);
            if (cState.Defeated)
            {
                continue;
            }

            if (cState.Members.All(m => m.Defeated))
            {
                cState.Defeated = true;
                continue;
            }

            Definition? combatDef = CombatDefinitionFor(actor);
            if (combatDef is null)
            {
                continue;
            }

            int dist = Manhattan(_state.X, _state.Y, actor.X, actor.Y);
            bool inSight = HasLineOfSightTo(_state.Area, actor.X, actor.Y, lighting, mapVisibility);
            int aggroRange = actor.AggroRange ?? actor.ChaseRange ?? DefaultHostileAggroRange;
            bool engaged = (inSight && dist <= aggroRange) || provokedActorIds.Contains(actor.Id);
            bool hasTimedOrPeriodic = cState.Members.Any(m => !m.Defeated && HasCombatTurnCondition(m.Conditions, m.ConditionRounds));

            if (!engaged && !allowNonAggroMovement && !hasTimedOrPeriodic)
            {
                continue;
            }

            List<Combatant> partySide = _state.Party.Select(c => BuildPartyCombatant(c, combatDef, evaluator)).ToList();
            List<Combatant> enemySide = cState.Members.Select(m => RebuildMonsterCombatant(actor.Monster, m)).ToList();
            bool[] wasAliveAtStart = enemySide.Select(m => !m.Defeated).ToArray();
            bool[] canAct = new bool[enemySide.Count];

            // Start-of-turn conditions (`rounds_end: "turn_start"`, `each_turn`, `prevents_actions`).
            for (int i = 0; i < enemySide.Count; i++)
            {
                if (!wasAliveAtStart[i])
                {
                    continue;
                }

                (bool memberCanAct, IReadOnlyList<CombatFact> startFacts) = CombatRunner.BeginOnMapTurn(
                    _rules,
                    combatDef,
                    enemySide[i],
                    partySide,
                    enemySide,
                    dice);
                EmitCombatFacts(startFacts, facts);
                canAct[i] = memberCanAct && !enemySide[i].Defeated;
            }

            (int curX, int curY) = (actor.X, actor.Y);
            for (int i = 0; i < cState.Members.Count; i++)
            {
                SyncMemberFromCombatant(cState.Members[i], enemySide[i], combatDef, evaluator);
            }

            if (cState.Members.All(m => m.Defeated))
            {
                cState.Defeated = true;
                occupied.Remove(curX, curY);
                HandleHostilePackDefeated(actor, cState, combatDef, dice, facts);
                continue;
            }

            bool anyCanAct = canAct.Any(flag => flag);
            if (engaged)
            {
                Facing dirFromParty = PrimaryDirectionTo(actor.X, actor.Y);
                bool meleeReachable = dist == 1 && CanActorCrossEdge(_state.Area, map, actor.X, actor.Y, Facings.Turn(dirFromParty, 2));

                bool anyAttacked = false;
                for (int i = 0; i < enemySide.Count; i++)
                {
                    if (!canAct[i] || enemySide[i].Defeated)
                    {
                        continue;
                    }

                    List<Combatant> livingParty = partySide.Where(p => !p.Defeated).ToList();
                    if (livingParty.Count == 0)
                    {
                        break;
                    }

                    UseOption? use = PickMonsterUseForDistance(enemySide[i], meleeReachable ? 1 : dist, inSight, meleeReachable, evaluator);
                    if (use is null)
                    {
                        continue;
                    }

                    anyAttacked = true;
                    if (use.Spell is Definition monsterSpell)
                    {
                        enemySide[i].Cast(monsterSpell);
                    }

                    string actionTarget = use.Action.Json.TryGetProperty("target", out JsonElement tEl) ? tEl.GetString()! : "enemy";
                    IReadOnlyList<Combatant>? explicitTargets = actionTarget is "all_enemies" or "enemy_group"
                        || use.Action.Json.TryGetProperty("max_targets", out _)
                        ? null
                        : [livingParty.Count == 1 ? livingParty[0] : livingParty[(int)dice.Roll(1, livingParty.Count) - 1]];

                    IReadOnlyList<CombatFact> attackFacts = CombatRunner.ExecuteOnMapAction(
                        _rules,
                        combatDef,
                        enemySide[i],
                        use,
                        explicitTargets,
                        partySide,
                        enemySide,
                        dice);
                    EmitCombatFacts(attackFacts, facts);
                }

                if (!anyAttacked && anyCanAct && dist > 1 && actor.Movement != "still")
                {
                    // Move 1 step closer toward the party without double-attacking on the same turn.
                    List<(int X, int Y)> goals = [];
                    foreach (Facing dir in Enum.GetValues<Facing>())
                    {
                        (int ax, int ay) = map.StepFrom(_state.X, _state.Y, dir);
                        if (map.Contains(ax, ay)
                            && !occupied.IsBlocked(ax, ay)
                            && CanActorCrossEdge(_state.Area, map, ax, ay, Facings.Turn(dir, 2)))
                        {
                            goals.Add((ax, ay));
                        }
                    }

                    (int nx, int ny)? step = goals.Count == 0 ? null : StepActorToward(grid, (actor.X, actor.Y), goals, occupied);
                    if (step is (int tx, int ty) && !occupied.IsBlocked(tx, ty))
                    {
                        occupied.Move((curX, curY), (tx, ty));
                        (curX, curY) = (tx, ty);
                        _state.SetActorPosition(_state.Area, actor.Id, tx, ty);
                    }
                }
            }
            else if (allowNonAggroMovement && anyCanAct)
            {
                (int nx, int ny)? idleStep = actor.Movement switch
                {
                    "wander" => StepWanderingActor(actor, map, tilemap, grid, occupied, dice),
                    "patrol" => StepPatrollingActor(actor, grid, occupied),
                    _ => null,
                };
                if (idleStep is (int ix, int iy) && !occupied.IsBlocked(ix, iy))
                {
                    occupied.Move((curX, curY), (ix, iy));
                    (curX, curY) = (ix, iy);
                    _state.SetActorPosition(_state.Area, actor.Id, ix, iy);
                }
            }

            // End-of-turn conditions (`end_of_turn` and round duration countdown).
            for (int i = 0; i < enemySide.Count; i++)
            {
                if (!wasAliveAtStart[i] || enemySide[i].Defeated)
                {
                    continue;
                }

                IReadOnlyList<CombatFact> endFacts = CombatRunner.FinishOnMapTurn(
                    _rules,
                    combatDef,
                    enemySide[i],
                    partySide,
                    enemySide,
                    dice);
                EmitCombatFacts(endFacts, facts);
            }

            for (int i = 0; i < _state.Party.Count; i++)
            {
                SyncCharacterFromCombatant(_state.Party[i], partySide[i]);
            }

            for (int i = 0; i < cState.Members.Count; i++)
            {
                SyncMemberFromCombatant(cState.Members[i], enemySide[i], combatDef, evaluator);
            }

            if (cState.Members.All(m => m.Defeated))
            {
                cState.Defeated = true;
                occupied.Remove(curX, curY);
                HandleHostilePackDefeated(actor, cState, combatDef, dice, facts);
                continue;
            }

            if (LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
            {
                HandleOnMapPartyDefeat(dice, facts);
                return;
            }
        }
    }

    private UseOption? PickMonsterUseForDistance(
        Combatant monsterCombatant,
        int distance,
        bool inSight,
        bool meleeReachable,
        Evaluator evaluator)
    {
        if (distance > 1 && !inSight)
        {
            return null;
        }

        if (distance == 1 && !meleeReachable)
        {
            return null;
        }

        foreach (UseOption use in monsterCombatant.Uses)
        {
            if (IsMoveOnlyAction(use.Action) || !TargetsEnemy(use.Action))
            {
                continue;
            }

            if (use.Spell is Definition spell && !monsterCombatant.CanCast(spell))
            {
                continue;
            }

            decimal range = ActionRange(use, monsterCombatant.Creature, null, evaluator);
            if (distance <= range)
            {
                return use;
            }
        }

        return null;
    }

    private List<int> LivingPartyMemberIndices(Definition? combatDef, Evaluator evaluator)
    {
        List<int> alive = [];
        for (int i = 0; i < _state.Party.Count; i++)
        {
            if (!IsCharacterDefeated(_state.Party[i], combatDef, evaluator))
            {
                alive.Add(i + 1);
            }
        }

        return alive;
    }

    private void HandleOnMapPartyDefeat(DiceRoller dice, List<PlayFact> facts)
    {
        _state.PendingLootTables.Clear();
        _state.PendingEvents.Clear();
        if (_state.Campaign.Json.TryGetProperty("wipe", out JsonElement wipe))
        {
            Definition strandedArea = _state.Area;
            int sx = _state.X;
            int sy = _state.Y;
            List<string> fallen = [];
            foreach (Character character in _state.Party)
            {
                _state.Stranded.Add(new StrandedCharacter(character, strandedArea, sx, sy));
                fallen.Add(character.Name);
            }

            _state.Party.Clear();
            facts.Add(new StrandedFact(strandedArea.Name, sx, sy, fallen));
            if (wipe.TryGetProperty("text", out JsonElement wipeText) && wipeText.GetString() is string narration && !string.IsNullOrWhiteSpace(narration))
            {
                facts.Add(new TextFact(narration));
            }

            Definition hubArea = _rules.Reference(_state.Campaign, "$.wipe.area");
            string hubEntry = wipe.GetProperty("entry").GetString()!;
            ClearPresentation();
            PlaceAt(_state, hubArea, hubArea.Json.GetProperty("entries").GetProperty(hubEntry));
            SnapScheduledActors(_state.Area);
            InitializeHostileActors(_state.Area, dice);
            facts.Add(new ArrivedFact(hubArea.Name, _state.X, _state.Y, _state.Facing));
            if (wipe.TryGetProperty("event", out _))
            {
                RunChain(_rules.Reference(_state.Campaign, "$.wipe.event"), dice, facts);
            }
            else if (NeedsEmptyPartyWipeFallback() && FindWipeFallbackTavern(hubArea) is Definition fallback)
            {
                RunChain(fallback, dice, facts);
            }

            return;
        }

        _state.Ended = true;
        facts.Add(new EndedFact("The party has fallen."));
    }
}
